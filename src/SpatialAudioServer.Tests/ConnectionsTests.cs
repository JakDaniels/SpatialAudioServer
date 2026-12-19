// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SpatialAudioServer.Api;
using SpatialAudioServer.Monitoring;
using SpatialAudioServer.Rooms;
using SpatialAudioServer.Storage;

namespace SpatialAudioServer.Tests;

/// <summary>The admin's Connections page: which programs use the control API.</summary>
public sealed class ConnectionsTests : IDisposable
{
    private static readonly Guid North = Guid.NewGuid(), South = Guid.NewGuid(), Elsewhere = Guid.NewGuid();

    private readonly TempDir _dir = new();
    private readonly ManualTime _clock = new(DateTimeOffset.UtcNow);
    private readonly ServerFactory _server;

    /// <summary>The server's own, with a clock that can be moved; it is told to update by hand.</summary>
    private readonly Connections _connections;

    public ConnectionsTests()
    {
        _server = new ServerFactory(_dir.File("sas.db"));
        _ = _server.CreateClient(); // starts it
        _connections = Make();
    }

    public void Dispose()
    {
        _server.Dispose();
        _dir.Dispose();
    }

    private T Get<T>() where T : notnull => _server.Services.GetRequiredService<T>();

    private Connections Make()
    {
        var made = new Connections(Get<ConnectionStore>(), Get<ActivityLog>(), Get<RoomManager>(), Get<Hosting.AdminWork>(), _clock, NullLogger<Connections>.Instance);
        made.Load();
        return made;
    }

