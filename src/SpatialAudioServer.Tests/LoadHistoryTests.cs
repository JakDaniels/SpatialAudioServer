// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SpatialAudioServer.Api;
using SpatialAudioServer.Hosting;
using SpatialAudioServer.Media;
using SpatialAudioServer.Monitoring;
using SpatialAudioServer.Storage;

namespace SpatialAudioServer.Tests;

/// <summary>The load over time: how it is thinned out, kept to a size and read back, and the dashboard's API.</summary>
public sealed class LoadHistoryTests : IDisposable
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDir _dir = new();
    private readonly ManualTime _time = new(Noon);
    private readonly Database _database;
    private readonly LoadHistory _history;

    public LoadHistoryTests()
    {
        _database = new Database(_dir.File("db.sqlite"));
        _history = new LoadHistory(_database, _time);
    }

    public void Dispose() => _dir.Dispose();

    private static LoadSample Cpu(double? cpu, double? poor = null) => new(cpu, null, 1000, 3, 1, 1, 0, 0, poor);

    private void Record(DateTimeOffset from, TimeSpan length, Func<DateTimeOffset, LoadSample> sample)
    {
        for (var at = from.AddSeconds(10); at <= from + length; at = at.AddSeconds(10))
        {
            _history.Add(at, sample(at));
            if (at.Second == 0)
            {
                _history.Flush();
            }
        }
        _history.Flush();
    }

    private long Rows(int step)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM load_history WHERE step = {step}";
        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public void A_short_spike_shows_in_every_graph_as_the_highest_value()
    {
        // An hour at 10%, with ten seconds at 100%.
        Record(Noon.AddHours(-1), TimeSpan.FromHours(1), at => Cpu(at == Noon.AddMinutes(-30) ? 100 : 10));

        foreach (var range in LoadHistory.RangeNames)
        {
            var cpu = _history.Read(range)!.Metrics["cpu"];
            Assert.Equal(100, cpu.Highest.Max());
            Assert.InRange(cpu.Average.Min()!.Value, 10, 10.25);
        }
        var day = _history.Read("day")!;
        Assert.Equal(300, day.Step);
        Assert.Equal(12, day.At.Count);
        Assert.Equal(13, day.Metrics["cpu"].Average.Max()); // (29 × 10 + 100) / 30
        var year = _history.Read("year")!;
        Assert.Equal(10.25, Assert.Single(year.Metrics["cpu"].Average)); // (359 × 10 + 100) / 360
    }

    [Fact]
    public void Readings_before_and_after_a_restart_make_one_average()
    {
        var start = Noon.AddMinutes(-5);
        Record(start, TimeSpan.FromMinutes(4), _ => Cpu(0));
        var restarted = new LoadHistory(_database, _time);
        for (var at = start.AddMinutes(4).AddSeconds(10); at <= Noon; at = at.AddSeconds(10))
        {
            restarted.Add(at, Cpu(100));
        }

        Assert.Equal(20, Assert.Single(restarted.Read("day")!.Metrics["cpu"].Average));
    }

    [Fact]
    public void Time_the_server_was_off_is_a_gap_and_its_start_is_marked()
    {
        Record(Noon.AddMinutes(-50), TimeSpan.FromMinutes(10), _ => Cpu(10));
        _time.Now = Noon.AddMinutes(-20);
        new ActivityLog(_database, _time).Event("server.started", detail: "test");
        _time.Now = Noon;
        Record(Noon.AddMinutes(-20), TimeSpan.FromMinutes(20), _ => Cpu(10));

        var hour = _history.Read("hour")!;

        Assert.Equal(180, hour.At.Count);
        Assert.DoesNotContain(hour.At, at => at >= Noon.AddMinutes(-40).ToUnixTimeSeconds() && at < Noon.AddMinutes(-20).ToUnixTimeSeconds());
        Assert.Equal([Noon.AddMinutes(-20).ToUnixTimeSeconds()], hour.Starts);
    }

    [Fact]
    public void What_could_not_be_measured_is_left_out_of_the_average()
    {
        Record(Noon.AddMinutes(-5), TimeSpan.FromMinutes(5), at => Cpu(10, at.Second < 30 ? 50 : null));

        var day = _history.Read("day")!;

        Assert.Equal(50, Assert.Single(day.Metrics["poor"].Average));
        Assert.Null(Assert.Single(day.Metrics["machineCpu"].Average));
        Assert.Null(Assert.Single(day.Metrics["machineCpu"].Highest));
    }

    [Fact]
    public void It_stays_one_size_and_a_clock_that_jumps_ahead_does_not_empty_it()
    {
        var finest = LoadHistory.Levels[0];
        using (var connection = _database.Open())
        using (var command = connection.CreateCommand())
        {
            // A day and a half of readings, directly: adding them one by one takes long.
            command.CommandText = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 12960) " +
                $"INSERT INTO load_history (step, at, samples, cpu, cpu_max) SELECT 10, {Noon.ToUnixTimeSeconds()} - i * 10, 1, 10, 10 FROM n";
            command.ExecuteNonQuery();
        }
        _history.Add(Noon.AddSeconds(10), Cpu(10));
        _history.Flush();
        Assert.Equal(finest.Rows, Rows(finest.Step));

        _history.Add(Noon.AddYears(10), Cpu(99)); // the clock was wrong for a moment
        _history.Flush();

        Assert.Equal(finest.Rows, Rows(finest.Step));
        _time.Now = Noon.AddSeconds(10);
        var hour = _history.Read("hour")!;
        Assert.InRange(hour.At.Count, 360, 361);
        Assert.Equal(10, hour.Metrics["cpu"].Highest.Max());
        Assert.Equal(10, _history.Highest(Noon.AddHours(-1))["cpu"].Value);
    }

    [Fact]
    public void The_highest_values_come_with_their_time()
    {
        var spike = Noon.AddMinutes(-30);
        Record(Noon.AddHours(-1), TimeSpan.FromHours(1), at => Cpu(at == spike ? 80 : 10));

        var highest = _history.Highest(Noon.AddHours(-2));

        Assert.Equal(new LoadPeak(80, spike.AddSeconds(-10).ToUnixTimeSeconds(), 10), highest["cpu"]);
        Assert.False(highest.ContainsKey("poor"));
        Assert.Equal(10, _history.Highest(Noon.AddMinutes(-20))["cpu"].Value);
    }

    [Fact]
    public void Linux_processor_times_become_a_percentage()
    {
        var before = MachineCpu.FromProcStat("cpu  100 0 100 800 0 0 0 0 50 0");
        var after = MachineCpu.FromProcStat("cpu  150 0 150 950 50 0 0 0 90 0");

        Assert.Equal(100.0 / 300 * 100, after.PercentSince(before)!.Value, 6); // waiting for a disk is not busy
        Assert.Null(after.PercentSince(after));
    }

    [Theory]
    [InlineData(500, 0, 0.02, null, Quality.Good)]
    [InlineData(480, 20, 0.02, null, Quality.Poor)] // 4% lost on the way here
    [InlineData(400, 100, 0.02, null, Quality.Bad)]
    [InlineData(500, 0, 0.02, 0.05, Quality.Poor)] // 5% lost on the way there
    [InlineData(500, 0, 0.35, null, Quality.Poor)]
    [InlineData(500, 0, 0.7, null, Quality.Bad)]
    [InlineData(10, 5, 0.02, null, Quality.Good)] // too few packets to tell
    public void Connections_are_judged_by_loss_and_delay(int received, int lost, double roundTrip, double? remoteLoss, Quality expected)
    {
        var quality = new ConnectionQuality();
        quality.Add(Noon, new ConnectionStats(1000, 100_000, 50, null, 1000, 100_000, roundTrip));

        var reading = quality.Add(Noon.AddSeconds(10), new ConnectionStats(
            1000 + (ulong)received, 110_000, 50 + lost, null, 1500, 120_000, roundTrip, remoteLoss));

        Assert.Equal(expected, reading.Quality);
        Assert.Equal(8000, reading.BitsInPerSecond);
        Assert.Equal(160_000, reading.BitsOut);
    }

    [Fact]
    public void A_connection_is_good_again_ten_seconds_after_its_losses()
    {
        var quality = new ConnectionQuality();
        QualityReading At(int second, ulong received, long lost) =>
            quality.Add(Noon.AddSeconds(second), new ConnectionStats(received, received * 100, lost));
        At(0, 0, 0);

        Assert.Equal(Quality.Bad, At(5, 200, 50).Quality);
        Assert.Equal(Quality.Bad, At(10, 450, 50).Quality);
        Assert.Equal(Quality.Good, At(15, 700, 50).Quality);
        Assert.Equal(0, At(20, 10, 0).BitsIn); // connected again: the counters start over
    }

    [Fact]
    public async Task The_dashboard_is_for_administrators_and_shows_the_load()
    {
        using var server = new ServerFactory(_dir.File("server.sqlite"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.CreateAuthedClient().GetAsync("/api/admin/dashboard")).StatusCode);
        server.Services.GetRequiredService<AdminPassword>().Set("admin-test-password");
        var admin = server.CreateClient();
        (await admin.PostAsJsonAsync("/api/admin/login", new { password = "admin-test-password" })).EnsureSuccessStatusCode();
        var room = await admin.PostAsJsonAsync("/api/rooms", new { name = "Small", maxParticipants = 2 });
        var id = (await room.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        foreach (var name in new[] { "Ann", "Bob" })
        {
            (await admin.PostAsJsonAsync($"/api/rooms/{id}/participants", new { displayName = name })).EnsureSuccessStatusCode();
        }
        await server.Services.GetRequiredService<LoadMonitor>().ReadAsync(record: true);

        var dashboard = await admin.GetFromJsonAsync<JsonElement>("/api/admin/dashboard");

        Assert.Equal(2, dashboard.GetProperty("now").GetProperty("people").GetDouble());
        Assert.Equal(1, dashboard.GetProperty("now").GetProperty("rooms").GetDouble());
        Assert.True(dashboard.GetProperty("now").GetProperty("memory").GetDouble() > 0);
        Assert.Equal("Small", dashboard.GetProperty("rooms")[0].GetProperty("name").GetString());
        Assert.Contains(dashboard.GetProperty("problems").EnumerateArray(), p =>
            p.GetProperty("severity").GetString() == "poor" && p.TryGetProperty("room", out var r) && r.ValueKind == JsonValueKind.String && r.GetGuid() == id);
        Assert.Contains(dashboard.GetProperty("problems").EnumerateArray(), p =>
            p.GetProperty("severity").GetString() == "bad" && p.GetProperty("text").GetString()!.Contains("Media"));

        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/admin/load?range=week")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/admin/load?range=century")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/admin/load/highest?since=2026-01-01T00:00:00Z")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.CreateAuthedClient().GetAsync("/api/admin/load")).StatusCode);
    }

    [Fact]
    public async Task Starting_and_stopping_are_in_the_event_log()
    {
        var path = _dir.File("server.sqlite");
        await using (var server = new ServerFactory(path))
        {
            _ = server.CreateClient();
        }

        var kinds = new ActivityLog(new Database(path), _time).RecentEvents().Select(e => e.Kind);

        Assert.Equal(["server.stopped", "server.started"], kinds);
    }

    [Fact]
    public void Old_events_go_but_rooms_keep_their_names()
    {
        var log = new ActivityLog(_database, _time);
        Guid old = Guid.NewGuid(), used = Guid.NewGuid();
        _time.Now = Noon.AddDays(-400);
        log.Event("room.created", old, detail: "Old");
        log.Event("room.deleted", old, detail: "Old");
        log.Event("room.created", used, detail: "Used");
        log.Event("participant.left", used);
        _time.Now = Noon;
        log.Event("room.deleted", used, detail: "Used");

        Assert.Equal(1, log.DeleteEvents(Noon.AddDays(-365), 1)); // a batch
        Assert.Equal(2, log.DeleteEvents(Noon.AddDays(-365), 1000));
        Assert.Equal(0, log.DeleteEvents(Noon.AddDays(-365), 1000));

        Assert.Equal(["room.deleted", "room.created"], log.RecentEvents().Select(e => e.Kind));
        Assert.Equal("Used", Assert.Single(log.FilterChoices().Rooms).Name);
    }

    [Fact]
    public void A_search_stops_when_it_is_no_longer_wanted()
    {
        using (var connection = _database.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 300000) " +
                "INSERT INTO events (at, kind, detail) SELECT '2026-12-01T00:00:00.0000000+00:00', 'test.event', 'number ' || i FROM n";
            command.ExecuteNonQuery();
        }
        var log = new ActivityLog(_database, _time);
        var filter = new EventFilter(Text: "ü not there"); // the slow way to compare
        var whole = System.Diagnostics.Stopwatch.StartNew();
        log.Events(filter, new EventPosition(), 25);
        whole.Stop();
        using var cancel = new CancellationTokenSource(whole.Elapsed / 10);
        var stopped = System.Diagnostics.Stopwatch.StartNew();

        Assert.ThrowsAny<OperationCanceledException>(() => log.Events(filter, new EventPosition(), 25, cancel.Token));

        Assert.True(stopped.Elapsed < whole.Elapsed * 0.7, $"stopped after {stopped.Elapsed}, the whole search takes {whole.Elapsed}");
        Assert.Equal(300000, log.Events(new EventFilter(), new EventPosition(), 1).Total); // the log is usable afterwards
    }

    [Fact]
    public async Task Low_priority_work_runs_one_at_a_time_on_a_thread_that_gives_way()
    {
        using var thread = new LowPriorityThread("test");
        var release = new ManualResetEventSlim();
        var first = thread.RunAsync(() => { release.Wait(); return OperatingSystem.IsLinux() ? File.ReadAllText("/proc/thread-self/stat") : null; });
        using var cancel = new CancellationTokenSource();
        var ran = false;
        var second = thread.RunAsync(() => ran = true, cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second); // without waiting for the first
        release.Set();

        if (await first is { } stat)
        {
            // After "pid (name)": state is field 3 and nice field 19.
            Assert.Equal(LowPriorityThread.Nice.ToString(), stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[16]);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => thread.RunAsync<int>(() => throw new InvalidDataException()));
        Assert.Equal(3, await thread.RunAsync(() => 3)); // still running, and the cancelled one was skipped
        Assert.False(ran);
        if (OperatingSystem.IsLinux())
        {
            var own = await File.ReadAllTextAsync("/proc/self/stat");
            Assert.Equal("0", own[(own.LastIndexOf(')') + 2)..].Split(' ')[16]); // the rest of the server as before
        }
    }

    [Fact]
    public async Task Low_priority_does_not_spread_to_the_threads_that_carry_on()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // there a new thread starts at the normal priority
        }
        // A new thread takes its creator's priority. Were the low-priority thread to start one of .NET's own threads, that
        // one might start a room's audio threads. So: many results at once, whose receivers keep their threads busy.
        using var thread = new LowPriorityThread("test");
        var nice = await Task.WhenAll(Enumerable.Range(0, 60).Select(async i =>
        {
            await thread.RunAsync(() => i);
            var stat = File.ReadAllText("/proc/thread-self/stat");
            Thread.Sleep(100);
            return stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[16];
        }));

        Assert.All(nice, n => Assert.Equal("0", n));
    }
}
