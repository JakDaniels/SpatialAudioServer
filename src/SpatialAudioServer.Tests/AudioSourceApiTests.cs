// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Json;
using SpatialAudioServer.Media;
using SpatialAudioServer.Rooms;

namespace SpatialAudioServer.Tests;

/// <summary>Audio sources through the API, without media.</summary>
public sealed class AudioSourceApiTests : IDisposable
{
    private readonly TempDir _dir = new();

    private ServerFactory Server(params (string Key, string Value)[] settings) =>
        new(_dir.File("server.db"), settings.ToDictionary(s => s.Key, s => (string?)s.Value));

    private static async Task<RoomSnapshot> RoomAsync(HttpClient api, string externalId = "region-1") =>
        await (await api.PostAsJsonAsync("/api/rooms", new { name = "r", externalId, spatial = true })).Read<RoomSnapshot>();

    private static object Rain(string name = "rain") => new { name, url = "file:rain.ogg", position = new Vec3(1, 2, 3), loop = true, volume = 0.5 };

    [Fact]
    public async Task Sources_are_added_changed_listed_and_removed_by_either_room_id()
    {
        using var server = Server();
        using var api = server.CreateAuthedClient();
        var room = await RoomAsync(api);
        var made = await api.PostAsJsonAsync("/api/rooms/by-external/region-1/sources", Rain());
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        var source = await made.Read<AudioSourceDetails>();
        Assert.Equal(("rain", "file:rain.ogg", new Vec3(1, 2, 3), 0.5, true, true),
            (source.Name, source.Url, source.Position, source.Volume, source.Loop, source.Playing));
        Assert.Equal(AudioSourceStatus.NotHeard, source.Status); // no media, so no acoustic engine

        var path = $"/api/rooms/{room.Id}/sources/{source.Id}";
        var paused = await (await api.PatchAsJsonAsync(path, new { playing = false, volume = 2 })).Read<AudioSourceDetails>();
        Assert.Equal((false, 2d, true), (paused.Playing, paused.Volume, paused.Loop));

        Assert.Null(paused.RightPosition);
        Assert.Equal(HttpStatusCode.BadRequest, (await api.PatchAsJsonAsync(path, new { stereo = true })).StatusCode);
        var stereo = await (await api.PatchAsJsonAsync(path, new { rightPosition = new Vec3(4, 5, 6) })).Read<AudioSourceDetails>();
        Assert.Equal((new Vec3(1, 2, 3), new Vec3(4, 5, 6)), (stereo.Position, stereo.RightPosition));
        Assert.Null((await (await api.PatchAsJsonAsync(path, new { stereo = false })).Read<AudioSourceDetails>()).RightPosition);

        Assert.Equal(HttpStatusCode.Conflict, (await api.PostAsJsonAsync($"/api/rooms/{room.Id}/sources", Rain("RAIN"))).StatusCode);
        Assert.Equal(0, (await (await api.GetAsync($"/api/rooms/{room.Id}")).Read<RoomSnapshot>()).ParticipantCount); // not a person

        Assert.Equal(HttpStatusCode.NoContent, (await api.DeleteAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task Sources_and_where_they_moved_to_survive_a_restart_and_go_with_their_room()
    {
        Guid roomId, sourceId;
        using (var server = Server())
        using (var api = server.CreateAuthedClient())
        {
            roomId = (await RoomAsync(api)).Id;
            sourceId = (await (await api.PostAsJsonAsync($"/api/rooms/{roomId}/sources", Rain())).Read<AudioSourceDetails>()).Id;
            var stranger = Guid.NewGuid();
            var moved = await (await api.PostAsJsonAsync($"/api/rooms/{roomId}/sources/positions",
                new { sources = new[] { new SourceMove(sourceId, new Vec3(7, 8, 9), new Vec3(9, 8, 7)), new SourceMove(stranger, new Vec3(0, 0, 0)) } }))
                .Read<MoveSourcesResult>();
            Assert.Equal(1, moved.Moved);
            Assert.Equal([stranger], moved.Unknown);
        }
        using (var server = Server())
        using (var api = server.CreateAuthedClient())
        {
            var source = await (await api.GetAsync($"/api/rooms/{roomId}/sources/{sourceId}")).Read<AudioSourceDetails>();
            Assert.Equal(new Vec3(7, 8, 9), source.Position);
            Assert.Equal(new Vec3(9, 8, 7), source.RightPosition);
            await api.DeleteAsync($"/api/rooms/{roomId}");
        }
        using (var connection = new Storage.Database(_dir.File("server.db")).Open())
        using (var count = connection.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM room_sources";
            Assert.Equal(0L, count.ExecuteScalar());
        }
    }

    [Fact]
    public async Task Limits_and_the_off_switch_hold()
    {
        using (var server = Server(("Media:Sources:MaxPerRoom", "2"), ("Media:Sources:MaxTotal", "3")))
        using (var api = server.CreateAuthedClient())
        {
            await RoomAsync(api);
            await RoomAsync(api, "region-2");
            async Task<HttpStatusCode> Add(string room, string name) =>
                (await api.PostAsJsonAsync($"/api/rooms/by-external/{room}/sources", Rain(name))).StatusCode;
            Assert.Equal(HttpStatusCode.Created, await Add("region-1", "a"));
            Assert.Equal(HttpStatusCode.Created, await Add("region-1", "b"));
            Assert.NotEqual(HttpStatusCode.Created, await Add("region-1", "c"));
            Assert.Equal(HttpStatusCode.Created, await Add("region-2", "a"));
            Assert.NotEqual(HttpStatusCode.Created, await Add("region-2", "b"));
        }
        using (var server = Server(("Media:Sources:Enabled", "false")))
        using (var api = server.CreateAuthedClient())
        {
            Assert.Equal(HttpStatusCode.Conflict, (await api.PostAsJsonAsync("/api/rooms/by-external/region-2/sources", Rain("z"))).StatusCode);
        }
    }

    [Fact]
    public async Task A_sources_direction_shape_and_range_are_kept_changed_and_checked()
    {
        Guid roomId, sourceId;
        using (var server = Server())
        using (var api = server.CreateAuthedClient())
        {
            roomId = (await RoomAsync(api)).Id;
            var made = await (await api.PostAsJsonAsync($"/api/rooms/{roomId}/sources",
                new { name = "stage", url = "file:rain.ogg", position = new Vec3(1, 2, 3), direction = new Vec3(0, 1, 0), shape = "speaker", range = 120, toeIn = 15 }))
                .Read<AudioSourceDetails>();
            sourceId = made.Id;
            Assert.Equal("speaker", made.Shape);
            Assert.Equal(new SourceCone(90, 220, 0.3, 3000), made.Cone); // the shape's values, shown
            Assert.Equal(120, made.Range);
            Assert.Equal(15, made.ToeIn);
            var path = $"/api/rooms/{roomId}/sources/{sourceId}";

            // A cone alone makes it custom; then turned with a move, and back to the room's range.
            var custom = await (await api.PatchAsJsonAsync(path, new { cone = new SourceCone(60, 180, 0.2, 2500), range = 0 }))
                .Read<AudioSourceDetails>();
            Assert.Equal("custom", custom.Shape);
            Assert.Null(custom.Range);
            await api.PostAsJsonAsync($"/api/rooms/{roomId}/sources/positions",
                new { sources = new[] { new SourceMove(sourceId, Direction: new Vec3(0, 0, -1)) } });

            foreach (var bad in new object[]
            {
                new { shape = "trumpet" },
                new { shape = "speaker", cone = new SourceCone(60, 180, 0.2, 2500) },
                new { direction = new Vec3(0, 0, 0) },
                new { range = -5 },
                new { toeIn = 120 },
                new { cone = new SourceCone(60, 180, 2, 2500) },
            })
            {
                Assert.Equal(HttpStatusCode.BadRequest, (await api.PatchAsJsonAsync(path, bad)).StatusCode);
            }
            Assert.Equal(HttpStatusCode.BadRequest, (await api.PostAsJsonAsync($"/api/rooms/{roomId}/sources",
                new { name = "x", url = "file:rain.ogg", position = new Vec3(1, 2, 3), shape = "custom" })).StatusCode);
        }
        using (var server = Server())
        using (var api = server.CreateAuthedClient())
        {
            var source = await (await api.GetAsync($"/api/rooms/{roomId}/sources/{sourceId}")).Read<AudioSourceDetails>();
            Assert.Equal(new Vec3(0, 0, -1), source.Direction);
            Assert.Equal("custom", source.Shape);
            Assert.Equal(new SourceCone(60, 180, 0.2, 2500), source.Cone);
            Assert.Null(source.Range);
            Assert.Equal(15, source.ToeIn); // kept by the patches that did not name it
            var back = await (await api.PatchAsJsonAsync($"/api/rooms/{roomId}/sources/{sourceId}", new { shape = "everywhere" }))
                .Read<AudioSourceDetails>();
            Assert.Equal(new SourceCone(360, 360, 0, 20000), back.Cone);
            var tight = await (await api.PatchAsJsonAsync($"/api/rooms/{roomId}/sources/{sourceId}", new { shape = "tight-speaker" }))
                .Read<AudioSourceDetails>();
            Assert.Equal(new SourceCone(60, 160, 0.2, 2500), tight.Cone);
        }
    }

    [Theory]
    [InlineData("rain.ogg")]
    [InlineData("file:")]
    [InlineData("file:../server.db")]
    [InlineData("file:..\\server.db")]
    [InlineData("file:/etc/passwd")]
    [InlineData("file:///etc/passwd")]
    [InlineData("file:.hidden")]
    [InlineData("file:a:b")]
    [InlineData("http://")]
    [InlineData("http://user:secret@example.org/stream")]
    [InlineData("ftp://example.org/stream")]
    public async Task Only_a_name_in_the_media_folder_or_a_web_address_is_accepted(string url)
    {
        using var server = Server();
        using var api = server.CreateAuthedClient();
        await RoomAsync(api);
        var answer = await api.PostAsJsonAsync("/api/rooms/by-external/region-1/sources", new { name = "x", url, position = new Vec3(0, 0, 0) });
        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
    }

    [Theory]
    [InlineData("true", HttpStatusCode.Created)]
    [InlineData("false", HttpStatusCode.BadRequest)]
    public async Task Web_streams_are_accepted_unless_turned_off(string streams, HttpStatusCode expected)
    {
        using var server = Server(("Media:Sources:Streams", streams));
        using var api = server.CreateAuthedClient();
        await RoomAsync(api);
        var answer = await api.PostAsJsonAsync("/api/rooms/by-external/region-1/sources",
            new { name = "radio", url = "https://radio.example/live?key=1", position = new Vec3(0, 0, 0) });
        Assert.Equal(expected, answer.StatusCode);
    }

    [SkippableFact]
    public void Links_out_of_the_folder_are_as_if_not_there()
    {
        Skip.If(OperatingSystem.IsWindows(), "making links needs rights there");
        var folder = Directory.CreateDirectory(_dir.File("media")).FullName;
        var outside = Directory.CreateDirectory(_dir.File("outside")).FullName;
        File.WriteAllText(Path.Combine(folder, "real.ogg"), "OggS");
        File.WriteAllText(Path.Combine(folder, "empty.ogg"), "");
        File.WriteAllText(Path.Combine(outside, "secret.ogg"), "OggS");
        File.CreateSymbolicLink(Path.Combine(folder, "inside.ogg"), Path.Combine(folder, "real.ogg"));
        File.CreateSymbolicLink(Path.Combine(folder, "outside.ogg"), Path.Combine(outside, "secret.ogg"));
        File.CreateSymbolicLink(Path.Combine(folder, "twice.ogg"), Path.Combine(folder, "outside.ogg"));
        Directory.CreateSymbolicLink(Path.Combine(folder, "away"), outside);
        File.CreateSymbolicLink(Path.Combine(folder, "through.ogg"), Path.Combine(folder, "away", "secret.ogg"));
        File.WriteAllText(Path.Combine(folder, "real.ogg"), "OggS and more than that");
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "not something to play");
        Assert.Equal(["inside.ogg", "real.ogg"], SourceFiles.List(folder));
        Assert.Empty(SourceFiles.List(Path.Combine(folder, "nowhere")));
        Assert.NotNull(SourceFiles.Find(folder, "file:real.ogg"));
        Assert.NotNull(SourceFiles.Find(folder, "file:inside.ogg"));
        foreach (var name in new[] { "outside.ogg", "twice.ogg", "through.ogg", "away", "empty.ogg", "none.ogg" })
        {
            Assert.Null(SourceFiles.Find(folder, "file:" + name));
        }
    }

    public void Dispose() => _dir.Dispose();
}