    private static Microsoft.AspNetCore.Http.DefaultHttpContext Request(
        string? room = null, string key = "grid", string address = "10.0.0.5", string? userAgent = null, string? clientId = null)
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.User = new(new System.Security.Claims.ClaimsIdentity(
            [new(System.Security.Claims.ClaimTypes.Name, key), new(ApiKeyAuthenticationHandler.KeyIdClaim, key)], ApiKeyAuthenticationHandler.SchemeName));
        http.Connection.RemoteIpAddress = IPAddress.Parse(address);
        http.Request.Headers.UserAgent = userAgent;
        if (clientId is not null)
        {
            http.Request.Headers[Connections.ClientIdHeader] = clientId;
        }
        if (room is not null)
        {
            http.Request.RouteValues["roomExternalId"] = room;
        }
        return http;
    }

    private static ConnectionIntroduction Simulator(string name, params Guid[] regions) => new(
        "OpenSim", name, "My Grid", new() { ["os-webrtc-sas"] = "1.0", ["OpenSim"] = "0.9.3.1" },
        [.. regions.Select((id, i) => new ConnectionRegion(id, $"{name} region {i + 1}", 256000 + (256 * i), 256000))]);

    private void MakeRegionRoom(Guid region, string name) => Get<RoomManager>().EnsureRoom($"region:{region}", new EnsureRoomCommand(name, null, null));

    private string[] Events() => [.. Get<ActivityLog>().Events(new EventFilter(Kinds: ["connection"]), new EventPosition(), 100).Events.Select(e => e.Kind).Reverse()];

    [Fact]
    public void Callers_are_told_apart_by_key_address_and_program()
    {
        _connections.Seen(Request());
        _connections.Seen(Request());
        _connections.Seen(Request(address: "::ffff:10.0.0.5")); // the same, through an IPv6 listener
        _connections.Seen(Request(key: "other"));
        _connections.Seen(Request(address: "10.0.0.6"));
        _connections.Seen(Request(userAgent: "curl/8.5.0"));
        _connections.Seen(Request(userAgent: "curl/8.6.0")); // updated
        _connections.Seen(Request(userAgent: "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36 Edg/143.0.0.0"));
        _connections.Seen(new Microsoft.AspNetCore.Http.DefaultHttpContext()); // an admin session, or nobody

        var all = _connections.Read().Connections;
        Assert.Equal(5, all.Count);
        Assert.All(all, c => Assert.Equal((false, ConnectionStatus.Unknown), (c.Introduced, c.Status)));
        Assert.Equal("8.6.0", Assert.Single(all, c => c.Name == "curl at 10.0.0.5").Versions["curl"]);
        Assert.Equal("143.0.0.0", Assert.Single(all, c => c.Kind == ConnectionKind.Browser).Versions["Edge"]);
        Assert.Equal(Enumerable.Repeat("connection.first-seen", 5), Events());
    }

    [Fact]
    public void A_simulator_that_goes_quiet_is_missed_and_one_that_signs_off_is_not()
    {
        _connections.Introduce(Request(), "one", Simulator("One", North));
        _connections.Introduce(Request(), "two", Simulator("Two", South));
        _connections.SignOff("two");
        _connections.Seen(Request(clientId: "two")); // a request that was still on its way
        Advance(TimeSpan.FromMinutes(2.9));
        Assert.Empty(_connections.Lost());

        Advance(TimeSpan.FromMinutes(0.5));
        Assert.Equal("One", Assert.Single(_connections.Lost()).Name);
        Assert.Equal(ConnectionStatus.Stopped, _connections.Read().Connections.Single(c => c.Name == "Two").Status);

        _connections.Introduce(Request(), "one", Simulator("One", North));
        Assert.Empty(_connections.Lost());
        Assert.Equal(["connection.connected", "connection.connected", "connection.stopped", "connection.lost", "connection.connected"], Events());
    }

    /// <summary>Time passes as it does in the server: a look every 10 seconds.</summary>
    private void Advance(TimeSpan by)
    {
        for (var until = _clock.Now + by; _clock.Now < until;)
        {
            _clock.Now += TimeSpan.FromSeconds(10);
            _connections.Update();
        }
    }

    [Fact]
    public void Silence_while_this_server_was_away_raises_no_alarm()
    {
        _connections.Introduce(Request(), "one", Simulator("One", North));
        _connections.Update();

        _clock.Now += TimeSpan.FromHours(1); // the machine slept
        _connections.Update();
        Assert.Empty(_connections.Lost());

        _clock.Now += TimeSpan.FromHours(1);
        var restarted = Make();
        restarted.Update();
        Assert.Empty(restarted.Lost());
        Assert.Equal(ConnectionStatus.Connected, Assert.Single(restarted.Read().Connections).Status);
        restarted.Introduce(Request(), "one", Simulator("One", North));
        Assert.Equal(["connection.connected"], Events()); // it never left
        for (var i = 0; i < 20; i++)
        {
            _clock.Now += TimeSpan.FromSeconds(10);
            restarted.Update();
        }
        Assert.Single(restarted.Lost());
    }

    [Fact]
    public void An_older_module_is_recognised_by_its_rooms_and_never_missed()
    {
        MakeRegionRoom(North, "Northern Lights");
        _connections.Seen(Request($"region:{North}"));
        _connections.Seen(Request($"parcel:{North}:{Guid.NewGuid()}")); // no such room
        _connections.Seen(Request($"region:{Elsewhere}"));              // nor this
        Advance(TimeSpan.FromMinutes(10));

        var simulator = Assert.Single(_connections.Read().Connections);
        Assert.Equal((ConnectionKind.OpenSim, false, ConnectionStatus.Unknown, "OpenSim at 10.0.0.5"),
            (simulator.Kind, simulator.Introduced, simulator.Status, simulator.Name));
        Assert.Equal((North, "Northern Lights"), (Assert.Single(simulator.Regions).Id, simulator.Regions[0].Name));
        Assert.Equal("Northern Lights", Assert.Single(simulator.Rooms).Name);
        Assert.Empty(_connections.Lost());
    }

    [Fact]
    public void An_updated_module_continues_the_older_row_only_when_it_was_alone_behind_it()
    {
        MakeRegionRoom(North, "North");
        MakeRegionRoom(South, "South");
        var before = _clock.Now;
        _connections.Seen(Request($"region:{North}"));
        _connections.Seen(Request($"region:{North}", address: "10.0.0.6"));
        _connections.Seen(Request($"region:{South}", address: "10.0.0.6")); // two simulators share this address and key
        _connections.Seen(Request(userAgent: "curl/8"));
        _connections.Seen(Request(userAgent: "os-webrtc-sas/1.0")); // the updated module, before it introduces itself
        _clock.Now += TimeSpan.FromHours(1);

        _connections.Introduce(Request(userAgent: "os-webrtc-sas/1.0"), "one", Simulator("One", North));
        _connections.Introduce(Request(address: "10.0.0.6"), "two", Simulator("Two", North));

        var all = _connections.Read().Connections;
        Assert.Equal(before, all.Single(c => c.Name == "One").FirstSeen);
        Assert.Equal(_clock.Now, all.Single(c => c.Name == "Two").FirstSeen);
        Assert.Equal(["One", "OpenSim at 10.0.0.6", "Two", "curl at 10.0.0.5"], all.Select(c => c.Name).Order(StringComparer.Ordinal));
        // Gone from the database too.
        _connections.Update();
        Assert.Equal(4, Make().Read().Connections.Count);
    }

    [Fact]
    public void The_database_is_written_for_changes_at_once_and_for_the_last_request_now_and_then()
    {
        DateTimeOffset Stored() => Assert.Single(Get<ConnectionStore>().All(), c => c.ClientId == "one").LastSeen;
        _connections.Introduce(Request(), "one", Simulator("One", North));
        _connections.Update();
        var first = Stored();

        void Minute(ConnectionIntroduction introduction)
        {
            _clock.Now += TimeSpan.FromMinutes(1);
            _connections.Introduce(Request(), "one", introduction);
            _connections.Update();
        }
        for (var i = 0; i < 5; i++)
        {
            Minute(Simulator("One", North));
            Assert.Equal(first, Stored());
        }
        Minute(Simulator("One", North));
        Assert.Equal(_clock.Now, Stored());
        Minute(Simulator("One", North, South)); // a region more
        Assert.Equal(_clock.Now, Stored());
        Assert.Equal(2, Assert.Single(Make().Read().Connections).Regions.Count);
    }

    [Fact]
    public void A_year_after_it_was_last_seen_a_connection_is_forgotten()
    {
        _connections.Seen(Request());
        _connections.Refused(Request(), KeyRefusal.Unknown, null);
        _connections.Update();
        _clock.Now += TimeSpan.FromDays(364);
        _connections.Update();
        Assert.Single(_connections.Read().Connections);
        Assert.Single(_connections.Read().Refused);
        _clock.Now += TimeSpan.FromDays(2);
        _connections.Update();
        Assert.Empty(_connections.Read().Connections);
        Assert.Empty(Get<ConnectionStore>().All());
        Assert.Empty(Get<ConnectionStore>().Refused());
    }

    [Fact]
    public void A_guesser_with_many_addresses_does_not_fill_the_memory()
    {
        for (var i = 0; i < 1500; i++)
        {
            _clock.Now += TimeSpan.FromSeconds(1);
            _connections.Refused(Request(address: $"10.1.{i / 250}.{i % 250}"), KeyRefusal.Unknown, null);
        }
        _connections.Update();
        Assert.Equal(1000, _connections.Read().Refused.Count);
        Assert.Equal(1000, Get<ConnectionStore>().Refused().Count);
    }

    // ------------------------------------------------------------------------------ over HTTP, with the server's own

    private async Task<HttpClient> AdminAsync()
    {
        Get<AdminPassword>().Set("correct horse battery");
        var admin = _server.CreateClient();
        (await admin.PostAsJsonAsync("/api/admin/login", new { password = "correct horse battery" })).EnsureSuccessStatusCode();
        return admin;
    }

    private static async Task<ConnectionsResponse> ReadAsync(HttpClient admin) =>
        (await admin.GetFromJsonAsync<ConnectionsResponse>("/api/admin/connections", Json.Options))!;

    [Fact]
    public async Task The_page_shows_who_brought_whom_and_the_browsers()
    {
        using var admin = await AdminAsync();
        using var simulator = _server.CreateAuthedClient();
        simulator.DefaultRequestHeaders.Add("X-Test-Remote-Address", "10.0.0.5");
        simulator.DefaultRequestHeaders.Add(Connections.ClientIdHeader, "one");
        simulator.DefaultRequestHeaders.Add("User-Agent", "os-webrtc-sas/1.0");
        var reply = await simulator.PutAsJsonAsync("/api/connections/one", Simulator("One", North));
        Assert.Equal(60, (await reply.Read<IntroductionResponse>()).SecondsToNext);

        var room = $"/api/rooms/by-external/region:{North}";
        (await simulator.PutAsJsonAsync(room, new { name = "North", spatial = true })).EnsureSuccessStatusCode();
        (await simulator.PostAsJsonAsync($"{room}/participants", new { displayName = "Avatar" })).EnsureSuccessStatusCode();
        using var script = _server.CreateAuthedClient();
        (await script.PostAsJsonAsync($"{room}/participants", new { displayName = "Guest" })).EnsureSuccessStatusCode();

        var page = await ReadAsync(admin);
        var one = page.Connections.Single(c => c.Introduced);
        Assert.Equal(("One", "My Grid", ConnectionStatus.Connected, "10.0.0.5", "bootstrap", 1),
            (one.Name, one.Grid, one.Status, one.Address, one.KeyLabel, one.People));
        Assert.Equal(one.Regions[0].Room, Assert.Single(one.Rooms).Id);
        Assert.Equal(1, page.Connections.Single(c => !c.Introduced).People);
        Assert.Equal((0, 0), (page.Browsers.Now, page.Browsers.JoinsInWeek));

        var log = await admin.GetFromJsonAsync<EventPage>($"/api/admin/events?connection={one.Id}", Json.Options);
        Assert.Equal("One (My Grid) at 10.0.0.5", Assert.Single(log!.Events).Text);

        Assert.Equal(HttpStatusCode.NoContent, (await simulator.PostAsync("/api/connections/one/stopped", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await simulator.PostAsync("/api/connections/two/stopped", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/admin/connections/{one.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/admin/connections/{one.Id}")).StatusCode);
        Assert.DoesNotContain((await ReadAsync(admin)).Connections, c => c.Introduced);
    }

    [Fact]
    public async Task Refused_keys_are_counted_with_their_reason()
    {
        using var admin = await AdminAsync();
        var keys = Get<ApiKeyStore>();
        var (revoked, revokedKey) = keys.Create("old grid");
        keys.Revoke(revoked.Id.ToString());
        var (_, expiredKey) = keys.Create("trial", DateTimeOffset.UtcNow - TimeSpan.FromDays(1));
        foreach (var key in new[] { "sas_wrong", "sas_guess", revokedKey, expiredKey })
        {
            using var client = _server.CreateAuthedClient(key);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/status")).StatusCode);
        }
        var page = await ReadAsync(admin);
        Assert.Empty(page.Connections);
        Assert.Equal([(KeyRefusal.Expired, "trial", 1L), (KeyRefusal.Revoked, "old grid", 1L), (KeyRefusal.Unknown, null, 2L)],
            page.Refused.Select(r => (r.Reason, r.KeyLabel, r.Requests)).OrderByDescending(r => r.Reason));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/admin/connections/refused")).StatusCode);
        Assert.Empty((await ReadAsync(admin)).Refused);
    }

    [Fact]
    public async Task Introductions_are_checked_and_need_a_key()
    {
        using var simulator = _server.CreateAuthedClient();
        async Task<HttpStatusCode> Put(HttpClient client, object body, string id = "one") =>
            (await client.PutAsJsonAsync($"/api/connections/{id}", body)).StatusCode;
        Assert.Equal(HttpStatusCode.BadRequest, await Put(simulator, new { type = "OpenSim" }));
        Assert.Equal(HttpStatusCode.BadRequest, await Put(simulator, new { name = "x" }));
        Assert.Equal(HttpStatusCode.BadRequest, await Put(simulator, new { type = "OpenSim", name = new string('x', 201) }));
        Assert.Equal(HttpStatusCode.BadRequest, await Put(simulator, new { type = "OpenSim", name = "x" }, new string('i', 101)));
        Assert.Equal(HttpStatusCode.BadRequest, await Put(simulator, new { type = "OpenSim", name = "x", regions = new object?[] { null } }));
        Assert.Equal(HttpStatusCode.OK, await Put(simulator, new { type = "Discord bridge", name = "x" }));
        Assert.Equal(HttpStatusCode.Unauthorized, await Put(_server.CreateClient(), new { type = "OpenSim", name = "x" }));
        using var admin = await AdminAsync();
        Assert.Equal(HttpStatusCode.BadRequest, await Put(admin, new { type = "OpenSim", name = "x" }));
        Assert.False((await simulator.GetAsync("/api/admin/connections")).IsSuccessStatusCode); // the page is for admins
    }
}
