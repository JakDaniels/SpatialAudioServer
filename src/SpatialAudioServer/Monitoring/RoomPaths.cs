// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Options;
using SpatialAudioServer.Configuration;
using SpatialAudioServer.Rooms;
using SpatialAudioServer.Storage;

namespace SpatialAudioServer.Monitoring;

/// <param name="Recording">Whether paths are being recorded now (Storage:RecordPaths).</param>
/// <param name="SpacingSeconds">0, or the least time between a person's points: there were too many to send them all.</param>
/// <param name="Earlier">When someone was last here before this period.</param>
/// <param name="Later">When someone next came after it.</param>
public sealed record RoomPathsReply(
    long From, long To, bool Recording, double SpacingSeconds, DateTimeOffset? Earlier, DateTimeOffset? Later, IReadOnlyList<RecordedPath> People);

/// <summary>One stay in the room: someone who came back has another.</summary>
/// <param name="Points">Oldest first, each [when (Unix milliseconds), x, y, z]; the first may be from before the period: where they already were.</param>
public sealed record RecordedPath(
    Guid Id, string DisplayName, string? ExternalId, DateTimeOffset JoinedAt, DateTimeOffset? LeftAt, IReadOnlyList<double[]> Points);

/// <summary>
/// Records how the people in spatial rooms move, for the map's playback (#55): <see cref="RoomTrails"/> hands over the
/// points it keeps, and they are written once a minute. Kept as long as the event log, within a size; a deleted room's paths
/// go with it.
/// </summary>
public sealed class RoomPaths(
    PathStore store, ActivityLog activity, RoomManager rooms, IOptions<StorageOptions> options, TimeProvider time, ILogger<RoomPaths> log)
{
    public static readonly TimeSpan LongestPeriod = TimeSpan.FromDays(7);

    /// <summary>The most points in one reply.</summary>
    public const int MaxPoints = 40_000;

    private const int MaxSessions = 5000, MaxWaiting = 200_000, TrimBatch = 500;

    private readonly Lock _lock = new(), _saving = new();
    private Dictionary<Guid, (Guid RoomId, List<PathPoint> Points)> _waiting = [];
    private int _waitingPoints;
    private bool _failing, _full;

    public bool Recording => options.Value.RecordPaths;

    public void Add(Guid roomId, Guid participantId, PathPoint point)
    {
        if (!Recording)
        {
            return;
        }
        lock (_lock)
        {
            if (_waitingPoints >= MaxWaiting)
            {
                return; // the disk has been failing for a long time
            }
            if (!_waiting.TryGetValue(participantId, out var path))
            {
                _waiting[participantId] = path = (roomId, []);
            }
            path.Points.Add(point);
            _waitingPoints++;
        }
    }

    /// <summary>Writes what is waiting. If that fails it goes on waiting, and the log says so once.</summary>
    public void Save()
    {
        lock (_saving) // a reader that comes meanwhile waits, and then finds them written
        {
            Dictionary<Guid, (Guid RoomId, List<PathPoint> Points)> paths;
            lock (_lock)
            {
                if (_waitingPoints == 0)
                {
                    return;
                }
                (paths, _waiting, _waitingPoints) = (_waiting, [], 0);
            }
            try
            {
                store.Add([.. paths.Select(p => (p.Value.RoomId, p.Key, (IReadOnlyList<PathPoint>)p.Value.Points))]);
                _failing = false;
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    foreach (var (id, newer) in _waiting)
                    {
                        if (paths.TryGetValue(id, out var older))
                        {
                            older.Points.AddRange(newer.Points);
                        }
                        else
                        {
                            paths[id] = newer;
                        }
                    }
                    _waiting = paths;
                    _waitingPoints = paths.Values.Sum(p => p.Points.Count);
                }
                if (!_failing)
                {
                    _failing = true;
                    log.LogError(ex, "Recording people's paths in {File} failed; trying again every minute", store.Path);
                }
            }
        }
    }

    /// <summary>Deletes a little of what is not to be kept; returns whether there may be more.</summary>
    public bool Trim()
    {
        if (!File.Exists(store.Path))
        {
            return false;
        }
        if (options.Value.KeepEventsFor is var keep && keep > TimeSpan.Zero &&
            store.DeleteOldest((time.GetUtcNow() - keep).ToUnixTimeMilliseconds(), TrimBatch) > 0)
        {
            return true;
        }
        var existing = rooms.RoomIds();
        foreach (var gone in store.Rooms().Where(id => !existing.Contains(id)))
        {
            if (store.DeleteRoom(gone, TrimBatch) > 0)
            {
                return true;
            }
        }
        if (options.Value.MaxPathsMegabytes is var max && max > 0 && store.Size() > max * 1024L * 1024L)
        {
            if (!_full)
            {
                _full = true;
                log.LogWarning("The recorded paths have reached {Max} MB (Storage:MaxPathsMegabytes): deleting the oldest", max);
            }
            return store.DeleteOldest(long.MaxValue, TrimBatch) > 0;
        }
        return false;
    }

    public RoomPathsReply Read(Guid roomId, long from, long to, CancellationToken cancel = default)
    {
        Save();
        DateTimeOffset start = DateTimeOffset.FromUnixTimeMilliseconds(from), end = DateTimeOffset.FromUnixTimeMilliseconds(to);
        var (earlier, later) = activity.SessionsAround(roomId, start, end);
        var people = new List<(SessionRecord Session, IReadOnlyList<PathPoint> Points)>();
        if (File.Exists(store.Path))
        {
            foreach (var session in activity.SessionsBetween(roomId, start, end, MaxSessions))
            {
                cancel.ThrowIfCancellationRequested();
                if (store.Read(roomId, session.ParticipantId, from, to) is { Count: > 0 } points)
                {
                    people.Add((session, points));
                }
            }
        }
        var spacing = 0L;
        while (people.Sum(p => p.Points.Count) is var total && total > MaxPoints && spacing < to - from)
        {
            cancel.ThrowIfCancellationRequested();
            spacing = spacing == 0 ? 2000 : spacing * 2;
            people = [.. people.Select(p => (p.Session, Thin(p.Points, spacing)))];
        }
        return new RoomPathsReply(from, to, Recording, spacing / 1000.0, earlier, later,
            [.. people.Select(p => new RecordedPath(p.Session.ParticipantId, p.Session.DisplayName, p.Session.ExternalId, p.Session.JoinedAt, p.Session.LeftAt,
                [.. p.Points.Select(RoomTrails.ToJson)]))]);
    }

    /// <summary>At most one point in each <paramref name="spacing"/> ms, and always the last: where they ended up.</summary>
    private static List<PathPoint> Thin(IReadOnlyList<PathPoint> points, long spacing)
    {
        var kept = new List<PathPoint> { points[0] };
        for (var i = 1; i < points.Count; i++)
        {
            if (i == points.Count - 1 || points[i].At - kept[^1].At >= spacing)
            {
                kept.Add(points[i]);
            }
        }
        return kept;
    }
}
