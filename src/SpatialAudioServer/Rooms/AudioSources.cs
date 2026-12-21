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

    /// <summary>Which way it faces (any length; null: east, +x). Heard only through a <see cref="Shape"/> other than everywhere.</summary>
    public Vec3? Direction { get; init; }

    /// <summary>How its level depends on the direction it is heard from: one of <see cref="SourceShapes.Names"/>.</summary>
    public string Shape { get; init; } = SourceShapes.Everywhere;

    /// <summary>The cone's values for the <c>custom</c> shape; null otherwise.</summary>
    public SourceCone? Cone { get; init; }

    /// <summary>Metres to silence: the room's distance curve stretched to it. Null: the room's own.</summary>
    public double? Range { get; init; }

    /// <summary>
    /// Stereo: degrees each side is turned towards the middle about the vertical (left clockwise, right anticlockwise
    /// seen from above); negative turns them outwards. 0: both face <see cref="Direction"/>.
    /// </summary>
    public double ToeIn { get; init; }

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

/// <summary>
/// A direction cone (acousticmultimixer's pad properties): full level within <paramref name="Inner"/> (the whole angle,
/// degrees, around the way it faces), <paramref name="OuterGain"/> beyond <paramref name="Outer"/>, and a low-pass at
/// <paramref name="OuterCutoff"/> Hz there (20000: none).
/// </summary>
public sealed record SourceCone(double Inner, double Outer, double OuterGain, double OuterCutoff);

/// <summary>The named shapes (PLAN.md "Audio sources", decided 2026-12-20). Their values are a first guess, to tune by ear.</summary>
public static class SourceShapes
{
    public const string Everywhere = "everywhere";
    public const string Custom = "custom";

    private static readonly Dictionary<string, SourceCone> Cones = new(StringComparer.Ordinal)
    {
        [Everywhere] = new(360, 360, 0, 20000),
        // A loudspeaker cabinet: clear in front, duller and quieter behind.
        ["speaker"] = new(90, 220, 0.3, 3000),
        // Between the two: a speaker that beams more, as real ones do in the treble.
        ["tight-speaker"] = new(60, 160, 0.2, 2500),
        // A horn or megaphone: a narrow beam, little behind.
        ["horn"] = new(40, 120, 0.1, 2000),
    };

    public static IReadOnlyList<string> Names { get; } = [.. Cones.Keys, Custom];

    /// <summary>The cone a source has: its shape's, or its own for <c>custom</c>.</summary>
    public static SourceCone ConeOf(AudioSourceSnapshot source) =>
        source.Shape == Custom && source.Cone is { } cone ? cone : Cones.GetValueOrDefault(source.Shape, Cones[Everywhere]);
}

/// <summary>A source as the API shows it.</summary>
/// <param name="DurationSeconds">The file's length; null until it has been opened.</param>
/// <param name="PositionSeconds">How far into the file it is.</param>
public sealed record AudioSourceDetails(
    Guid Id, Guid RoomId, string Name, string Url, Vec3 Position, double Volume, bool Loop, bool Playing, string? Owner,
    DateTimeOffset CreatedAt, AudioSourceStatus Status, double? PositionSeconds, double? DurationSeconds, Vec3? RightPosition = null,
    Vec3? Direction = null, string Shape = SourceShapes.Everywhere, SourceCone? Cone = null, double? Range = null, double ToeIn = 0);

/// <summary>What the media layer knows of a source: null status while the room's media is not running.</summary>
public sealed record AudioSourceState(AudioSourceStatus? Status, TimeSpan? Duration);

/// <summary>What the admin pages need for adding a source.</summary>
/// <param name="Folder">Where on the server the files are.</param>
/// <param name="Files">The names of those that can be played.</param>
public sealed record SourceChoices(bool Enabled, string Folder, IReadOnlyList<string> Files, int MaxPerRoom, int MaxTotal, bool Streams = false);

/// <param name="Shape">everywhere, speaker, horn, or custom (with <paramref name="Cone"/>; a cone alone means custom).</param>
/// <param name="Range">Metres to silence; 0: the room's own.</param>
/// <param name="ToeIn">Stereo: degrees each side turns towards the middle (-90 to 90).</param>
public sealed record AddSourceCommand(
    string? Name, string? Url, Vec3? Position, double? Volume = null, bool? Loop = null, bool? Playing = null, string? Owner = null,
    Vec3? RightPosition = null, Vec3? Direction = null, string? Shape = null, SourceCone? Cone = null, double? Range = null,
    double? ToeIn = null);

/// <param name="Stereo">False: back to mono, without a right position.</param>
/// <param name="Restart">True: play from the beginning (also after the end, or to try a failed file again).</param>
public sealed record UpdateSourceCommand(
    string? Name = null, string? Url = null, Vec3? Position = null, double? Volume = null, bool? Loop = null, bool? Playing = null,
    bool? Restart = null, string? Owner = null, Vec3? RightPosition = null, bool? Stereo = null, Vec3? Direction = null,
    string? Shape = null, SourceCone? Cone = null, double? Range = null, double? ToeIn = null);

/// <summary>Either place, or both, and which way it faces.</summary>
public sealed record SourceMove(Guid Id, Vec3? Position = null, Vec3? RightPosition = null, Vec3? Direction = null);

/// <summary>Several sources' positions at once, for sources that move.</summary>
public sealed record MoveSourcesCommand(IReadOnlyList<SourceMove>? Sources);

/// <param name="Unknown">Ids that are not sources in the room.</param>
public sealed record MoveSourcesResult(int Moved, IReadOnlyList<Guid> Unknown);
