// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Microsoft.Extensions.Options;
using SpatialAudioServer.Api;
using SpatialAudioServer.Configuration;
using SpatialAudioServer.Hosting;
using SpatialAudioServer.Media;
using SpatialAudioServer.Rooms;
using SpatialAudioServer.Storage;

namespace SpatialAudioServer.Monitoring;

/// <summary>When the HTTPS certificate in use runs out; null without HTTPS. Set when the listeners are opened.</summary>
public sealed class ServerCertificate
{
    public DateTimeOffset? Expires { get; set; }
}

/// <param name="Severity"><see cref="Quality.Poor"/>: worth a look; <see cref="Quality.Bad"/>: wrong.</param>
/// <param name="Room">The room it is about, if it is about one.</param>
/// <param name="Connection">The program (<see cref="Connections"/>) it is about, if it is about one.</param>
public sealed record DashboardProblem(Quality Severity, string Text, Guid? Room = null, string? RoomName = null, Guid? Connection = null);

public sealed record DashboardRoom(Guid Id, string Name, int People, int MaxPeople, int Talking, int Poor, double NetIn, double NetOut);

public sealed record DashboardKey(string Label, DateTimeOffset? LastUsedAt, DateTimeOffset? ExpiresAt);

public sealed record DashboardServer(
    string Version, DateTimeOffset StartedAt, string? Gstreamer, int Processors, long MachineMemory, long? DiskFree, long? DiskSize,
    long DatabaseSize, DateTimeOffset? CertificateExpires, int FailedSignIns, IReadOnlyList<DashboardKey> ApiKeys);

/// <param name="At">When the load was read; null with <paramref name="Now"/> in the first seconds after a start.</param>
/// <param name="Rooms">The busiest rooms.</param>
/// <param name="SecondsToNext">How often there are new figures: 2 s, or 10 s while the machine is busy.</param>
public sealed record DashboardResponse(
    DateTimeOffset? At, LoadSample? Now, int StoredRooms, LimitOptions Limits,
    IReadOnlyList<DashboardProblem> Problems, IReadOnlyList<DashboardRoom> Rooms, DashboardServer Server, double SecondsToNext);

