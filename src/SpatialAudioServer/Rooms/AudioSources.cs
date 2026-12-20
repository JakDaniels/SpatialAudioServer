// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json.Serialization;

namespace SpatialAudioServer.Rooms;

/// <summary>
/// Something played into a room (rain, a fountain, music): heard by everyone there from its place, but not a
/// participant: it hears nothing and is not counted as a person (PLAN.md "Audio sources", #58). Kept with the room.
/// </summary>
/// <param name="Url"><c>file:NAME</c>: a file in the server's media folder (<see cref="Media.SourceFiles"/>).</param>
/// <param name="Volume">1 = as recorded.</param>
/// <param name="Playing">False: paused, where it was.</param>
/// <param name="Owner">Whatever the program that added it wants to know it by (an in-world object's UUID).</param>
public sealed record AudioSourceSnapshot(
    Guid Id, Guid RoomId, string Name, string Url, Vec3 Position, double Volume, bool Loop, bool Playing, string? Owner, DateTimeOffset CreatedAt)
{
    /// <summary>Stereo: where the right channel is heard from, and the left from <see cref="Position"/>. Null: mono, mixed down if need be.</summary>
    public Vec3? RightPosition { get; init; }

    /// <summary>Where it has got to.</summary>
    [JsonIgnore]
    public PlayClock Clock { get; init; } = new(TimeSpan.Zero, CreatedAt, 0);

    /// <summary>How far into the file it is (a loop: counted on through every round) if it has played on since.</summary>
    public TimeSpan PositionAt(DateTimeOffset now) => Clock.Position + (Playing && now > Clock.At ? now - Clock.At : TimeSpan.Zero);
}

/// <summary>
/// A source was at <paramref name="Position"/> at <paramref name="At"/>, and has played on since unless paused: also
/// while the room is empty and nothing is decoded, so it carries on from where it would have reached.
/// </summary>
/// <param name="Jump">Changes when the position does not follow from before (started again, another file).</param>
public sealed record PlayClock(TimeSpan Position, DateTimeOffset At, int Jump);

public enum AudioSourceStatus
{
    /// <summary>Nobody is in the room, so nothing is played; it goes on in time all the same.</summary>
    Waiting,
    Starting,
    Playing,
    Paused,
    /// <summary>Played to its end (not a loop).</summary>
    Ended,
    /// <summary>No such file in the media folder, or not one that may be played.</summary>
    FileNotFound,
    /// <summary>The file could not be played; the server's log says why.</summary>
    Failed,
    /// <summary>A web stream is being connected to, or is filling up before it plays.</summary>
    Buffering,
    /// <summary>A web stream stopped or could not be reached: it is tried again, less often each time.</summary>
    Reconnecting,
    /// <summary>A web address the server may not reach (private, local or link-local; Media:Sources:AllowedHosts).</summary>
    Refused,
    /// <summary>The room does not play sources: it is not spatial, its engine is not <c>acoustic</c>, or they are turned off.</summary>
    NotHeard,
}

/// <summary>A source as the API shows it.</summary>
/// <param name="DurationSeconds">The file's length; null until it has been opened.</param>
/// <param name="PositionSeconds">How far into the file it is.</param>
public sealed record AudioSourceDetails(
    Guid Id, Guid RoomId, string Name, string Url, Vec3 Position, double Volume, bool Loop, bool Playing, string? Owner,
    DateTimeOffset CreatedAt, AudioSourceStatus Status, double? PositionSeconds, double? DurationSeconds, Vec3? RightPosition = null);

/// <summary>What the media layer knows of a source: null status while the room's media is not running.</summary>
public sealed record AudioSourceState(AudioSourceStatus? Status, TimeSpan? Duration);

/// <summary>What the admin pages need for adding a source.</summary>
/// <param name="Folder">Where on the server the files are.</param>
/// <param name="Files">The names of those that can be played.</param>
public sealed record SourceChoices(bool Enabled, string Folder, IReadOnlyList<string> Files, int MaxPerRoom, int MaxTotal, bool Streams = false);

public sealed record AddSourceCommand(
    string? Name, string? Url, Vec3? Position, double? Volume = null, bool? Loop = null, bool? Playing = null, string? Owner = null,
    Vec3? RightPosition = null);

/// <param name="Stereo">False: back to mono, without a right position.</param>
/// <param name="Restart">True: play from the beginning (also after the end, or to try a failed file again).</param>
public sealed record UpdateSourceCommand(
    string? Name = null, string? Url = null, Vec3? Position = null, double? Volume = null, bool? Loop = null, bool? Playing = null,
    bool? Restart = null, string? Owner = null, Vec3? RightPosition = null, bool? Stereo = null);

/// <summary>Either place, or both.</summary>
public sealed record SourceMove(Guid Id, Vec3? Position = null, Vec3? RightPosition = null);

/// <summary>Several sources' positions at once, for sources that move.</summary>
public sealed record MoveSourcesCommand(IReadOnlyList<SourceMove>? Sources);

/// <param name="Unknown">Ids that are not sources in the room.</param>
public sealed record MoveSourcesResult(int Moved, IReadOnlyList<Guid> Unknown);
