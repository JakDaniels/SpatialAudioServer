// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using Microsoft.Data.Sqlite;
using SpatialAudioServer.Rooms;
using static SpatialAudioServer.Storage.StoreHelpers;

namespace SpatialAudioServer.Storage;

/// <summary>Where someone was at a time (Unix milliseconds), in room coordinates.</summary>
public readonly record struct PathPoint(long At, Vec3 Position);

/// <summary>
/// The recorded movements of people in spatial rooms, in a database file of their own beside the main one: so that one
/// stays small and quick to back up, and this one can be deleted (with the server stopped) without losing anything else.
/// Who a path belongs to is in the main database (the session).
/// </summary>
/// <remarks>
/// A row holds up to a minute or two of one person's points: the first one's time and place, then 8 bytes for each point:
/// tenths of a second and decimetres east, north and up from the first (unsigned and signed 16-bit, little-endian).
/// </remarks>
public sealed class PathStore
{
    private const int SchemaVersion = 1, PointSize = 8;

    /// <summary>A row of more than about 1,000 bytes would take a page of its own.</summary>
    private const int MaxRowPoints = 110;

    private const string Schema = """
        CREATE TABLE rooms (id INTEGER PRIMARY KEY, room_id TEXT NOT NULL UNIQUE);
        CREATE TABLE paths (
            room        INTEGER NOT NULL, -- rooms.id
            participant BLOB NOT NULL,
            from_at     INTEGER NOT NULL, -- Unix milliseconds
            to_at       INTEGER NOT NULL,
            x REAL NOT NULL, y REAL NOT NULL, z REAL NOT NULL,
            points      BLOB NOT NULL,
            PRIMARY KEY (room, participant, from_at)
        ) WITHOUT ROWID;
        CREATE INDEX ix_paths_to ON paths(to_at);
        PRAGMA user_version = 1;
        """;

    private readonly string _connectionString;
    private readonly Lock _createLock = new();
    private bool _created;