/// <summary>What the admin UI's first page shows, except the graphs: the load now, and what needs attention.</summary>
public sealed class Dashboard(
    LoadMonitor monitor, RoomManager rooms, GstRuntime gst, Database database, ApiKeyStore apiKeys, ActivityLog activity,
    ServerClock clock, ServerCertificate certificate, Connections connections, IOptions<LimitOptions> limits, TimeProvider time)
{
    private const int BusiestRooms = 8;
    private const double VeryBusyPercent = 90;
    private const long MiB = 1024 * 1024, LowDisk = 1024 * MiB, VeryLowDisk = 200 * MiB;
    private const int ManyFailedSignIns = 10;

    public DashboardResponse Read()
    {
        var now = time.GetUtcNow();
        var reading = monitor.Latest();
        var (diskFree, diskSize) = Disk();
        var server = new DashboardServer(
            AppVersion.Informational, clock.StartedAt, gst.Status.Version, Environment.ProcessorCount,
            GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, diskFree, diskSize, DatabaseSize(), certificate.Expires,
            activity.Events(new EventFilter(From: now - TimeSpan.FromDays(1), Kinds: ["admin.login-failed"]), new EventPosition(), 1).Total,
            [.. apiKeys.List().Where(k => k.RevokedAt is null).Select(k => new DashboardKey(k.Label, k.LastUsedAt, k.ExpiresAt))]);
        var busiest = (reading?.Rooms ?? [])
            .Select(r => new DashboardRoom(r.Id, r.Name, r.People.Count, r.MaxParticipants, r.People.Count(p => p.Talking),
                r.People.Count(p => p.Quality is Quality.Poor or Quality.Bad), r.NetIn, r.NetOut))
            .OrderByDescending(r => r.People).ThenByDescending(r => r.Talking).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Take(BusiestRooms).ToList();
        var problems = ServerProblems(now, reading, server).Concat(RoomProblems(reading));
        return new DashboardResponse(reading?.At, reading?.Load, rooms.RoomCount, limits.Value,
            [.. problems.OrderByDescending(p => p.Severity)], busiest, server, monitor.WatchedInterval.TotalSeconds);
    }

    private IEnumerable<DashboardProblem> ServerProblems(DateTimeOffset now, LoadReading? reading, DashboardServer server)
    {
        if (!gst.Status.Enabled)
        {
            yield return new(Quality.Bad, "Media is switched off (Media:Enabled), so nobody can talk.");
        }
        if (reading?.MachineCpuMinute is >= LoadMonitor.BusyPercent and var busy)
        {
            yield return new(busy >= VeryBusyPercent ? Quality.Bad : Quality.Poor,
                Text($"The machine's processors were {busy:0}% busy over the last minute; sound may break up."));
        }
        if (server.DiskFree is < LowDisk and var free)
        {
            yield return new(free < VeryLowDisk ? Quality.Bad : Quality.Poor, Text($"Only {free / MiB} MB free on the disk with the database."));
        }
        if (server.CertificateExpires is { } expires && expires - now < TimeSpan.FromDays(14))
        {
            yield return expires <= now
                ? new(Quality.Bad, "The HTTPS certificate in use has expired. Restart the server after renewing it.")
                : new(Quality.Poor, Text($"The HTTPS certificate in use expires in {Math.Ceiling((expires - now).TotalDays):0} day(s). Restart the server after renewing it."));
        }
        foreach (var key in server.ApiKeys)
        {
            if (key.ExpiresAt is { } end && end - now < TimeSpan.FromDays(14))
            {
                yield return end <= now
                    ? new(Quality.Poor, $"The API key “{key.Label}” has expired.")
                    : new(Quality.Poor, Text($"The API key “{key.Label}” expires in {Math.Ceiling((end - now).TotalDays):0} day(s)."));
            }
        }
        foreach (var (id, name, lastSeen) in connections.Lost())
        {
            yield return new(Quality.Poor, $"{name} went quiet without signing off; last heard from {Ago(now - lastSeen)} ago.", Connection: id);
        }
        if (server.FailedSignIns >= ManyFailedSignIns)
        {
            yield return new(Quality.Poor, $"{server.FailedSignIns} failed attempts to sign in here in the last 24 hours.");
        }
        if (rooms.RoomCount >= limits.Value.MaxRooms)
        {
            yield return new(Quality.Poor, $"The server has all the rooms it may have ({limits.Value.MaxRooms}): no more can be made.");
        }
        if (rooms.ParticipantCount >= limits.Value.MaxParticipantsTotal)
        {
            yield return new(Quality.Bad, $"The server is full ({limits.Value.MaxParticipantsTotal} people): nobody else can join.");
        }
    }

    private static IEnumerable<DashboardProblem> RoomProblems(LoadReading? reading)
    {
        foreach (var room in reading?.Rooms ?? [])
        {
            if (room.People.Count >= room.MaxParticipants)
            {
                yield return new(Quality.Poor, $"Full ({room.MaxParticipants} people): nobody else can join.", room.Id, room.Name);
            }
            foreach (var person in room.People)
            {
                if (person.Quality is Quality.Poor or Quality.Bad)
                {
                    yield return new(person.Quality.Value, $"{person.Name}: {Reason(person)}", room.Id, room.Name);
                }
            }
        }
    }

    private static string Reason(PersonLoad person)
    {
        if (person.State is ParticipantState.Disconnected or ParticipantState.Failed)
        {
            return "connection lost";
        }
        var reasons = new List<string>();
        if (person.LossPercent >= ConnectionQuality.PoorLossPercent)
        {
            reasons.Add(Text($"{person.LossPercent:0}% of the sound is lost"));
        }
        if (person.RoundTripMs >= ConnectionQuality.PoorRoundTripMs)
        {
            reasons.Add(Text($"long delay ({person.RoundTripMs:0} ms there and back)"));
        }
        return string.Join(", ", reasons);
    }

    private static string Ago(TimeSpan ago) =>
        ago.TotalHours < 2 ? Text($"{ago.TotalMinutes:0} minutes") : ago.TotalDays < 2 ? Text($"{ago.TotalHours:0} hours") : Text($"{ago.TotalDays:0} days");

    private static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private (long? Free, long? Size) Disk()
    {
        try
        {
            var drive = new DriveInfo(Path.GetDirectoryName(database.Path)!);
            return (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (null, null); // a network folder on Windows, say
        }
    }

    private long DatabaseSize() =>
        new[] { database.Path, database.Path + "-wal" }.Select(p => new FileInfo(p)).Where(f => f.Exists).Sum(f => f.Length);
}
