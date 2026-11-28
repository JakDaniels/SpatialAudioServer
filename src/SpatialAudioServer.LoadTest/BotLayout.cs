// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using SpatialAudioServer.Rooms;

namespace SpatialAudioServer.LoadTest;

/// <summary>Where room-mode bot <see cref="Index"/> stands: compass point <see cref="Octant"/> on ring <see cref="Ring"/>.</summary>
/// <param name="Octant">0 = east, then anticlockwise: 1 north-east, 2 north, … 7 south-east.</param>
public sealed record BotPlace(int Index, int Ring, int Octant, double Distance)
{
    public double Angle => Octant * Math.PI / 4;

    public Vec3 Position => new(Math.Round(Distance * Math.Cos(Angle), 3), Math.Round(Distance * Math.Sin(Angle), 3), 0);
}

/// <summary>
/// Spatial room mode: bots stand on the 8 compass points of rings round the centre (where the browser client puts
/// you, facing east). Bots 1–8 are on the first ring (<c>--radius</c>, default 5 m), 9–16 on the next, 10 m further out,
/// and so on, so each bot's direction is exact and the outer rings test distance. A ring with fewer than 8 bots
/// spreads them evenly (4 bots: east, north, west, south).
/// </summary>
public static class BotLayout
{
    public const int PerRing = 8;
    public const double RingSpacing = 10;

    private static readonly string[] Short =
        ["in front (east)", "front-left (north-east)", "left (north)", "behind-left (north-west)", "behind (west)",
         "behind-right (south-west)", "right (south)", "front-right (south-east)"];

    public static BotPlace Place(int index, int count, double radius)
    {
        var ring = index / PerRing;
        var inRing = Math.Min(PerRing, count - ring * PerRing);
        var octant = (int)Math.Round(index % PerRing * (double)PerRing / inRing) % PerRing;
        return new BotPlace(index, ring, octant, radius + ring * RingSpacing);
    }

    /// <summary>For the console: "behind-left (north-west)".</summary>
    public static string Describe(int octant) => Short[octant];
}

/// <summary>A randomly placed bot (<c>--random</c>): where it stands (global) and which way it faces.</summary>
/// <param name="Facing">Degrees anticlockwise from east (0 = east, 90 = north), as OpenSim turns.</param>
public sealed record RandomPlace(Vec3 Position, double Facing)
{
    /// <summary>The facing as a rotation about the vertical axis.</summary>
    public Quat Orientation
    {
        get
        {
            var half = Facing * Math.PI / 360;
            return new Quat(0, 0, Math.Round(Math.Sin(half), 6), Math.Round(Math.Cos(half), 6));
        }
    }
}

/// <summary>
/// <c>--random</c>: bots stand anywhere in an area, facing any way. The area is the room's region (or, with a size, a
/// square of that size round the centre, kept inside the region); all stand at the centre's height.
/// </summary>
public static class RandomLayout
{
    /// <summary>How far in from the area's edges bots stand, so none is on a region border.</summary>
    public const double Margin = 1;

    /// <summary>
    /// The area bots may stand in: the region (from the room, else the <paramref name="regionSize"/> square holding the
    /// centre), or a <paramref name="size"/> m square round the centre clipped to that region.
    /// </summary>
    public static (double MinX, double MinY, double MaxX, double MaxY) Area(Vec3 centre, RoomRegion? region, int regionSize, double? size)
    {
        var r = region ?? new RoomRegion(Math.Floor(centre.X / regionSize) * regionSize, Math.Floor(centre.Y / regionSize) * regionSize,
            regionSize, regionSize);
        double minX = r.X + Margin, minY = r.Y + Margin, maxX = r.X + r.SizeX - Margin, maxY = r.Y + r.SizeY - Margin;
        if (size is { } s)
        {
            minX = Math.Max(minX, centre.X - s / 2);
            maxX = Math.Min(maxX, centre.X + s / 2);
            minY = Math.Max(minY, centre.Y - s / 2);
            maxY = Math.Min(maxY, centre.Y + s / 2);
        }
        return maxX > minX && maxY > minY
            ? (minX, minY, maxX, maxY)
            : throw new ArgumentException("--random: the area round the centre is outside the region.");
    }

    public static IReadOnlyList<RandomPlace> Places(int count, Random random, (double MinX, double MinY, double MaxX, double MaxY) area, double z) =>
        Enumerable.Range(0, count).Select(_ => new RandomPlace(
            new Vec3(Math.Round(area.MinX + random.NextDouble() * (area.MaxX - area.MinX), 2),
                Math.Round(area.MinY + random.NextDouble() * (area.MaxY - area.MinY), 2), z),
            Math.Round(random.NextDouble() * 360, 1))).ToList();
}