    public PathStore(Database database)
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(database.Path)!,
            System.IO.Path.GetFileNameWithoutExtension(database.Path) + "-paths.db");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
    }

    public string Path { get; }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            lock (_createLock)
            {
                if (!_created)
                {
                    Create(connection);
                    _created = true;
                }
            }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private void Create(SqliteConnection connection)
    {
        Run(connection, null, "PRAGMA journal_mode=WAL;");
        using var command = connection.Command("PRAGMA user_version;");
        var version = Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        if (version > SchemaVersion)
        {
            throw new InvalidOperationException($"{Path} was written by a newer version of SpatialAudioServer.");
        }
        if (version == 0)
        {
            using var transaction = connection.BeginTransaction();
            Run(connection, transaction, Schema);
            transaction.Commit();
        }
    }

    private static int Run(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string, object?)[] values)
    {
        using var command = connection.Command(sql, values);
        command.Transaction = transaction;
        return command.ExecuteNonQuery();
    }

    /// <summary>Adds points, oldest first for each person, in one transaction.</summary>
    public void Add(IReadOnlyList<(Guid RoomId, Guid ParticipantId, IReadOnlyList<PathPoint> Points)> paths)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        foreach (var (roomId, participantId, points) in paths)
        {
            Run(connection, transaction, "INSERT INTO rooms (room_id) VALUES ($room) ON CONFLICT DO NOTHING", ("$room", roomId.ToString()));
            for (var start = 0; start < points.Count;)
            {
                var first = points[start];
                var (bytes, count) = Encode(points, start);
                Run(connection, transaction,
                    "INSERT OR REPLACE INTO paths (room, participant, from_at, to_at, x, y, z, points) " +
                    "VALUES ((SELECT id FROM rooms WHERE room_id = $room), $pid, $from, $to, $x, $y, $z, $points)",
                    ("$room", roomId.ToString()), ("$pid", participantId.ToByteArray()), ("$from", first.At), ("$to", points[start + count - 1].At),
                    ("$x", first.Position.X), ("$y", first.Position.Y), ("$z", first.Position.Z), ("$points", bytes));
                start += count;
            }
        }
        transaction.Commit();
    }

    /// <summary>As many points as fit a row: those near enough to the first in time and place.</summary>
    private static (byte[] Bytes, int Count) Encode(IReadOnlyList<PathPoint> points, int start)
    {
        var first = points[start];
        var bytes = new byte[Math.Min(points.Count - start, MaxRowPoints) * PointSize];
        var count = 0;
        for (; start + count < points.Count && count < MaxRowPoints; count++)
        {
            var point = points[start + count];
            var after = (point.At - first.At) / 100;
            double dx = Math.Round((point.Position.X - first.Position.X) * 10), dy = Math.Round((point.Position.Y - first.Position.Y) * 10),
                dz = Math.Round((point.Position.Z - first.Position.Z) * 10);
            if (after is < 0 or > ushort.MaxValue || Math.Max(Math.Abs(dx), Math.Max(Math.Abs(dy), Math.Abs(dz))) > short.MaxValue)
            {
                break; // never the first point: it is at 0, 0, 0, 0
            }
            var at = bytes.AsSpan(count * PointSize);
            BinaryPrimitives.WriteUInt16LittleEndian(at, (ushort)after);
            BinaryPrimitives.WriteInt16LittleEndian(at[2..], (short)dx);
            BinaryPrimitives.WriteInt16LittleEndian(at[4..], (short)dy);
            BinaryPrimitives.WriteInt16LittleEndian(at[6..], (short)dz);
        }
        return (bytes[..(count * PointSize)], count);
    }

    /// <summary>One person's points between two times (both included), after the last one before them, if any: where they already were.</summary>
    public IReadOnlyList<PathPoint> Read(Guid roomId, Guid participantId, long from, long to)
    {
        using var connection = Open();
        using var command = connection.Command(
            """
            WITH r(id) AS (SELECT id FROM rooms WHERE room_id = $room)
            SELECT from_at, x, y, z, points FROM paths WHERE room = (SELECT id FROM r) AND participant = $pid AND from_at <= $to
                AND from_at >= COALESCE((SELECT MAX(from_at) FROM paths WHERE room = (SELECT id FROM r) AND participant = $pid AND from_at <= $from), $from)
            ORDER BY from_at
            """,
            ("$room", roomId.ToString()), ("$pid", participantId.ToByteArray()), ("$from", from), ("$to", to));
        using var reader = command.ExecuteReader();
        var points = new List<PathPoint>();
        PathPoint? before = null;
        while (reader.Read())
        {
            var start = reader.GetInt64(0);
            double x = reader.GetDouble(1), y = reader.GetDouble(2), z = reader.GetDouble(3);
            var bytes = reader.GetFieldValue<byte[]>(4).AsSpan();
            for (; bytes.Length >= PointSize; bytes = bytes[PointSize..])
            {
                var point = new PathPoint(start + (BinaryPrimitives.ReadUInt16LittleEndian(bytes) * 100L), new Vec3(
                    x + (BinaryPrimitives.ReadInt16LittleEndian(bytes[2..]) / 10.0),
                    y + (BinaryPrimitives.ReadInt16LittleEndian(bytes[4..]) / 10.0),
                    z + (BinaryPrimitives.ReadInt16LittleEndian(bytes[6..]) / 10.0)));
                if (point.At < from)
                {
                    before = point;
                }
                else if (point.At <= to)
                {
                    points.Add(point);
                }
            }
        }
        if (before is { } b)
        {
            points.Insert(0, b);
        }
        return points;
    }

    /// <summary>The rooms that have paths.</summary>
    public IReadOnlyList<Guid> Rooms()
    {
        using var connection = Open();
        using var command = connection.Command("SELECT room_id FROM rooms");
        using var reader = command.ExecuteReader();
        var rooms = new List<Guid>();
        while (reader.Read())
        {
            rooms.Add(Guid.Parse(reader.GetString(0)));
        }
        return rooms;
    }

    /// <summary>Bytes in use. The file does not shrink when paths are deleted: their space is used again.</summary>
    public long Size()
    {
        using var connection = Open();
        using var command = connection.Command(
            "SELECT (page_count - freelist_count) * page_size FROM pragma_page_count(), pragma_freelist_count(), pragma_page_size()");
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Deletes the oldest rows that ended before a time, at most <paramref name="limit"/>; returns how many.</summary>
    public int DeleteOldest(long before, int limit)
    {
        using var connection = Open();
        return Run(connection, null,
            "DELETE FROM paths WHERE (room, participant, from_at) IN " +
            "(SELECT room, participant, from_at FROM paths WHERE to_at < $before ORDER BY to_at LIMIT $limit)",
            ("$before", before), ("$limit", limit));
    }

    /// <summary>Deletes a room's paths, at most <paramref name="limit"/> rows, then the room; returns how many rows.</summary>
    public int DeleteRoom(Guid roomId, int limit)
    {
        using var connection = Open();
        var deleted = Run(connection, null,
            "DELETE FROM paths WHERE (room, participant, from_at) IN " +
            "(SELECT room, participant, from_at FROM paths WHERE room = (SELECT id FROM rooms WHERE room_id = $room) LIMIT $limit)",
            ("$room", roomId.ToString()), ("$limit", limit));
        return deleted > 0 ? deleted : Run(connection, null, "DELETE FROM rooms WHERE room_id = $room", ("$room", roomId.ToString()));
    }
}
