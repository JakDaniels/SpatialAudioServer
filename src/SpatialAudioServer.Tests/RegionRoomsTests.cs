// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using SpatialAudioServer.LoadTest;
using SpatialAudioServer.Rooms;

namespace SpatialAudioServer.Tests;

/// <summary>Room-mode bots in an OpenSim region's room go to the room of the parcel they stand in, as viewers do.</summary>
public sealed class RegionRoomsTests
{
    /// <summary>A 64 × 64 grid of 4 m cells (a 256 m region) with the cells for which <paramref name="set"/> is true.</summary>
    private static CellMap Map(Func<int, int, bool> set)
    {
        var bits = new byte[64 * 64 / 8];
        for (var y = 0; y < 64; y++)
        {
            for (var x = 0; x < 64; x++)
            {
                if (set(x, y))
                {
                    var k = y * 64 + x;
                    bits[k / 8] |= (byte)(1 << (k % 8));
                }
            }
        }
        return new CellMap(bits, 64, 64, 4);
    }

    [Fact]
    public void A_cell_map_reads_opensim_s_bit_order()
    {
        var map = Map((x, y) => x == 3 && y == 1);

        Assert.True(map.Contains(12.5, 4.1)); // cell (3, 1)
        Assert.False(map.Contains(8, 4)); // cell (2, 1)
        Assert.False(map.Contains(12, 8)); // cell (3, 2)
        Assert.False(map.Contains(-1, 4));
        Assert.False(map.Contains(300, 4));
    }

    [Fact]
    public void A_bot_goes_to_its_parcel_s_room_the_region_s_elsewhere_and_none_where_voice_is_off()
    {
        var region = new BotRoom(Guid.NewGuid(), "SAS Test");
        var hall = new BotRoom(Guid.NewGuid(), "SAS Test: Hall");
        var rooms = new RegionRooms(region, new RoomRegion(256000, 256000, 256, 256),
            voiceOff: Map((x, _) => x >= 60), // the east strip: no voice
            [(hall, Map((x, y) => x < 16 && y < 16))]); // the south-west 64 m: its own voice room

        Assert.Equal(hall, rooms.RoomAt(new Vec3(256010, 256020, 22)));
        Assert.Equal(region, rooms.RoomAt(new Vec3(256128, 256128, 22)));
        Assert.Null(rooms.RoomAt(new Vec3(256250, 256128, 22)));
        Assert.Equal([region, hall], rooms.All);
    }
}
