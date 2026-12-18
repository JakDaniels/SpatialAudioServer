// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using SpatialAudioServer.Api;
using SpatialAudioServer.Storage;

namespace SpatialAudioServer.Tests;

/// <summary>Filtering and paging the event log (the admin page's Events list).</summary>
public sealed class EventLogTests : IDisposable
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDir _dir = new();
    private readonly ManualTime _clock = new(Noon);
    private readonly Guid _hall = Guid.NewGuid(), _cave = Guid.NewGuid(), _simon = Guid.NewGuid(), _oystein = Guid.NewGuid();

    public void Dispose() => _dir.Dispose();

    /// <summary>One event a minute from noon: 0 login, 1–2 rooms made, 3–4 joins, 5 left (100% loss), 6 hall updated, 7 cave deleted.</summary>
    private ActivityLog Log()
    {
        var log = new ActivityLog(new Database(_dir.File("events.db")), _clock);
        void Next(string kind, Guid? room = null, Guid? participant = null, string? detail = null)
        {
            log.Event(kind, room, participant, detail);
            _clock.Now += TimeSpan.FromMinutes(1);
        }
        Next("admin.login", detail: "10.0.0.1");
        Next("room.created", _hall, detail: "Hall");
        Next("room.created", _cave, detail: "Cave");
        log.SessionStarted(_simon, _hall, null, "Simon", _clock.Now);
        Next("participant.joined", _hall, _simon, "Simon");
        log.SessionStarted(_oystein, _cave, null, "Øystein", _clock.Now);
        Next("participant.joined", _cave, _oystein, "Øystein");
        Next("participant.left", _hall, _simon, "loss 100%");
        Next("room.updated", _hall, detail: "acoustics cave_1");
        Next("room.deleted", _cave, detail: "Cave");
        return log;
    }

    /// <summary>The matching events, oldest first, by the minute they happened.</summary>
    private static int[] Minutes(ActivityLog log, EventFilter filter)
    {
        var page = log.Events(filter, new EventPosition(), 100);
        Assert.Equal(page.Events.Count, page.Total);
        return [.. page.Events.Select(e => (int)(e.At - Noon).TotalMinutes).Reverse()];
    }

    [Fact]
    public void Each_filter_narrows_the_list()
    {
        var log = Log();
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], Minutes(log, new EventFilter()));
        Assert.Equal([1, 3, 5, 6], Minutes(log, new EventFilter(Room: _hall)));
        // From that time, up to but not including the end.
        Assert.Equal([2, 3], Minutes(log, new EventFilter(From: Noon.AddMinutes(2), To: Noon.AddMinutes(4))));
        // The same moments written in another time zone.
        Assert.Equal([2, 3], Minutes(log, new EventFilter(
            From: Noon.AddMinutes(2).ToOffset(TimeSpan.FromHours(2)), To: Noon.AddMinutes(4).ToOffset(TimeSpan.FromHours(-5)))));
        Assert.Equal([3, 4], Minutes(log, new EventFilter(Kinds: ["participant.joined"])));
        Assert.Equal([1, 2, 6, 7], Minutes(log, new EventFilter(Kinds: ["room"])));
        Assert.Equal([0, 3, 4, 7], Minutes(log, new EventFilter(Kinds: ["admin", "participant.joined", "room.deleted"])));
        Assert.Empty(Minutes(log, new EventFilter(Kinds: ["part"]))); // a group is a whole word
        Assert.Equal([3, 5], Minutes(log, new EventFilter(Participant: "sIM")));
        Assert.Equal([4], Minutes(log, new EventFilter(Participant: "øy")));
        Assert.Equal([3, 5], Minutes(log, new EventFilter(Participant: _simon.ToString()[..8].ToUpperInvariant())));
    }

    [Fact]
    public void Text_is_looked_for_in_the_detail_as_shown_and_taken_literally()
    {
        var log = Log();
        Assert.Equal([2, 6, 7], Minutes(log, new EventFilter(Text: "cave")));
        Assert.Equal([5], Minutes(log, new EventFilter(Text: "simon: loss"))); // the name is part of what is shown
        Assert.Equal([5], Minutes(log, new EventFilter(Text: "%")));
        Assert.Equal([6], Minutes(log, new EventFilter(Text: "_")));
        Assert.Empty(Minutes(log, new EventFilter(Text: "' OR 1=1 --")));
        // Whatever Text says of an event finds it.
        Assert.All(log.RecentEvents(), e => Assert.Contains(log.Events(new EventFilter(Text: e.Text), new EventPosition(), 100).Events, f => f.Id == e.Id));
    }

    [Fact]
    public void Filters_combine()
    {
        var log = Log();
        Assert.Equal([5], Minutes(log, new EventFilter(_hall, Noon.AddMinutes(2), Noon.AddMinutes(6), ["participant"], "simon", "loss")));
        Assert.Empty(Minutes(log, new EventFilter(_cave, Participant: "simon")));
    }

    [Fact]
    public void Pages_go_both_ways_through_matching_events_only()
    {
        var log = new ActivityLog(new Database(_dir.File("events.db")), _clock);
        for (var i = 1; i <= 12; i++)
        {
            log.Event("room.updated", detail: $"n{i}");
            log.Event("admin.login");
        }
        var filter = new EventFilter(Kinds: ["room"]);
        EventPage Page(EventPosition at) => log.Events(filter, at, 5);
        static string[] Details(EventPage p) => [.. p.Events.Select(e => e.Detail!)];

        var first = Page(new EventPosition());
        Assert.Equal(["n12", "n11", "n10", "n9", "n8"], Details(first));
        Assert.Equal((0, 12), (first.Newer, first.Total));

        var second = Page(new EventPosition(Before: first.Events[^1].Id));
        Assert.Equal(["n7", "n6", "n5", "n4", "n3"], Details(second));
        Assert.Equal((5, 12), (second.Newer, second.Total));

        var last = Page(new EventPosition(Before: second.Events[^1].Id));
        Assert.Equal(["n2", "n1"], Details(last));
        Assert.Equal((10, 12), (last.Newer, last.Total));

        var oldest = Page(new EventPosition(Oldest: true));
        Assert.Equal(["n5", "n4", "n3", "n2", "n1"], Details(oldest));
        Assert.Equal(7, oldest.Newer);

        // New events do not move an older page; only its place in the list changes.
        log.Event("room.updated", detail: "n13");
        var again = Page(new EventPosition(Before: first.Events[^1].Id));
        Assert.Equal(Details(second), Details(again));
        Assert.Equal((6, 13), (again.Newer, again.Total));

        Assert.Equal(["n12", "n11", "n10", "n9", "n8"], Details(Page(new EventPosition(After: second.Events[0].Id))));
        // Fewer than a page newer: the newest page, full.
        Assert.Equal(["n13", "n12", "n11", "n10", "n9"], Details(Page(new EventPosition(After: first.Events[1].Id))));

        Assert.Empty(log.Events(new EventFilter(Text: "none"), new EventPosition(), 5).Events);
    }

    [Fact]
    public async Task The_admin_api_filters_pages_and_names_deleted_rooms()
    {
        using var server = new ServerFactory(_dir.File("server.db"));
        server.Services.GetRequiredService<AdminPassword>().Set("correct horse");
        var admin = server.CreateClient();
        (await admin.PostAsJsonAsync("/api/admin/login", new { password = "correct horse" })).EnsureSuccessStatusCode();
        async Task<Rooms.RoomSnapshot> Create(string name) =>
            await (await admin.PostAsJsonAsync("/api/rooms", new { name })).Read<Rooms.RoomSnapshot>();
        var kept = await Create("Kept");
        var gone = await Create("Gone");
        (await admin.DeleteAsync($"/api/rooms/{gone.Id}")).EnsureSuccessStatusCode();

        var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(-1).ToString("O"));
        var page = await admin.GetFromJsonAsync<EventPage>($"/api/admin/events?kind=room.created&kind=room.deleted&from={from}&text=GONE&limit=1", Json.Options);
        Assert.Equal(("room.deleted", 2), (Assert.Single(page!.Events).Kind, page.Total));
        Assert.Equal("room.created", Assert.Single((await admin.GetFromJsonAsync<EventPage>(
            $"/api/admin/events?text=gone&limit=1&before={page.Events[0].Id}", Json.Options))!.Events).Kind);
        Assert.Equal(0, (await admin.GetFromJsonAsync<EventPage>($"/api/admin/events?to={from}", Json.Options))!.Total);

        var choices = await admin.GetFromJsonAsync<EventFilterChoices>("/api/admin/events/choices", Json.Options);
        Assert.Equal([new EventRoom(gone.Id, "Gone", true), new EventRoom(kept.Id, "Kept", false)], choices!.Rooms);
        Assert.Equal(["admin.login", "room.created", "room.deleted", "server.started"], choices.Kinds.Where(k => k != "admin.password-set"));
    }
}
