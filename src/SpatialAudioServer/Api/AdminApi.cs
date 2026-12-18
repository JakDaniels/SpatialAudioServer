// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using SpatialAudioServer.Media;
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
        // ?text=. Which page: the newest, or ?before= / ?after= an event id, or ?oldest=true. ?limit= 1–500.
        admin.MapGet("/events", (ActivityLog activity, Guid? room, DateTimeOffset? from, DateTimeOffset? to, string[]? kind,
            string? participant, string? text, long? before, long? after, bool? oldest, int? limit) =>
            activity.Events(new EventFilter(room, from, to, kind, participant, text),
                new EventPosition(before, after, oldest ?? false), Math.Clamp(limit ?? 25, 1, 500)));

        // The event types and rooms (deleted ones too) that the log can be filtered by.
        admin.MapGet("/events/choices", (ActivityLog activity) => activity.FilterChoices());

        admin.MapGet("/rooms/{roomId:guid}/sessions", (Guid roomId, RoomManager rooms, ActivityLog activity) =>
        {
            rooms.GetRoom(roomId); // 404 for an unknown room
            return activity.Sessions(roomId);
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

    private const int MaxExpanded = 200;

    private static IResult NoPipeline() =>
        Results.Problem("The room has no pipeline: nobody is in it (media runs only while it has participants), or media is " +
            "disabled on this server.", statusCode: StatusCodes.Status404NotFound);

    private static IResult MediaDisabled() =>
        Results.Problem("Media is disabled on this server (Media:Enabled=false).", statusCode: StatusCodes.Status404NotFound);
}
