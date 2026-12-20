// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using SpatialAudioServer.Hosting;
using SpatialAudioServer.Rooms;
using SpatialAudioServer.Storage;

namespace SpatialAudioServer.Monitoring;

/// <param name="At">When the trails were last added to (Unix milliseconds): ask for what is new after this next time.</param>
/// <param name="KeepSeconds">How far back a trail goes.</param>
public sealed record RoomTrailsReply(long At, int KeepSeconds, IReadOnlyList<ParticipantTrail> Participants);

/// <param name="Points">Oldest first, each [when (Unix milliseconds), x, y, z], in room coordinates.</param>
public sealed record ParticipantTrail(Guid Id, IReadOnlyList<double[]> Points);

/// <summary>
/// Where the people in spatial rooms have been in the last few minutes, for the admin's map (#55). Positions are looked at
/// once a second, so the requests and messages that set them do no extra work. In memory: a trail goes when its participant
/// leaves. <see cref="RoomPaths"/> records the same points for good.
/// </summary>
public sealed class RoomTrails(RoomManager rooms, RoomPaths paths, AdminWork work, TimeProvider time, ILogger<RoomTrails> log) : BackgroundService
{
    public static readonly TimeSpan Keep = TimeSpan.FromMinutes(5);

    /// <summary>Metres: smaller moves are not recorded until they add up to this, so standing still costs nothing.</summary>
    public const double SmallestMove = 0.5;

    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    /// <summary>In ticks: how often the recorded paths are written, and looked through for what is not to be kept.</summary>
    private const int SaveEvery = 60, TrimEvery = 3600;

    private sealed class Trail
    {
        public Guid RoomId { get; init; }
        public Queue<PathPoint> Points { get; } = new();

        /// <summary>Kept apart from the queue, which is empty once someone has stood still for <see cref="Keep"/>.</summary>
        public Vec3? Last { get; set; }
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, Trail> _trails = [];
    private long _at;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var trimming = false;
        try
        {
            for (var tick = 1L; ; tick++)
            {
                await Task.Delay(Tick, time, stoppingToken);
                try
                {
                    trimming |= tick % TrimEvery == SaveEvery; // first a minute after starting
                    trimming = await work.Monitoring.RunAsync(() =>
                    {
                        Update();
                        if (tick % SaveEvery == 0)
                        {
                            paths.Save();
                        }
                        return trimming && paths.Trim(); // a little each second, so that nothing waits long
                    }, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    trimming = false;
                    log.LogError(ex, "Recording where people are failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>Nobody moves by now (the listeners stop first): what is left to write.</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        paths.Save();
    }

    /// <summary>Adds a point for everyone who has moved, and drops what is too old.</summary>
    public void Update()
    {
        var positions = rooms.Positions();
        lock (_lock)
        {
            // Never the same time twice, or a reader asking for what is new would miss points.
            _at = Math.Max(_at + 1, time.GetUtcNow().ToUnixTimeMilliseconds());
            var oldest = _at - (long)Keep.TotalMilliseconds;
            var here = new HashSet<Guid>(positions.Count);
            foreach (var (roomId, id, position) in positions)
            {
                here.Add(id);
                if (!_trails.TryGetValue(id, out var trail))
                {
                    _trails[id] = trail = new Trail { RoomId = roomId };
                }
                if (trail.Last is not { } last || Distance(last, position) >= SmallestMove)
                {
                    var point = new PathPoint(_at, position);
                    trail.Points.Enqueue(point);
                    paths.Add(roomId, id, point);
                    trail.Last = position;
                }
                while (trail.Points.TryPeek(out var first) && first.At < oldest)
                {
                    trail.Points.Dequeue();
                }
            }
            foreach (var gone in _trails.Keys.Where(id => !here.Contains(id)).ToList())
            {
                _trails.Remove(gone);
            }
        }
    }

    /// <summary>The room's trails, or only the points newer than <paramref name="after"/>; everyone who has one is listed.</summary>
    public RoomTrailsReply Read(Guid roomId, long? after = null)
    {
        lock (_lock)
        {
            return new RoomTrailsReply(_at, (int)Keep.TotalSeconds,
                [.. _trails.Where(t => t.Value.RoomId == roomId).Select(t => new ParticipantTrail(t.Key,
                    [.. t.Value.Points.Where(p => after is null || p.At > after).Select(ToJson)]))]);
        }
    }

    internal static double[] ToJson(PathPoint p) =>
        [p.At, Math.Round(p.Position.X, 1), Math.Round(p.Position.Y, 1), Math.Round(p.Position.Z, 1)];

    private static double Distance(Vec3 a, Vec3 b) =>
        Math.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)) + ((a.Z - b.Z) * (a.Z - b.Z)));
}
