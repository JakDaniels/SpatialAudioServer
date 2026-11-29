// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using SpatialAudioServer.LoadTest;
using SpatialAudioServer.Rooms;

namespace SpatialAudioServer.Tests;

/// <summary>What room-mode bots say: "Hello, I am, Bot 3 at position 3 3. 2 5 6. 1 0 0." (region-local whole metres).</summary>
public sealed class SpokenPositionTests
{
    [Fact]
    public void A_bot_says_its_name_and_where_it_stands()
    {
        Assert.Equal("Hello, I am, Bot 3 at position 3 3. 2 5 6. 1 0 0.", SpokenPosition.Text("Bot", 3, (33, 256, 100)));
        Assert.Equal("Hello, I am, Bot 3.", SpokenPosition.Text("Bot", 3, null));
    }

    [Fact]
    public void The_room_s_region_gives_the_corner_to_take_off_even_for_var_regions()
    {
        var room = JsonDocument.Parse("""{"metadata":{"region":{"x":256000,"y":256000,"sizeX":512,"sizeY":512}}}""").RootElement;
        var region = RoomRegion.From(room);

        Assert.Equal(new RoomRegion(256000, 256000, 512, 512), region);
        Assert.Equal((300, 5, 22), SpokenPosition.Local(new Vec3(256299.6, 256005.2, 21.7), region, regionSize: 256));
        Assert.Equal((-3, 10, 22), SpokenPosition.Local(new Vec3(255997, 256010, 22), region, regionSize: 256)); // over the border
    }

    [Fact]
    public void Without_a_region_global_positions_wrap_by_the_region_size_and_negative_ones_stay()
    {
        Assert.Null(RoomRegion.From(JsonDocument.Parse("""{"metadata":null}""").RootElement));
        Assert.Equal((128, 0, 22), SpokenPosition.Local(new Vec3(256128, 256000, 22), null, regionSize: 256));
        Assert.Equal((128, 256, 22), SpokenPosition.Local(new Vec3(256128, 256256, 22), null, regionSize: 512));
        Assert.Equal((-5, 0, 0), SpokenPosition.Local(new Vec3(-5, 0, 0), null, regionSize: 256));
    }

    [Theory]
    [InlineData(0, "0-end")]
    [InlineData(7, "7-end")]
    [InlineData(33, "3 3-end")]
    [InlineData(100, "1 0 0-end")]
    [InlineData(4096, "4 0 9 6-end")]
    [InlineData(-12, "minus 1 2-end")]
    public void Numbers_are_said_digit_by_digit_and_end_in_a_full_stop(int value, string words)
    {
        Assert.Equal(words, string.Join(' ', SpokenPosition.Words(value)));
        Assert.All(SpokenPosition.Words(value), w => Assert.Contains(w, SpokenPosition.AllWords));
    }
}
