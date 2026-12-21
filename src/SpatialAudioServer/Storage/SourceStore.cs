// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using SpatialAudioServer.Rooms;
using static SpatialAudioServer.Storage.StoreHelpers;

namespace SpatialAudioServer.Storage;

/// <summary>The rooms' audio sources; they go with their room (foreign key).</summary>
public sealed class SourceStore(Database database)
{
    /// <summary>Adds the source, or stores what changed about it.</summary>
    public void Save(AudioSourceSnapshot s)
    {
        using var connection = database.Open();
        using var command = connection.Command(
            "INSERT INTO room_sources (id, room_id, name, url, x, y, z, volume, loop, playing, owner, created_at, played_ms, played_at, " +
            "right_x, right_y, right_z, dir_x, dir_y, dir_z, shape, cone_inner, cone_outer, cone_outer_gain, cone_outer_cutoff, range_m, toe_in) " +
            "VALUES ($id, $room, $name, $url, $x, $y, $z, $volume, $loop, $playing, $owner, $created, $playedMs, $playedAt, $rx, $ry, $rz, " +
            "$dx, $dy, $dz, $shape, $ci, $co, $cg, $cc, $range, $toe) " +
            "ON CONFLICT (id) DO UPDATE SET name = $name, url = $url, x = $x, y = $y, z = $z, volume = $volume, loop = $loop, " +
            "playing = $playing, owner = $owner, played_ms = $playedMs, played_at = $playedAt, " +
            "right_x = $rx, right_y = $ry, right_z = $rz, dir_x = $dx, dir_y = $dy, dir_z = $dz, shape = $shape, " +
            "cone_inner = $ci, cone_outer = $co, cone_outer_gain = $cg, cone_outer_cutoff = $cc, range_m = $range, toe_in = $toe",
            ("$id", s.Id.ToString()), ("$room", s.RoomId.ToString()), ("$name", s.Name), ("$url", s.Url),
            ("$x", s.Position.X), ("$y", s.Position.Y), ("$z", s.Position.Z), ("$volume", s.Volume),
            ("$loop", s.Loop ? 1 : 0), ("$playing", s.Playing ? 1 : 0), ("$owner", s.Owner), ("$created", ToDb(s.CreatedAt)),
            ("$playedMs", (long)s.Clock.Position.TotalMilliseconds), ("$playedAt", ToDb(s.Clock.At)),
            ("$rx", s.RightPosition?.X), ("$ry", s.RightPosition?.Y), ("$rz", s.RightPosition?.Z),
            ("$dx", s.Direction?.X), ("$dy", s.Direction?.Y), ("$dz", s.Direction?.Z),
            ("$shape", s.Shape == SourceShapes.Everywhere ? null : s.Shape),
            ("$ci", s.Cone?.Inner), ("$co", s.Cone?.Outer), ("$cg", s.Cone?.OuterGain), ("$cc", s.Cone?.OuterCutoff), ("$range", s.Range),
            ("$toe", s.ToeIn));
        command.ExecuteNonQuery();
    }

    public void Delete(Guid id)
    {
        using var connection = database.Open();
        using var command = connection.Command("DELETE FROM room_sources WHERE id = $id", ("$id", id.ToString()));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<AudioSourceSnapshot> All()
    {
        using var connection = database.Open();
        using var command = connection.Command(
            "SELECT id, room_id, name, url, x, y, z, volume, loop, playing, owner, created_at, played_ms, played_at, " +
            "right_x, right_y, right_z, dir_x, dir_y, dir_z, shape, cone_inner, cone_outer, cone_outer_gain, cone_outer_cutoff, range_m, toe_in " +
            "FROM room_sources");
        using var reader = command.ExecuteReader();
        var sources = new List<AudioSourceSnapshot>();
        while (reader.Read())
        {
            sources.Add(new AudioSourceSnapshot(
                Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3),
                new Vec3(reader.GetDouble(4), reader.GetDouble(5), reader.GetDouble(6)), reader.GetDouble(7),
                reader.GetInt32(8) != 0, reader.GetInt32(9) != 0, reader.GetNullableString(10), FromDb(reader.GetString(11)))
            {
                RightPosition = reader.IsDBNull(14) ? null : new Vec3(reader.GetDouble(14), reader.GetDouble(15), reader.GetDouble(16)),
                Direction = reader.IsDBNull(17) ? null : new Vec3(reader.GetDouble(17), reader.GetDouble(18), reader.GetDouble(19)),
                Shape = reader.GetNullableString(20) ?? SourceShapes.Everywhere,
                Cone = reader.IsDBNull(21) ? null
                    : new SourceCone(reader.GetDouble(21), reader.GetDouble(22), reader.GetDouble(23), reader.GetDouble(24)),
                Range = reader.IsDBNull(25) ? null : reader.GetDouble(25),
                ToeIn = reader.GetDouble(26),
                Clock = new PlayClock(TimeSpan.FromMilliseconds(reader.GetInt64(12)), FromDb(reader.GetString(13)), 0),
            });
        }
        return sources;
    }
}
