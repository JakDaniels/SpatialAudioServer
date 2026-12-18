// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Options;
using SpatialAudioServer.Configuration;
using SpatialAudioServer.Hosting;
using SpatialAudioServer.Media;
using SpatialAudioServer.Rooms;

namespace SpatialAudioServer.Monitoring;

/// <param name="Quality">Null until it can be told (still connecting, or no statistics yet).</param>
public sealed record PersonLoad(string Name, ParticipantState State, bool Talking, Quality? Quality, double? LossPercent, double? RoundTripMs);

/// <summary>One room with people in it, at the latest reading. Rates in bits per second.</summary>
public sealed record RoomLoad(Guid Id, string Name, int MaxParticipants, double NetIn, double NetOut, IReadOnlyList<PersonLoad> People);

/// <param name="MachineCpuMinute">The machine's processor use over about the last minute, percent.</param>
public sealed record LoadReading(DateTimeOffset At, LoadSample Load, double? MachineCpuMinute, IReadOnlyList<RoomLoad> Rooms);

/// <summary>
/// Reads how busy the server is: every 10 s for the history (<see cref="LoadHistory"/>), always on the same seconds of
/// the clock, and every 2 s while someone is looking at the dashboard, unless the machine is busy. The readings in between are not recorded, so a
/// spike looks the same in the graphs whether or not it was watched.
/// </summary>
public sealed class LoadMonitor(
    RoomManager rooms, IRoomMedia media, LoadHistory history, AdminWork work, IOptions<MediaOptions> options, TimeProvider time,
    ILogger<LoadMonitor> log) : BackgroundService
{
    private static readonly TimeSpan Recorded = TimeSpan.FromSeconds(10), Watched = TimeSpan.FromSeconds(2);

    /// <summary>The machine is busy from here on, percent over the last minute: people are told, and less is measured.</summary>
    public const double BusyPercent = 75;

    /// <summary>Processor time and bytes counted up to some moment; what happened between two is their difference.</summary>
    private sealed record Totals(DateTimeOffset At, double CpuSeconds, MachineCpu.Reading? Machine, double BitsIn, double BitsOut);

    private readonly Dictionary<Guid, ConnectionQuality> _connections = [];
    private readonly Queue<Totals> _minute = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private Totals? _last;
    private Totals? _lastRecorded;
    private double _bitsIn, _bitsOut;
    private long _askedAt = -1; // Environment.TickCount64
    private volatile LoadReading? _latest;

    /// <summary>The latest reading, or null just after the start. Asking makes the next ones come every 2 s for a while.</summary>
    public LoadReading? Latest()
    {
        var watched = IsWatched;
        Volatile.Write(ref _askedAt, Environment.TickCount64);
        if (!watched && _wake.CurrentCount == 0)
        {
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
                // Someone else asked at the same moment.
            }
        }
        return _latest;
    }

    /// <summary>How often readings are taken while someone is looking.</summary>
    public TimeSpan WatchedInterval => _latest?.MachineCpuMinute >= BusyPercent ? Recorded : Watched;

    private bool IsWatched => Volatile.Read(ref _askedAt) is >= 0 and var at && Environment.TickCount64 - at < 10_000;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield(); // the rest of the start-up need not wait
        var sinceFlush = 0;
        try
        {
            _last = _lastRecorded = Count(time.GetUtcNow());
            while (true)
            {
                var recording = await WaitAsync(stoppingToken);
                try
                {
                    await ReadAsync(recording, stoppingToken);
                    if (recording && ++sinceFlush >= 6)
                    {
                        sinceFlush = 0;
                        await work.Monitoring.RunAsync(() => { history.Flush(); return true; }, stoppingToken);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Reading the server's load failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        try
        {
            history.Flush();
        }
        catch (Exception ex)
        {
            log.LogError(ex, "The last minute of the load history could not be saved");
        }
    }

    /// <summary>Waits for the next moment to read; true when that reading is for the history.</summary>
    private async Task<bool> WaitAsync(CancellationToken cancel)
    {
        while (true)
        {
            var now = time.GetUtcNow();
            var step = IsWatched ? WatchedInterval : Recorded;
            var next = new DateTimeOffset((now.UtcTicks / step.Ticks + 1) * step.Ticks, TimeSpan.Zero);
            if (await _wake.WaitAsync(next - now + TimeSpan.FromMilliseconds(5), cancel))
            {
                continue; // someone started looking: work the next moment out again
            }
            // Not by which step it waited for: a timer may be late, and a clock may be set.
            return time.GetUtcNow().UtcTicks / Recorded.Ticks != _lastRecorded!.At.UtcTicks / Recorded.Ticks;
        }
    }

    /// <summary>Takes a reading, and adds it to the history when it is one of those.</summary>
    internal async Task ReadAsync(bool record, CancellationToken cancel = default)
    {
        var roomLoads = await ReadRoomsAsync(cancel);
        var now = Count(time.GetUtcNow());
        LoadSample Since(Totals? before) => Sample(before, now, roomLoads);

        _minute.Enqueue(now);
        while (_minute.Count > 2 && now.At - _minute.Peek().At > TimeSpan.FromSeconds(65))
        {
            _minute.Dequeue();
        }
        var minute = _minute.Peek() is var oldest && now.At - oldest.At >= TimeSpan.FromSeconds(30) ? MachinePercent(oldest, now) : null;
        _latest = new LoadReading(now.At, Since(_last), minute, roomLoads);
        _last = now;
        if (record)
        {
            history.Add(now.At, Since(_lastRecorded));
            _lastRecorded = now;
        }
    }

    private static double? MachinePercent(Totals before, Totals now) =>
        now.Machine is { } m && before.Machine is { } b ? m.PercentSince(b) : null;

    private static LoadSample Sample(Totals? before, Totals now, IReadOnlyList<RoomLoad> roomLoads)
    {
        var seconds = before is null ? 0 : (now.At - before.At).TotalSeconds;
        double? PerSecond(Func<Totals, double> value) => seconds > 0 ? Math.Max(0, value(now) - value(before!)) / seconds : null;
        var people = roomLoads.SelectMany(r => r.People).ToList();
        var known = people.Where(p => p.Quality is not null).ToList();
        return new LoadSample(
            Cpu: PerSecond(t => t.CpuSeconds) is { } cpu ? Math.Min(100, 100 * cpu / Environment.ProcessorCount) : null,
            MachineCpu: before is null ? null : MachinePercent(before, now),
            Memory: Environment.WorkingSet,
            People: people.Count,
            Talking: people.Count(p => p.Talking),
            Rooms: roomLoads.Count,
            NetIn: PerSecond(t => t.BitsIn),
            NetOut: PerSecond(t => t.BitsOut),
            Poor: known.Count == 0 ? null : 100.0 * known.Count(p => p.Quality != Quality.Good) / known.Count);
    }

    private Totals Count(DateTimeOffset at) =>
        new(at, Environment.CpuUsage.TotalTime.TotalSeconds, MachineCpu.Read(), _bitsIn, _bitsOut);

    private async Task<IReadOnlyList<RoomLoad>> ReadRoomsAsync(CancellationToken cancel)
    {
        var used = rooms.ListRooms().Where(r => r.ParticipantCount > 0).ToList();
        var stats = await Task.WhenAll(used.Select(async room =>
        {
            try
            {
                return (Room: room, Live: await media.LiveStatsAsync(room.Id).WaitAsync(TimeSpan.FromSeconds(5), cancel));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogDebug(ex, "No statistics from room {RoomId}", room.Id); // being deleted, say
                return (Room: room, Live: null);
            }
        }));
        var at = time.GetUtcNow();
        var present = new HashSet<Guid>();
        var loads = new List<RoomLoad>();
        foreach (var (room, live) in stats)
        {
            IReadOnlyList<ParticipantSnapshot> participants;
            try
            {
                participants = rooms.ListParticipants(room.Id);
            }
            catch (NotFoundException)
            {
                continue; // deleted meanwhile
            }
            if (participants.Count == 0)
            {
                continue;
            }
            var byId = live?.Participants.ToDictionary(p => p.Id) ?? [];
            double bitsIn = 0, bitsOut = 0;
            var people = new List<PersonLoad>();
            foreach (var person in participants)
            {
                present.Add(person.Id);
                var stat = byId.GetValueOrDefault(person.Id);
                QualityReading? reading = null;
                if (stat?.Connection is { } connection)
                {
                    if (!_connections.TryGetValue(person.Id, out var quality))
                    {
                        _connections[person.Id] = quality = new ConnectionQuality();
                    }
                    reading = quality.Add(at, connection);
                    bitsIn += reading.BitsInPerSecond;
                    bitsOut += reading.BitsOutPerSecond;
                    _bitsIn += reading.BitsIn;
                    _bitsOut += reading.BitsOut;
                }
                people.Add(new PersonLoad(person.DisplayName, person.State,
                    !person.Muted && stat?.LevelDb > options.Value.VadThresholdDb,
                    person.State switch
                    {
                        ParticipantState.Disconnected or ParticipantState.Failed => Quality.Bad,
                        ParticipantState.Connected => reading?.Quality,
                        _ => null,
                    },
                    reading?.LossPercent, reading?.RoundTripMs));
            }
            loads.Add(new RoomLoad(room.Id, room.Name, room.MaxParticipants, bitsIn, bitsOut, people));
        }
        foreach (var gone in _connections.Keys.Where(id => !present.Contains(id)).ToList())
        {
            _connections.Remove(gone);
        }
        return loads;
    }
}
