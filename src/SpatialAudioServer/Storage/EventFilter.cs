// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

namespace SpatialAudioServer.Storage;

/// <summary>Which events to list; everything set must match, and nothing set is every event.</summary>
/// <param name="From">At this time or later.</param>
/// <param name="To">Before this time.</param>
/// <param name="Kinds">Any of these types ("room.created") or whole groups ("room").</param>
/// <param name="Participant">Part of the participant's name, or of its id; case is ignored.</param>
/// <param name="Text">Anywhere in the detail as the admin page shows it (<see cref="EventRecord.Text"/>); case is ignored.</param>
/// <param name="Connection">A program that uses the control API (Monitoring/Connections).</param>
public sealed record EventFilter(
    Guid? Room = null, DateTimeOffset? From = null, DateTimeOffset? To = null, IReadOnlyList<string>? Kinds = null,
    string? Participant = null, string? Text = null, Guid? Connection = null)
{
    /// <summary>Lets every event through.</summary>
    public bool IsEmpty => Room is null && From is null && To is null && Kinds is not { Count: > 0 }
        && Connection is null && string.IsNullOrWhiteSpace(Participant) && string.IsNullOrWhiteSpace(Text);
}

/// <summary>
/// Which page of the matching events: the newest, unless one of these is set. Pages are found by event id, not by
/// counting from the newest, so events arriving meanwhile do not shift the rows of an older page.
/// </summary>
/// <param name="Before">The events just older than this one.</param>
/// <param name="After">The events just newer than this one (the newest page, when fewer than a page are left).</param>
/// <param name="Oldest">The oldest page.</param>
public sealed record EventPosition(long? Before = null, long? After = null, bool Oldest = false);

/// <param name="Events">Newest first.</param>
/// <param name="Newer">How many matching events are newer than the first one here.</param>
/// <param name="Total">How many events match.</param>
public sealed record EventPage(IReadOnlyList<EventRecord> Events, int Newer, int Total);

/// <summary>What the log can be filtered by.</summary>
/// <param name="Kinds">Every event type in the log.</param>
/// <param name="Rooms">Every room in the log, deleted ones included.</param>
public sealed record EventFilterChoices(IReadOnlyList<string> Kinds, IReadOnlyList<EventRoom> Rooms);

/// <param name="Deleted">The room no longer exists.</param>
public sealed record EventRoom(Guid Id, string Name, bool Deleted);
