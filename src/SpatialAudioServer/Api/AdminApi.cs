// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using SpatialAudioServer.Hosting;
using SpatialAudioServer.Media;
using SpatialAudioServer.Monitoring;
using SpatialAudioServer.Rooms;
using SpatialAudioServer.Storage;

namespace SpatialAudioServer.Api;

/// <summary>
/// Admin-only endpoints (admin session cookie; API keys are not enough): the event log, session history, live
/// media statistics and the pipeline graph. Everything else the admin UI does goes through the control API, which
/// an admin session may also use.
/// </summary>
public static class AdminApi
{
    public static void MapAdminApi(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin").RequireAuthorization(AdminAuthentication.AdminPolicy);

        // A page of the event log, newest first, with how many events match. Filters (EventFilter): ?room=, ?from= (that
        // time or later), ?to= (before that time), ?kind= (repeatable; a type or a group such as "room"), ?participant=,
        // ?text=, ?connection= (a program on the Connections page). Which page: the newest, or ?before= / ?after= an event id, or ?oldest=true. ?limit= 1–500.
        // Filtered, it may take seconds on a long log: one at a time, stopped when the browser no longer wants it.
        admin.MapGet("/events", (ActivityLog activity, AdminWork work, IOptions<JsonOptions> json, HttpContext http, Guid? room,
            DateTimeOffset? from, DateTimeOffset? to, string[]? kind, string? participant, string? text, long? before, long? after,
            bool? oldest, int? limit, Guid? connection) =>
        {
            var filter = new EventFilter(room, from, to, kind, participant, text, connection);
            return RunAsync(filter.IsEmpty ? work.Monitoring : work.Searches, json, http, () => activity.Events(
                filter, new EventPosition(before, after, oldest ?? false), Math.Clamp(limit ?? 25, 1, 500), http.RequestAborted));
        });

        // The event types and rooms (deleted ones too) that the log can be filtered by.
        admin.MapGet("/events/choices", (ActivityLog activity, AdminWork work, IOptions<JsonOptions> json, HttpContext http) =>
            RunAsync(work.Searches, json, http, activity.FilterChoices));

        // The load now, what needs attention and the busiest rooms. While someone asks, readings are taken every 2 s
        // (every 10 s on a busy machine: secondsToNext).
        admin.MapGet("/dashboard", (Dashboard dashboard, AdminWork work, IOptions<JsonOptions> json, HttpContext http) =>
            RunAsync(work.Monitoring, json, http, dashboard.Read));

        // The load over time: ?range=hour, day, week, month or year.
        admin.MapGet("/load", async (LoadHistory history, AdminWork work, IOptions<JsonOptions> json, HttpContext http, string? range) =>
            LoadHistory.RangeNames.Contains(range ??= "hour")
                ? await RunAsync(work.Monitoring, json, http, () => history.Read(range))
                : Results.Problem($"range must be one of: {string.Join(", ", LoadHistory.RangeNames)}.", statusCode: StatusCodes.Status400BadRequest));

        // The highest value of each figure since a time, and when it was.
        admin.MapGet("/load/highest", (LoadHistory history, AdminWork work, IOptions<JsonOptions> json, HttpContext http, DateTimeOffset since) =>
            RunAsync(work.Monitoring, json, http, () => history.Highest(since)));

        // The programs that use the control API, how many people use web browsers, and the API keys refused.
        admin.MapGet("/connections", (Connections connections, AdminWork work, IOptions<JsonOptions> json, HttpContext http) =>
            RunAsync(work.Monitoring, json, http, connections.Read));

        admin.MapDelete("/connections/{id:guid}", (Guid id, Connections connections) =>
        {
            connections.Forget(id);
            return Results.NoContent();
        });

        admin.MapDelete("/connections/refused", (Connections connections) =>
        {
            connections.ForgetRefused();
            return Results.NoContent();
        });

        // The files that audio sources can play, and the limits, for the Sources tab.
        admin.MapGet("/source-files", (RoomManager rooms, AdminWork work, IOptions<JsonOptions> json, HttpContext http) =>
            RunAsync(work.Monitoring, json, http, rooms.SourceChoices));

        admin.MapGet("/rooms/{roomId:guid}/sessions", (Guid roomId, RoomManager rooms, ActivityLog activity) =>
        {
            rooms.GetRoom(roomId); // 404 for an unknown room
            return activity.Sessions(roomId);
        });

        // Where each person in a spatial room has been in the last few minutes, for the map. ?after= the reply's "at" from
        // last time: only what is new since then.
        admin.MapGet("/rooms/{roomId:guid}/trails", (Guid roomId, RoomManager rooms, RoomTrails trails, AdminWork work,
            IOptions<JsonOptions> json, HttpContext http, long? after) =>
        {
            rooms.GetRoom(roomId);
            return RunAsync(work.Monitoring, json, http, () => trails.Read(roomId, after));
        });

        // How the people in a spatial room moved between two times (Unix milliseconds, at most a week apart), for the map's
        // playback. May be thinned out (spacingSeconds).
        admin.MapGet("/rooms/{roomId:guid}/paths", async (Guid roomId, RoomManager rooms, RoomPaths paths, AdminWork work,
            IOptions<JsonOptions> json, HttpContext http, long from, long to) =>
        {
            rooms.GetRoom(roomId);
            return from >= 0 && from < to && to <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() && to - from <= RoomPaths.LongestPeriod.TotalMilliseconds
                ? await RunAsync(work.Searches, json, http, () => paths.Read(roomId, from, to, http.RequestAborted))
                : Results.Problem($"from must be before to, by at most {RoomPaths.LongestPeriod.TotalDays} days.", statusCode: StatusCodes.Status400BadRequest);
        });

        // Engine counters plus each participant's input level and connection statistics (poll it: ~1/s is fine).
        admin.MapGet("/rooms/{roomId:guid}/live", async (Guid roomId, RoomManager rooms, IRoomMedia media) =>
        {
            rooms.GetRoom(roomId);
            return await media.LiveStatsAsync(roomId) is { } live ? Results.Ok(live) : MediaDisabled();
        });

        admin.MapGet("/rooms/{roomId:guid}/graph.dot", async (Guid roomId, RoomManager rooms, IRoomMedia media) =>
        {
            rooms.GetRoom(roomId);
            return await media.PipelineDotAsync(roomId) is { } dot
                ? Results.File(System.Text.Encoding.UTF8.GetBytes(dot), "text/vnd.graphviz", $"room-{roomId.ToString()[..8]}.dot")
                : NoPipeline();
        });

        // The pipeline view (/admin/graph.html): elements, pads and links, top-level elements tagged with their summary
        // block. ?expand=path (repeatable) also lists that bin's children.
        admin.MapGet("/rooms/{roomId:guid}/graph", async (Guid roomId, string[]? expand, RoomManager rooms, IRoomMedia media) =>
        {
            rooms.GetRoom(roomId);
            if (expand is { Length: > MaxExpanded })
            {
                return Results.Problem($"At most {MaxExpanded} bins can be expanded.", statusCode: StatusCodes.Status400BadRequest);
            }
            return await media.PipelineGraphAsync(roomId, (expand ?? []).ToHashSet(StringComparer.Ordinal)) is { } graph
                ? Results.Ok(graph)
                : NoPipeline();
        });

        // Every readable property of one element (?path= as in the graph).
        admin.MapGet("/rooms/{roomId:guid}/graph/element", async (Guid roomId, string path, RoomManager rooms, IRoomMedia media) =>
        {
            rooms.GetRoom(roomId);
            return await media.ElementDetailsAsync(roomId, path) is { } details
                ? Results.Ok(details)
                : Results.Problem($"No element '{path}' (or the room has no pipeline).", statusCode: StatusCodes.Status404NotFound);
        });
    }

    /// <summary>Does the work, and makes the reply's JSON, on a thread that gives way to the audio.</summary>
    private static async Task<IResult> RunAsync<T>(LowPriorityThread thread, IOptions<JsonOptions> json, HttpContext http, Func<T> work) =>
        Results.Bytes(await thread.RunAsync(
            () => JsonSerializer.SerializeToUtf8Bytes(work(), json.Value.SerializerOptions), http.RequestAborted), "application/json; charset=utf-8");

    private const int MaxExpanded = 200;

    private static IResult NoPipeline() =>
        Results.Problem("The room has no pipeline: nobody is in it (media runs only while it has participants), or media is " +
            "disabled on this server.", statusCode: StatusCodes.Status404NotFound);

    private static IResult MediaDisabled() =>
        Results.Problem("Media is disabled on this server (Media:Enabled=false).", statusCode: StatusCodes.Status404NotFound);
}
