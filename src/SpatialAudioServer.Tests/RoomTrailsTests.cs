// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SpatialAudioServer.Api;
using SpatialAudioServer.Monitoring;
using SpatialAudioServer.Rooms;

namespace SpatialAudioServer.Tests;

/// <summary>Where people in spatial rooms have been in the last few minutes, for the admin's map.</summary>
public sealed class RoomTrailsTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly ManualTime _clock = new(DateTimeOffset.UtcNow);
    private readonly ServerFactory _server;
    private readonly RoomManager _rooms;
    private readonly RoomTrails _trails;

    public RoomTrailsTests()
    {
        _server = new ServerFactory(_dir.File("sas.db"));
        _rooms = _server.Services.GetRequiredService<RoomManager>();
        _trails = new RoomTrails(_rooms, _server.Services.GetRequiredService<Hosting.AdminWork>(), _clock, NullLogger<RoomTrails>.Instance);
    }

    public void Dispose()
    {
        _trails.Dispose();
        _server.Dispose();
        _dir.Dispose();
    }

    private async Task<Guid> MakeRoomAsync(bool spatial = true)
    {
        using var client = _server.CreateAuthedClient();
        return (await (await client.PostAsJsonAsync("/api/rooms", new { name = "Trails", spatial })).Read<RoomSnapshot>()).Id;
    }

    private async Task<Guid> JoinAsync(Guid room, double? x)
    {
        using var client = _server.CreateAuthedClient();
        var response = await client.PostAsJsonAsync($"/api/rooms/{room}/participants",
            new { displayName = "Walker", position = x is null ? null : new { x, y = 0.0, z = 20.0 } });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("participantId").GetGuid();
    }

    private void Move(Guid room, Guid participant, double x, double seconds = 1)
    {
        _rooms.UpdatePoses(room, new PoseBatchCommand([new PoseUpdate(participant, null, new Vec3(x, 0, 20), null)]));
        _clock.Now += TimeSpan.FromSeconds(seconds);
        _trails.Update();
    }

    private double[] Xs(Guid room, long? after = null) => [.. _trails.Read(room, after).Participants.Single().Points.Select(p => p[1])];

    [Fact]
    public async Task Only_moves_of_half_a_metre_are_kept_and_small_ones_add_up()
    {
        var room = await MakeRoomAsync();
        var walker = await JoinAsync(room, 10);
        foreach (var x in new[] { 10, 10.2, 10.4, 10.6, 10.6, 12 })
        {
            Move(room, walker, x);
        }

        Assert.Equal([10, 10.6, 12], Xs(room));
    }

    [Fact]
    public async Task Old_points_go_and_someone_who_stood_still_is_not_recorded_again()
    {
        var room = await MakeRoomAsync();
        var walker = await JoinAsync(room, 1);
        Move(room, walker, 1);
        Move(room, walker, 5, seconds: 60);
        Move(room, walker, 5, RoomTrails.Keep.TotalSeconds - 30);
        Assert.Equal([5], Xs(room));

        Move(room, walker, 5, seconds: 60);
        Assert.Empty(Xs(room));
    }

    [Fact]
    public async Task A_reader_can_ask_for_what_is_new()
    {
        var room = await MakeRoomAsync();
        var walker = await JoinAsync(room, 1);
        Move(room, walker, 1);
        var at = _trails.Read(room).At;
        Assert.Empty(Xs(room, at));

        Move(room, walker, 2, seconds: 0); // the clock has not moved
        Assert.Equal([2], Xs(room, at));
    }

    [Fact]
    public async Task Trails_are_per_room_and_go_when_the_person_leaves()
    {
        Guid room = await MakeRoomAsync(), other = await MakeRoomAsync(), flat = await MakeRoomAsync(spatial: false);
        var walker = await JoinAsync(room, 1);
        await JoinAsync(room, null);
        await JoinAsync(flat, 1);
        Move(room, walker, 1);
        Assert.Equal(walker, Assert.Single(_trails.Read(room).Participants).Id);
        Assert.Empty(_trails.Read(other).Participants);
        Assert.Empty(_trails.Read(flat).Participants);

        using var client = _server.CreateAuthedClient();
        (await client.DeleteAsync($"/api/rooms/{room}/participants/{walker}")).EnsureSuccessStatusCode();
        _trails.Update();
        Assert.Empty(_trails.Read(room).Participants);
    }

    [Fact]
    public async Task Only_an_admin_can_read_them()
    {
        var room = await MakeRoomAsync();
        var walker = await JoinAsync(room, 7);
        using var program = _server.CreateAuthedClient();
        Assert.NotEqual(HttpStatusCode.OK, (await program.GetAsync($"/api/admin/rooms/{room}/trails")).StatusCode);

        _server.Services.GetRequiredService<AdminPassword>().Set("admin-test-password");
        using var admin = _server.CreateClient();
        (await admin.PostAsJsonAsync("/api/admin/login", new { password = "admin-test-password" })).EnsureSuccessStatusCode();
        _server.Services.GetRequiredService<RoomTrails>().Update();
        var trails = await admin.GetFromJsonAsync<RoomTrailsReply>($"/api/admin/rooms/{room}/trails", Json.Options);
        var trail = Assert.Single(trails!.Participants);
        Assert.Equal(walker, trail.Id);
        Assert.Equal([7, 0, 20], Assert.Single(trail.Points)[1..]);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/admin/rooms/{Guid.NewGuid()}/trails")).StatusCode);
    }
}
