// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using static SpatialAudioServer.Storage.StoreHelpers;

namespace SpatialAudioServer.Storage;

/// <param name="ParticipantName">The participant's (latest) display name from its session, when the event has one.</param>
public sealed record EventRecord(
    long Id, DateTimeOffset At, string Kind, Guid? RoomId, Guid? ParticipantId, string? Detail, string? ParticipantName = null)
{
    /// <summary>
    /// The detail as the admin page shows it: "Simon: server-shutdown"; just "Simon" when the detail is the name itself
    /// (joined) or there is none; the detail alone without a participant.
    /// </summary>
    public string Text => string.IsNullOrEmpty(ParticipantName) ? Detail ?? ""
        : string.IsNullOrEmpty(Detail) || Detail == ParticipantName ? ParticipantName
        : $"{ParticipantName}: {Detail}";
}

public sealed record SessionRecord(
    Guid ParticipantId, Guid RoomId, string? ExternalId, string DisplayName,
    DateTimeOffset JoinedAt, DateTimeOffset? LeftAt, string? LeaveReason);

/// <summary>Participant session history and the event log shown in the admin UI.</summary>
public sealed class ActivityLog(Database database, TimeProvider time)
{
    public void Event(string kind, Guid? roomId = null, Guid? participantId = null, string? detail = null, Guid? connectionId = null)
    {
        using var connection = database.Open();
        using var command = connection.Command(
            "INSERT INTO events (at, kind, room_id, participant_id, detail, connection_id) VALUES ($at, $kind, $room, $pid, $detail, $connection)",
            ("$at", ToDb(time.GetUtcNow())), ("$kind", kind), ("$room", roomId?.ToString()),
            ("$pid", participantId?.ToString()), ("$detail", detail), ("$connection", connectionId?.ToString()));
        command.ExecuteNonQuery();
    }

    /// <summary>The newest events, optionally one room's.</summary>
    public IReadOnlyList<EventRecord> RecentEvents(int limit = 100, Guid? roomId = null) =>
        Events(new EventFilter(Room: roomId), new EventPosition(), limit).Events;

