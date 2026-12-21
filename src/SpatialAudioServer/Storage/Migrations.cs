// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Data.Sqlite;

namespace SpatialAudioServer.Storage;

/// <summary>
/// Numbered schema migrations, tracked in <c>PRAGMA user_version</c>. Append new steps; never edit applied ones.
/// </summary>
internal static class Migrations
{
    private static readonly string[] Steps =
    [
        // 1: initial schema.
        """
        CREATE TABLE rooms (
            id               TEXT PRIMARY KEY,
            name             TEXT NOT NULL,
            external_id      TEXT,
            max_participants INTEGER NOT NULL,
            metadata         TEXT,
            created_at       TEXT NOT NULL
        );
        CREATE INDEX ix_rooms_external_id ON rooms(external_id);

        CREATE TABLE api_keys (
            id           TEXT PRIMARY KEY,
            label        TEXT NOT NULL,
            key_hash     TEXT NOT NULL UNIQUE,
            prefix       TEXT NOT NULL,
            created_at   TEXT NOT NULL,
            last_used_at TEXT,
            revoked_at   TEXT
        );

        CREATE TABLE join_tokens (
            token_hash     TEXT PRIMARY KEY,
            participant_id TEXT NOT NULL,
            room_id        TEXT NOT NULL,
            expires_at     TEXT NOT NULL,
            used_at        TEXT
        );
        CREATE INDEX ix_join_tokens_participant ON join_tokens(participant_id);

        CREATE TABLE sessions (
            participant_id TEXT PRIMARY KEY,
            room_id        TEXT NOT NULL,
            external_id    TEXT,
            display_name   TEXT NOT NULL,
            joined_at      TEXT NOT NULL,
            left_at        TEXT,
            leave_reason   TEXT
        );
        CREATE INDEX ix_sessions_room ON sessions(room_id);

        CREATE TABLE events (
            id             INTEGER PRIMARY KEY AUTOINCREMENT,
            at             TEXT NOT NULL,
            kind           TEXT NOT NULL,
            room_id        TEXT,
            participant_id TEXT,
            detail         TEXT
        );
        CREATE INDEX ix_events_at ON events(at);
        """,

        // 2: a room's externalId (e.g. OpenSim region/parcel UUID) is unique. NULLs stay allowed and distinct.
        // Fails if a database already holds duplicates; delete one of the rooms first.
        """
        DROP INDEX ix_rooms_external_id;
        CREATE UNIQUE INDEX ux_rooms_external_id ON rooms(external_id);
        """,

        // 3: each room's mix engine. NULL (rooms created before engines existed) means the server default.
        """
        ALTER TABLE rooms ADD COLUMN engine TEXT;
        """,

        // 4: spatial rooms mix by participant position (off for rooms created before).
        """
        ALTER TABLE rooms ADD COLUMN spatial INTEGER NOT NULL DEFAULT 0;
        """,

        // 5: server settings (key/value), e.g. the admin UI password hash.
        """
        CREATE TABLE settings (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        """,

        // 6: what participants may change about their own pose (ClientPose name); NULL = the default for the room kind.
        """
        ALTER TABLE rooms ADD COLUMN client_pose TEXT;
        """,

        // 7: whether the integration shows web and bot participants in-world (InWorldAvatars name); NULL = Off.
        """
        ALTER TABLE rooms ADD COLUMN in_world_avatars TEXT;
        """,

        // 8: the room's named distance curve (Media:Spatial:Profiles); NULL = the server's default curve.
        """
        ALTER TABLE rooms ADD COLUMN spatial_profile TEXT;
        """,

        // 9: optional expiry of control-API keys; NULL = never.
        """
        ALTER TABLE api_keys ADD COLUMN expires_at TEXT;
        """,

        // 10: the room's acoustic preset (RoomAcoustics name); NULL = outdoor.
        """
        ALTER TABLE rooms ADD COLUMN acoustics TEXT;
        """,

        // 11: the room's acoustic parameters (AcousticParameters, JSON by key), overriding its preset; NULL = none.
        """
        ALTER TABLE rooms ADD COLUMN acoustic_parameters TEXT;
        """,

        // 12: the admin page filters the event log by type, room and participant.
        """
        CREATE INDEX ix_events_kind ON events(kind);
        CREATE INDEX ix_events_room ON events(room_id);
        CREATE INDEX ix_events_participant ON events(participant_id);
        """,

        // 13: the load over time (Monitoring/LoadHistory): an average and a highest value per metric and step of time.
        """
        CREATE TABLE load_history (
            step        INTEGER NOT NULL, -- seconds the row covers
            at          INTEGER NOT NULL, -- its start, Unix seconds
            samples     INTEGER NOT NULL, -- 10-second readings it was made from
            cpu         REAL, cpu_max REAL,
            machine_cpu REAL, machine_cpu_max REAL,
            memory      REAL, memory_max REAL,
            people      REAL, people_max REAL,
            talking     REAL, talking_max REAL,
            rooms       REAL, rooms_max REAL,
            net_in      REAL, net_in_max REAL,
            net_out     REAL, net_out_max REAL,
            poor        REAL, poor_max REAL,
            PRIMARY KEY (step, at)
        ) WITHOUT ROWID;
        """,

        // 14: the programs that use the control API (Monitoring/Connections), the keys refused, the events of a program,
        // and which sessions were web browsers.
        """
        CREATE TABLE connections (
            id         TEXT PRIMARY KEY,
            last_seen  TEXT NOT NULL,
            data       TEXT NOT NULL -- ConnectionRecord, JSON
        );
        CREATE TABLE refused_keys (
            address    TEXT NOT NULL,
            reason     TEXT NOT NULL, -- KeyRefusal
            label      TEXT NOT NULL, -- of a revoked or expired key; '' for an unknown one
            first_at   TEXT NOT NULL,
            last_at    TEXT NOT NULL,
            requests   INTEGER NOT NULL,
            PRIMARY KEY (address, reason, label)
        ) WITHOUT ROWID;
        ALTER TABLE events ADD COLUMN connection_id TEXT;
        CREATE INDEX ix_events_connection ON events(connection_id) WHERE connection_id IS NOT NULL;
        ALTER TABLE sessions ADD COLUMN browser INTEGER NOT NULL DEFAULT 0;
        CREATE INDEX ix_sessions_browser ON sessions(joined_at) WHERE browser = 1;
        """,
        // 15: audio sources played into rooms (#58). played_ms into the file at played_at; plays on since unless paused.
        """
        CREATE TABLE room_sources (
            id         TEXT PRIMARY KEY,
            room_id    TEXT NOT NULL REFERENCES rooms(id) ON DELETE CASCADE,
            name       TEXT NOT NULL,
            url        TEXT NOT NULL,
            x          REAL NOT NULL,
            y          REAL NOT NULL,
            z          REAL NOT NULL,
            volume     REAL NOT NULL,
            loop       INTEGER NOT NULL,
            playing    INTEGER NOT NULL,
            owner      TEXT,
            created_at TEXT NOT NULL,
            played_ms  INTEGER NOT NULL,
            played_at  TEXT NOT NULL
        );
        CREATE INDEX ix_room_sources_room ON room_sources(room_id);
        """,
        // 16: stereo audio sources: where the right channel is (null: mono).
        """
        ALTER TABLE room_sources ADD COLUMN right_x REAL;
        ALTER TABLE room_sources ADD COLUMN right_y REAL;
        ALTER TABLE room_sources ADD COLUMN right_z REAL;
        """,
        // 17: audio sources' direction, shape (its cone for custom) and range (null: east, everywhere, the room's).
        """
        ALTER TABLE room_sources ADD COLUMN dir_x REAL;
        ALTER TABLE room_sources ADD COLUMN dir_y REAL;
        ALTER TABLE room_sources ADD COLUMN dir_z REAL;
        ALTER TABLE room_sources ADD COLUMN shape TEXT;
        ALTER TABLE room_sources ADD COLUMN cone_inner REAL;
        ALTER TABLE room_sources ADD COLUMN cone_outer REAL;
        ALTER TABLE room_sources ADD COLUMN cone_outer_gain REAL;
        ALTER TABLE room_sources ADD COLUMN cone_outer_cutoff REAL;
        ALTER TABLE room_sources ADD COLUMN range_m REAL;
        """,
        // 18: a stereo source's sides turned towards the middle (degrees).
        """
        ALTER TABLE room_sources ADD COLUMN toe_in REAL NOT NULL DEFAULT 0;
        """,
    ];

    public static int LatestVersion => Steps.Length;

    public static int CurrentVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public static void Apply(SqliteConnection connection)
    {
        var version = CurrentVersion(connection);
        if (version > Steps.Length)
        {
            throw new InvalidOperationException(
                $"Database schema version {version} is newer than this server ({Steps.Length}).");
        }

        for (var i = version; i < Steps.Length; i++)
        {
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = Steps[i] + $"\nPRAGMA user_version = {i + 1};";
            command.ExecuteNonQuery();
            transaction.Commit();
        }
    }
}
