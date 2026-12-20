// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SpatialAudioServer.Api;
using SpatialAudioServer.Configuration;
using SpatialAudioServer.Monitoring;
using SpatialAudioServer.Rooms;
using SpatialAudioServer.Storage;

namespace SpatialAudioServer.Tests;

/// <summary>Where people in spatial rooms have been in the last few minutes, for the admin's map, and the recording of it.</summary>
public sealed class RoomTrailsTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly ManualTime _clock = new(DateTimeOffset.UtcNow);
    private readonly ServerFactory _server;
    private readonly RoomManager _rooms;
    private readonly RoomTrails _trails;
    private readonly RoomPaths _paths;
    private readonly StorageOptions _options = new();

    public RoomTrailsTests()
    {
        _server = new ServerFactory(_dir.File("sas.db"));
        _rooms = _server.Services.GetRequiredService<RoomManager>();
        _paths = MakePaths();
        _trails = new RoomTrails(_rooms, _paths, _server.Services.GetRequiredService<Hosting.AdminWork>(), _clock, NullLogger<RoomTrails>.Instance);
    }

    public void Dispose()
    {
        _trails.Dispose();
        _server.Dispose();
        _dir.Dispose();
    }

    private PathStore Store => _server.Services.GetRequiredService<PathStore>();

    private RoomPaths MakePaths() => new(Store, _server.Services.GetRequiredService<ActivityLog>(), _rooms,
        Options.Create(_options), _clock, NullLogger<RoomPaths>.Instance);

    private static long Ms(DateTimeOffset at) => at.ToUnixTimeMilliseconds();

    private RoomPathsReply Recorded(Guid room, DateTimeOffset from, DateTimeOffset to) => _paths.Read(room, Ms(from), Ms(to));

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
    public async Task Paths_are_recorded_and_start_with_where_someone_already_was()
    {
        var room = await MakeRoomAsync();
        var walker = await JoinAsync(room, 256000);
        Move(room, walker, 256000);
        Move(room, walker, 256010.5);
        _paths.Save();
        Move(room, walker, 256010.5, seconds: 600); // stands still
        var start = _clock.Now;
        Move(room, walker, 256012.2, seconds: 5);
        Move(room, walker, 266012.2, seconds: 5); // a jump too far for one row, not yet written

        var path = Assert.Single(Recorded(room, start, _clock.Now).People);
        Assert.Equal((walker, "Walker", (DateTimeOffset?)null), (path.Id, path.DisplayName, path.LeftAt));
        Assert.Equal([256010.5, 256012.2, 266012.2], path.Points.Select(p => p[1]));
        Assert.Equal([-600, 5, 10], path.Points.Select(p => Math.Round((p[0] - Ms(start)) / 1000)));
        Assert.All(path.Points, p => Assert.Equal([0, 20], p[2..]));
        Assert.Equal([256010.5], Recorded(room, start, start.AddSeconds(1)).People.Single().Points.Select(p => p[1]));
    }

    [Fact]
    public async Task Paths_outlive_the_person_and_the_periods_either_side_are_found()
    {
        var room = await MakeRoomAsync();
        var began = DateTimeOffset.UtcNow.AddSeconds(-1);
        var walker = await JoinAsync(room, 1);
        Move(room, walker, 3, seconds: 0);
        _rooms.RemoveParticipant(room, walker, "test");
        var ended = DateTimeOffset.UtcNow.AddSeconds(1);

        Assert.NotNull(Assert.Single(Recorded(room, began, ended).People).LeftAt);
        var after = Recorded(room, ended.AddHours(1), ended.AddHours(2));
        Assert.Empty(after.People);
        Assert.InRange(after.Earlier!.Value, began, ended);
        Assert.Null(after.Later);
        Assert.InRange(Recorded(room, began.AddHours(-2), began.AddHours(-1)).Later!.Value, began, ended);
    }

    [Fact]
    public async Task Old_paths_go_with_the_events_and_a_deleted_rooms_with_the_room()
    {
        Guid room = await MakeRoomAsync(), deleted = await MakeRoomAsync();
        Guid walker = await JoinAsync(room, 1), other = await JoinAsync(deleted, 1);
        var now = _clock.Now;
        var old = now - _options.KeepEventsFor - TimeSpan.FromMinutes(1);
        Store.Add([(room, walker, [new(Ms(old), new(1, 2, 3))]), (room, walker, [new(Ms(now), new(4, 5, 6))]), (deleted, other, [new(Ms(now), new(7, 8, 9))])]);
        _rooms.DeleteRoom(deleted);
        while (_paths.Trim())
        {
        }

        Assert.Equal([4], Store.Read(room, walker, 0, Ms(now)).Select(p => p.Position.X));
        Assert.Equal([room], Store.Rooms());
    }

    [Fact]
    public async Task The_oldest_go_when_there_are_too_many()
    {
        var room = await MakeRoomAsync();
        var start = Ms(_clock.Now) - 1_000_000_000;
        // Two megabytes: 2,000 rows of 100 points.
        Store.Add([.. Enumerable.Range(0, 2000).Select(i => (room, Guid.NewGuid(),
            (IReadOnlyList<PathPoint>)[.. Enumerable.Range(0, 100).Select(p => new PathPoint(start + (i * 130_000L) + (p * 1000), new(p, i % 10, 0)))]))]);
        Assert.True(Store.Size() > 2_000_000);
        _options.MaxPathsMegabytes = 1;
        while (_paths.Trim())
        {
        }

        Assert.InRange(Store.Size(), 500_000, 1 << 20);
        Assert.Equal(0, Store.DeleteOldest(start + (100 * 130_000L), 10)); // the first are gone, the last are not
        Assert.Equal(10, Store.DeleteOldest(long.MaxValue, 10));
    }

    [Fact]
    public async Task Too_many_points_to_send_are_thinned_out()
    {
        var room = await MakeRoomAsync();
        var walker = await JoinAsync(room, 1);
        var start = Ms(_clock.Now);
        Store.Add([(room, walker, [.. Enumerable.Range(0, RoomPaths.MaxPoints + 5000).Select(i => new PathPoint(start + (i * 1000L), new(i % 100, 0, 0)))])]);

        var reply = _paths.Read(room, start, start + 100_000_000);
        Assert.Equal(2, reply.SpacingSeconds);
        var points = Assert.Single(reply.People).Points;
        Assert.InRange(points.Count, 22_000, 23_000);
        Assert.Equal(start + ((RoomPaths.MaxPoints + 4999) * 1000L), points[^1][0]);
    }

    [Fact]
    public async Task What_is_not_yet_written_is_when_the_server_stops()
    {
        var room = await MakeRoomAsync();
        var walker = await JoinAsync(room, 3);
        _server.Services.GetRequiredService<RoomTrails>().Update();
        _server.Dispose();

        var store = new PathStore(new Database(_dir.File("sas.db")));
        Assert.Equal([3], store.Read(room, walker, 0, long.MaxValue / 2).Select(p => p.Position.X));
    }

    [Fact]
    public void After_a_crash_people_left_when_the_server_was_last_running()
    {
        var database = new Database(_dir.File("crashed.db"));
        var log = new ActivityLog(database, _clock);
        Guid room = Guid.NewGuid(), early = Guid.NewGuid(), late = Guid.NewGuid();
        var lastRunning = DateTimeOffset.FromUnixTimeSeconds(_clock.Now.ToUnixTimeSeconds() - 86_400);
        log.SessionStarted(early, room, null, "Early", lastRunning.AddHours(-1));
        log.SessionStarted(late, room, null, "Late", lastRunning.AddSeconds(20)); // since the last recording
        using (var connection = database.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"INSERT INTO load_history (step, at, samples) VALUES (60, {lastRunning.ToUnixTimeSeconds() - 60}, 6), (3600, {lastRunning.ToUnixTimeSeconds()}, 6)";
            command.ExecuteNonQuery();
        }

        Assert.Equal(2, log.CloseOpenSessions("server-restart"));
        Assert.Equal([lastRunning, lastRunning.AddSeconds(20)], log.Sessions(room).Select(s => s.LeftAt!.Value));
    }

    [Fact]
    public async Task Recording_can_be_turned_off()
    {
        _options.RecordPaths = false;
        var room = await MakeRoomAsync();
        var walker = await JoinAsync(room, 1);
        Move(room, walker, 5);
        _paths.Save();

        Assert.Single(_trails.Read(room).Participants);
        Assert.False(File.Exists(Store.Path));
        var reply = Recorded(room, _clock.Now.AddHours(-1), _clock.Now);
        Assert.False(reply.Recording);
        Assert.Empty(reply.People);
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
        long to = Ms(DateTimeOffset.UtcNow.AddSeconds(1)), from = to - 60_000;
        Assert.NotEqual(HttpStatusCode.OK, (await program.GetAsync($"/api/admin/rooms/{room}/paths?from={from}&to={to}")).StatusCode);
        var paths = await admin.GetFromJsonAsync<RoomPathsReply>($"/api/admin/rooms/{room}/paths?from={from}&to={to}", Json.Options);
        Assert.Equal(walker, Assert.Single(paths!.People).Id);
        foreach (var bad in new[] { $"from={to}&to={from}", $"from=0&to={to}", $"from=1&to={long.MaxValue}" })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync($"/api/admin/rooms/{room}/paths?{bad}")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/admin/rooms/{Guid.NewGuid()}/trails")).StatusCode);
    }
}