    /// <summary>
    /// One page of the events that match <paramref name="filter"/>. Searching a long log may take seconds:
    /// <paramref name="cancel"/> stops it in the middle.
    /// </summary>
    public EventPage Events(EventFilter filter, EventPosition position, int limit, CancellationToken cancel = default)
    {
        using var connection = database.Open();
        using var interrupt = cancel.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle));
        try
        {
            return Events(connection, filter, position, limit, cancel);
        }
        catch (Microsoft.Data.Sqlite.SqliteException) when (cancel.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancel);
        }
    }

    private static EventPage Events(
        Microsoft.Data.Sqlite.SqliteConnection connection, EventFilter filter, EventPosition position, int limit, CancellationToken cancel)
    {
        connection.CreateFunction("contains_text", (string? text, string part) =>
            text?.Contains(part, StringComparison.OrdinalIgnoreCase) == true, isDeterministic: true);
        using var transaction = connection.BeginTransaction(deferred: true); // the page and the counts from one moment

        var events = Read(position);
        if (position.After is not null && events.Count < limit)
        {
            events = Read(new EventPosition()); // reached the newest: a full page of them
        }
        if (position == new EventPosition() && events.Count < limit)
        {
            return new EventPage(events, 0, events.Count); // that is all of them
        }
        var (newer, total) = Count(events.Count == 0 ? long.MaxValue : events[0].Id);
        return new EventPage(events, newer, total);

        List<EventRecord> Read(EventPosition at)
        {
            cancel.ThrowIfCancellationRequested(); // an interruption between two queries stops neither
            var ascending = at.Oldest || at.After is not null;
            var edge = at.Before is not null ? "e.id < $edge" : at.After is not null ? "e.id > $edge" : null;
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                "SELECT e.id, e.at, e.kind, e.room_id, e.participant_id, e.detail, s.display_name " +
                "FROM events e LEFT JOIN sessions s ON s.participant_id = e.participant_id" + Matching(command, filter, edge) +
                $" ORDER BY e.id {(ascending ? "ASC" : "DESC")} LIMIT $limit";
            command.Parameters.AddWithValue("$limit", limit);
            if ((at.Before ?? at.After) is { } id)
            {
                command.Parameters.AddWithValue("$edge", id);
            }
            using var reader = command.ExecuteReader();
            var page = new List<EventRecord>();
            while (reader.Read())
            {
                page.Add(new EventRecord(
                    reader.GetInt64(0), FromDb(reader.GetString(1)), reader.GetString(2),
                    reader.IsDBNull(3) ? null : Guid.Parse(reader.GetString(3)),
                    reader.IsDBNull(4) ? null : Guid.Parse(reader.GetString(4)),
                    reader.GetNullableString(5), reader.GetNullableString(6)));
            }
            if (ascending)
            {
                page.Reverse();
            }
            return page;
        }

        (int Newer, int Total) Count(long first)
        {
            cancel.ThrowIfCancellationRequested();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT COALESCE(SUM(e.id > $first), 0), COUNT(*) FROM events e" + Matching(command, filter, null);
            command.Parameters.AddWithValue("$first", first);
            using var reader = command.ExecuteReader();
            reader.Read();
            return (reader.GetInt32(0), reader.GetInt32(1));
        }
    }

    /// <summary>
    /// The WHERE for a filter on <c>events e</c> (and one more condition), its values added as parameters. Names are looked
    /// up in the sessions first, not joined to every event, so that a long log stays quick to search. The "+" keeps a wide
    /// range off its index: SQLite would collect and sort every match to find one page, where reading the log in order
    /// stops when the page is full.
    /// </summary>
    private static string Matching(Microsoft.Data.Sqlite.SqliteCommand command, EventFilter filter, string? also)
    {
        var where = new List<string>();
        void Add(string condition, string name, object value)
        {
            where.Add(condition);
            command.Parameters.AddWithValue(name, value);
        }
        if (filter.Room is { } room)
        {
            Add("e.room_id = $room", "$room", room.ToString());
        }
        if (filter.Connection is { } connection)
        {
            Add("e.connection_id = $connection", "$connection", connection.ToString());
        }
        if (filter.From is { } from)
        {
            Add("+e.at >= $from", "$from", ToDb(from));
        }
        if (filter.To is { } to)
        {
            Add("+e.at < $to", "$to", ToDb(to));
        }
        if (filter.Kinds is { Count: > 0 } kinds)
        {
            var any = new List<string>();
            for (var i = 0; i < kinds.Count; i++)
            {
                // A group ("room") is everything from "room." up to "room/" ('/' follows '.').
                any.Add(kinds[i].Contains('.') ? $"e.kind = $kind{i}" : $"(+e.kind >= $kind{i} || '.' AND +e.kind < $kind{i} || '/')");
                command.Parameters.AddWithValue($"$kind{i}", kinds[i]);
            }
            where.Add($"({string.Join(" OR ", any)})");
        }
        if (!string.IsNullOrWhiteSpace(filter.Participant))
        {
            var part = filter.Participant.Trim();
            Add($"e.participant_id IN (SELECT participant_id FROM sessions WHERE {Contains("display_name", "$participant", part)} " +
                $"OR {Contains("participant_id", "$participant", part)})", "$participant", part);
        }
        if (!string.IsNullOrWhiteSpace(filter.Text))
        {
            // In the detail as shown, "{name}: {detail}" (EventRecord.Text): in either half, or across the colon.
            var text = filter.Text.Trim();
            var across = "";
            if (text.IndexOf(':') is var colon and >= 0)
            {
                // Only for participants whose name has what is before the (first) colon.
                across = $" OR (e.participant_id IN (SELECT participant_id FROM sessions WHERE {Contains("display_name", "$name", text)}) AND " +
                    Contains("(SELECT display_name FROM sessions WHERE participant_id = e.participant_id) || ': ' || e.detail", "$text", text) + ")";
                command.Parameters.AddWithValue("$name", text[..colon]);
            }
            Add($"({Contains("e.detail", "$text", text)} OR e.participant_id IN " +
                $"(SELECT participant_id FROM sessions WHERE {Contains("display_name", "$text", text)}){across})", "$text", text);
        }
        if (also is not null)
        {
            where.Add(also);
        }
        return where.Count == 0 ? "" : " WHERE " + string.Join(" AND ", where);
    }

    /// <summary>
    /// SQL for "<paramref name="value"/> contains the text in <paramref name="parameter"/>", ignoring case. SQLite's own
    /// LIKE is several times faster but folds the case of ASCII letters only, and has wildcards; other text uses
    /// contains_text.
    /// </summary>
    private static string Contains(string value, string parameter, string text) =>
        text.All(char.IsAscii) && text.IndexOfAny(['%', '_']) < 0
            ? $"({value}) LIKE '%' || {parameter} || '%'"
            : $"contains_text({value}, {parameter})";

    /// <summary>
    /// Deletes up to <paramref name="limit"/> events from before a time; returns how many. A room's creation stays as long
    /// as the room or any later event of it: the log takes the names of rooms from there (<see cref="FilterChoices"/>).
    /// </summary>
    public int DeleteEvents(DateTimeOffset before, int limit)
    {
        using var connection = database.Open();
        using var command = connection.Command(
            "DELETE FROM events WHERE id IN (SELECT e.id FROM events e WHERE e.at < $before AND NOT (e.kind = 'room.created' AND " +
            "(EXISTS (SELECT 1 FROM rooms r WHERE r.id = e.room_id) OR EXISTS (SELECT 1 FROM events l WHERE l.room_id = e.room_id AND l.at >= $before))) " +
            "ORDER BY e.at LIMIT $limit)",
            ("$before", ToDb(before)), ("$limit", limit));
        return command.ExecuteNonQuery();
    }

    /// <summary>The event types and rooms there are events of, by name.</summary>
    public EventFilterChoices FilterChoices()
    {
        using var connection = database.Open();
        var kinds = new List<string>();
        using (var command = connection.Command("SELECT DISTINCT kind FROM events ORDER BY kind"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                kinds.Add(reader.GetString(0));
            }
        }
        var rooms = new List<EventRoom>();
        using (var command = connection.Command(
            "SELECT e.room_id, COALESCE(r.name, e.detail, ''), r.id IS NULL FROM events e LEFT JOIN rooms r ON r.id = e.room_id " +
            "WHERE e.kind = 'room.created' AND e.room_id IS NOT NULL"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                rooms.Add(new EventRoom(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetBoolean(2)));
            }
        }
        return new EventFilterChoices(kinds, [.. rooms.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>The participant chose its own name: the history shows that rather than the placeholder.</summary>
    public void SessionRenamed(Guid participantId, string displayName)
    {
        using var connection = database.Open();
        using var command = connection.Command(
            "UPDATE sessions SET display_name = $name WHERE participant_id = $pid AND left_at IS NULL",
            ("$pid", participantId.ToString()), ("$name", displayName));
        command.ExecuteNonQuery();
    }

    /// <summary>The participant's client is a web browser.</summary>
    public void SessionInBrowser(Guid participantId)
    {
        using var connection = database.Open();
        using var command = connection.Command("UPDATE sessions SET browser = 1 WHERE participant_id = $pid", ("$pid", participantId.ToString()));
        command.ExecuteNonQuery();
    }

    /// <summary>How many times someone joined with a web browser since a time.</summary>
    public int BrowserJoins(DateTimeOffset since)
    {
        using var connection = database.Open();
        using var command = connection.Command("SELECT COUNT(*) FROM sessions WHERE browser = 1 AND joined_at >= $since", ("$since", ToDb(since)));
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public void SessionStarted(Guid participantId, Guid roomId, string? externalId, string displayName, DateTimeOffset joinedAt)
    {
        using var connection = database.Open();
        using var command = connection.Command(
            "INSERT INTO sessions (participant_id, room_id, external_id, display_name, joined_at) " +
            "VALUES ($pid, $room, $external, $name, $joined)",
            ("$pid", participantId.ToString()), ("$room", roomId.ToString()), ("$external", externalId),
            ("$name", displayName), ("$joined", ToDb(joinedAt)));
        command.ExecuteNonQuery();
    }

    public void SessionEnded(Guid participantId, string reason)
    {
        using var connection = database.Open();
        using var command = connection.Command(
            "UPDATE sessions SET left_at = $now, leave_reason = $reason WHERE participant_id = $pid AND left_at IS NULL",
            ("$now", ToDb(time.GetUtcNow())), ("$reason", reason), ("$pid", participantId.ToString()));
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Closes sessions left open by a previous run that did not stop properly, as of when it was last known to be running
    /// (the load it recorded), not now: the server may have been down for days. Returns how many.
    /// </summary>
    public int CloseOpenSessions(string reason)
    {
        using var connection = database.Open();
        using var command = connection.Command(
            "UPDATE sessions SET left_at = MAX(joined_at, $last), leave_reason = $reason WHERE left_at IS NULL",
            ("$last", ToDb(LastRunning(connection))), ("$reason", reason));
        return command.ExecuteNonQuery();
    }

    private DateTimeOffset LastRunning(Microsoft.Data.Sqlite.SqliteConnection connection)
    {
        var now = time.GetUtcNow();
        using var command = connection.Command("SELECT MAX(at + step) FROM load_history WHERE step = (SELECT MIN(step) FROM load_history)");
        return command.ExecuteScalar() is long seconds && DateTimeOffset.FromUnixTimeSeconds(seconds) is var last && last < now ? last : now;
    }

    public IReadOnlyList<SessionRecord> Sessions(Guid roomId) => Sessions("room_id = $room ORDER BY joined_at", ("$room", roomId.ToString()));

    /// <summary>Those in the room at any time between two, the first to join first.</summary>
    public IReadOnlyList<SessionRecord> SessionsBetween(Guid roomId, DateTimeOffset from, DateTimeOffset to, int limit) => Sessions(
        "room_id = $room AND joined_at <= $to AND (left_at IS NULL OR left_at >= $from) ORDER BY joined_at LIMIT $limit",
        ("$room", roomId.ToString()), ("$from", ToDb(from)), ("$to", ToDb(to)), ("$limit", limit));

    /// <summary>When someone was last in the room before a period, and when someone next came after it.</summary>
    public (DateTimeOffset? Earlier, DateTimeOffset? Later) SessionsAround(Guid roomId, DateTimeOffset from, DateTimeOffset to)
    {
        using var connection = database.Open();
        using var command = connection.Command(
            "SELECT MAX(left_at) FILTER (WHERE left_at < $from), MIN(joined_at) FILTER (WHERE joined_at > $to) FROM sessions WHERE room_id = $room",
            ("$room", roomId.ToString()), ("$from", ToDb(from)), ("$to", ToDb(to)));
        using var reader = command.ExecuteReader();
        reader.Read();
        return (FromDbNullable(reader, 0), FromDbNullable(reader, 1));
    }

    private List<SessionRecord> Sessions(string where, params (string, object?)[] values)
    {
        using var connection = database.Open();
        using var command = connection.Command(
            $"SELECT participant_id, room_id, external_id, display_name, joined_at, left_at, leave_reason FROM sessions WHERE {where}", values);
        using var reader = command.ExecuteReader();
        var sessions = new List<SessionRecord>();
        while (reader.Read())
        {
            sessions.Add(new SessionRecord(
                Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetNullableString(2),
                reader.GetString(3), FromDb(reader.GetString(4)), FromDbNullable(reader, 5), reader.GetNullableString(6)));
        }
        return sessions;
    }
}
