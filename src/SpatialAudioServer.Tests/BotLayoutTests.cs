// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using SpatialAudioServer.LoadTest;

namespace SpatialAudioServer.Tests;

/// <summary>Where room-mode bots stand in spatial rooms: exact compass points on rings 10 m apart.</summary>
public sealed class BotLayoutTests
{
    [Fact]
    public void Four_bots_stand_east_north_west_and_south_on_the_first_ring()
    {
        var places = Enumerable.Range(0, 4).Select(i => BotLayout.Place(i, 4, radius: 5)).ToList();

        Assert.Equal([0, 2, 4, 6], places.Select(p => p.Octant));
        Assert.All(places, p => Assert.Equal(5, p.Distance));
        Assert.Equal(new Rooms.Vec3(5, 0, 0), places[0].Position);
        Assert.Equal(new Rooms.Vec3(0, 5, 0), places[1].Position); // north: on the left of a listener facing east
    }

    [Fact]
    public void Bots_beyond_eight_go_on_rings_further_out()
    {
        var places = Enumerable.Range(0, 12).Select(i => BotLayout.Place(i, 12, radius: 5)).ToList();

        Assert.Equal(Enumerable.Range(0, 8), places.Take(8).Select(p => p.Octant)); // a full ring: every compass point
        Assert.All(places.Take(8), p => Assert.Equal(5, p.Distance));
        Assert.Equal([0, 2, 4, 6], places.Skip(8).Select(p => p.Octant)); // 4 on the second ring, spread evenly
        Assert.All(places.Skip(8), p => Assert.Equal(15, p.Distance));
        Assert.Equal(35, BotLayout.Place(31, 32, radius: 5).Distance);
    }

    [Fact]
    public void Random_bots_stand_inside_the_region_with_a_margin_at_the_centre_s_height()
    {
        var region = new RoomRegion(256000, 256000, 512, 512);
        var area = RandomLayout.Area(new Rooms.Vec3(256100, 256100, 23), region, regionSize: 256, size: null);

        Assert.Equal((256001, 256001, 256511, 256511), area);
        var places = RandomLayout.Places(32, new Random(7), area, z: 23);
        Assert.All(places, p =>
        {
            Assert.InRange(p.Position.X, area.MinX, area.MaxX);
            Assert.InRange(p.Position.Y, area.MinY, area.MaxY);
            Assert.Equal(23, p.Position.Z);
            Assert.InRange(p.Facing, 0, 360);
        });
        Assert.Equal(places, RandomLayout.Places(32, new Random(7), area, z: 23)); // a seed repeats the layout
    }

    [Fact]
    public void A_random_square_round_the_centre_is_kept_inside_the_region()
    {
        // No region in the room: the 256 m square holding the centre; a 40 m square 10 m from its west edge is clipped.
        var area = RandomLayout.Area(new Rooms.Vec3(256010, 256128, 22), region: null, regionSize: 256, size: 40);

        Assert.Equal((256001, 256108, 256030, 256148), area);
    }

    [Fact]
    public void A_random_bot_s_facing_is_a_turn_about_the_vertical()
    {
        var north = new RandomPlace(new Rooms.Vec3(0, 0, 0), 90).Orientation;

        Assert.Equal(new Rooms.Quat(0, 0, Math.Round(Math.Sqrt(0.5), 6), Math.Round(Math.Sqrt(0.5), 6)), north);
    }
}
