// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using SpatialAudioServer.Rooms;

namespace SpatialAudioServer.LoadTest;

/// <summary>
/// The region a room belongs to, as the OpenSim module records it in the room's metadata (<c>"region": {"x", "y",
/// "sizeX", "sizeY"}</c>: its south-west corner in global metres and its size, so var-regions work too).
/// </summary>
public sealed record RoomRegion(double X, double Y, double SizeX, double SizeY)
{
    /// <summary>The region in a room's JSON (GET /api/rooms/{id}), or null when the room has none (e.g. a web room).</summary>
    public static RoomRegion? From(JsonElement room)
    {
        if (!room.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object
            || !metadata.TryGetProperty("region", out var region) || region.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        double? Get(string name) => region.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
        return Get("x") is { } x && Get("y") is { } y && Get("sizeX") is { } sx && Get("sizeY") is { } sy && sx > 0 && sy > 0
            ? new RoomRegion(x, y, sx, sy)
            : null;
    }
}

/// <summary>
/// What a room-mode bot says: "Hello, I am, Bot 3 at position 1 2 8. 6 4. 2 2." in whole metres, region-local, each
/// coordinate digit by digit and ending in a full stop (its last digit falls, as at the end of a sentence). With the
/// room's <see cref="RoomRegion"/> the region's corner is taken off (a bot over the border says where it is relative to
/// this region); without one, a global position is wrapped by <c>--region-size</c> (256 m by default). Negative
/// values (web rooms round 0, 0) are said as they are.
/// </summary>
public static class SpokenPosition
{
    public static (int X, int Y, int Z) Local(Vec3 position, RoomRegion? region, int regionSize)
    {
        if (region is not null)
        {
            return (Whole(position.X - region.X), Whole(position.Y - region.Y), Whole(position.Z));
        }
        static int Wrap(int v, int size) => v >= 0 ? v % size : v;
        return (Wrap(Whole(position.X), regionSize), Wrap(Whole(position.Y), regionSize), Whole(position.Z));
    }

    /// <summary>The line as text (for flite and the console): "Hello, I am, Bot 3 at position 1 2 8. 6 4. 2 2."</summary>
    public static string Text(string name, int number, (int X, int Y, int Z)? at) =>
        $"Hello, I am, {name} {number}" + (at is { } p ? $" at position {Digits(p.X)} {Digits(p.Y)} {Digits(p.Z)}" : ".");

    private static string Digits(int value) => string.Join(' ', Words(value)).Replace("-end", ".", StringComparison.Ordinal);

    /// <summary>
    /// A whole number as the words the pre-rendered clips hold, digit by digit: 128 → 1, 2, 8-end; −7 → minus, 7-end.
    /// Each is a clip key (<c>num-{word}.ogg</c>); a digit is rendered as "three," (the voice carries on) and its
    /// <c>-end</c> clip as "three." (the voice falls, closing the number).
    /// </summary>
    public static IReadOnlyList<string> Words(int value)
    {
        var words = new List<string>();
        if (value < 0)
        {
            words.Add("minus");
        }
        words.AddRange(Math.Abs((long)value).ToString(CultureInfo.InvariantCulture).Select(d => d.ToString()));
        words[^1] += "-end";
        return words;
    }

    /// <summary>Every number word <see cref="Words"/> uses: the clips scripts/render-voices.py renders.</summary>
    public static IReadOnlyList<string> AllWords { get; } =
        [.. Enumerable.Range(0, 10).Select(n => n.ToString(CultureInfo.InvariantCulture)),
         .. Enumerable.Range(0, 10).Select(n => $"{n}-end"), "minus"];

    private static int Whole(double v) => (int)Math.Round(v, MidpointRounding.AwayFromZero);
}
