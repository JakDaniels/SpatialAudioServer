// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Options;
using SpatialAudioServer.Configuration;
using SpatialAudioServer.Hosting;
using SpatialAudioServer.Media;
using SpatialAudioServer.Media.Engines;
using SpatialAudioServer.Media.Spatial;
using SpatialAudioServer.Monitoring;
using SpatialAudioServer.Rooms;

namespace SpatialAudioServer.Api;

public sealed record RoomDetails(
    Guid Id, string Name, string? ExternalId, int MaxParticipants, System.Text.Json.Nodes.JsonObject? Metadata,
    DateTimeOffset CreatedAt, int ParticipantCount, string Engine, bool Spatial, ClientPose ClientPose,
    IReadOnlyList<ParticipantSnapshot> Participants, InWorldAvatars InWorldAvatars = InWorldAvatars.Off, string? SpatialProfile = null,
    string? Acoustics = null, RoomInUse? InUse = null, System.Text.Json.Nodes.JsonObject? AcousticParameters = null);

/// <summary>
/// <c>GET /api/rooms/{id}/acoustics</c>: what may be tuned and what the room sounds like.
/// </summary>
/// <param name="Acoustics">The room's preset (null = outdoor).</param>
/// <param name="AcousticParameters">What the room sets (overriding the preset), by key.</param>
/// <param name="Values">Every parameter's value in effect, by key (null without media or the acousticmultimixer
/// plugin), with <c>room</c>, <c>reverbRoomLevel</c>, and <c>overridden</c> and <c>derived</c> (the keys set, and those
/// the room's dimensions give).</param>
/// <param name="Rendered">The room's engine is <c>acoustic</c>, so these are heard; other engines ignore them.</param>
/// <param name="Parameters">What each parameter is: key, element property (the in-world notecard key), group, kind,
/// unit, range, choices.</param>
public sealed record RoomAcousticsResponse(
    string? Acoustics, System.Text.Json.Nodes.JsonObject? AcousticParameters, System.Text.Json.Nodes.JsonObject? Values, bool Rendered,
    IReadOnlyList<string> Presets, IReadOnlyList<AcousticParameter> Parameters);

public sealed record JoinResponse(
    Guid ParticipantId, Guid RoomId, string JoinToken, string SignalUrl, DateTimeOffset ExpiresAt, Guid? ReplacedParticipantId);

public sealed record StatusResponse(
    string Version, DateTimeOffset StartedAt, double UptimeSeconds, GstStatusDto Gstreamer, int Rooms, int Participants,
    LimitOptions Limits, ProcessStatus Process, string DefaultEngine, IReadOnlyList<MixEngineInfo> Engines,
    string DefaultSpatialEngine, IReadOnlyList<string>? Acoustics = null);

/// <summary>Server process resources; the load tool samples CpuSeconds twice to get CPU use over a window.</summary>
public sealed record ProcessStatus(double CpuSeconds, int ProcessorCount, long WorkingSetBytes, int Threads);

public sealed record GstStatusDto(bool Enabled, bool Ok, string? Version, IReadOnlyList<string> MissingElements, string? Error);

/// <summary>The control API (PLAN.md "JSON API"). Every endpoint requires an API key.</summary>
public static class ControlApi
{
    private static readonly string Version =
        AppVersion.Informational;

    public static void MapControlApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/status", (RoomManager rooms, GstRuntime gst, IOptions<LimitOptions> limits, IOptions<MediaOptions> media, ServerClock clock) =>
        {
            var g = gst.Status;
            return new StatusResponse(
                Version, clock.StartedAt, Math.Round(clock.Uptime.TotalSeconds, 1),
                new GstStatusDto(g.Enabled, g.Ok, g.Version, g.MissingElements, g.Error),
                rooms.RoomCount, rooms.ParticipantCount, limits.Value, CurrentProcess(),
                media.Value.Engine, MixEngines.All, media.Value.SpatialEngine, RoomAcoustics.Names);
        });

        // A program (the OpenSim module) says what it is and that it is still there, under a lasting id of its own choice,
        // and when it stops. The reply says when to do so again. Its other requests carry the id in X-Sas-Client.
        api.MapPut("/connections/{clientId}", (string clientId, ConnectionIntroduction body, HttpContext http, Connections connections) =>
            connections.Introduce(http, clientId, body));
        api.MapPost("/connections/{clientId}/stopped", (string clientId, Connections connections) =>
        {
            connections.SignOff(clientId);
            return Results.NoContent();
        });

        var roomsApi = api.MapGroup("/rooms");

        roomsApi.MapPost("/", (CreateRoomCommand body, RoomManager rooms) =>
        {
            var room = rooms.CreateRoom(body);
            return Results.Created($"/api/rooms/{room.Id}", room);
        });

        roomsApi.MapGet("/", (string? externalId, RoomManager rooms) => rooms.ListRooms(externalId));

        // Get-or-create by external id: 201 when created, 200 with the existing room otherwise.
        roomsApi.MapPut($"/by-external/{{{RoomExternalId}}}", (string roomExternalId, EnsureRoomCommand? body, RoomManager rooms) =>
        {
            var (room, created) = rooms.EnsureRoom(roomExternalId, body);
            return created ? Results.Created($"/api/rooms/{room.Id}", room) : Results.Ok(room);
        });

        // Every room route exists twice: by our id and by external id (OpenSim region/parcel UUID). Likewise for
        // participants (OpenSim avatar UUID), so the region module never has to store our ids.
        MapRoom(roomsApi.MapGroup($"/{{{RoomId}:guid}}"));
        MapRoom(roomsApi.MapGroup($"/by-external/{{{RoomExternalId}}}"));
    }

    /// <summary>Notes which program each control-API request comes from (<see cref="Connections"/>).</summary>
    public static void UseConnections(this WebApplication app)
    {
        var connections = app.Services.GetRequiredService<Connections>();
        app.Use((http, next) =>
        {
            // Introductions say more than their request does.
            if (http.Request.Path.StartsWithSegments("/api", out var rest) && !rest.StartsWithSegments("/connections"))
            {
                connections.Seen(http);
            }
            return next(http);
        });
    }

    private static ProcessStatus CurrentProcess()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return new ProcessStatus(
            process.TotalProcessorTime.TotalSeconds, Environment.ProcessorCount, process.WorkingSet64, process.Threads.Count);
    }

    private const string RoomId = "roomId";
    private const string RoomExternalId = "roomExternalId";
    private const string ParticipantId = "participantId";
    private const string ParticipantExternalId = "participantExternalId";

    private static void MapRoom(RouteGroupBuilder room)
    {
        room.MapGet("/", (HttpContext http, RoomManager rooms) =>
        {
            var (r, participants) = rooms.GetRoom(ResolveRoom(http, rooms));
            return new RoomDetails(r.Id, r.Name, r.ExternalId, r.MaxParticipants, r.Metadata, r.CreatedAt, r.ParticipantCount, r.Engine, r.Spatial,
                r.ClientPose, participants, r.InWorldAvatars, r.SpatialProfile, r.Acoustics, r.InUse, r.AcousticParameters);
        });

        // The room's acoustics: its preset, what it overrides, every value in effect, and what each parameter is. Set
        // them with PATCH (acoustics, acousticParameters).
        room.MapGet("/acoustics", async (HttpContext http, RoomManager rooms, IRoomMedia media) =>
        {
            var (r, _) = rooms.GetRoom(ResolveRoom(http, rooms));
            var engine = r.InUse?.Engine ?? r.Engine;
            return new RoomAcousticsResponse(r.Acoustics, r.AcousticParameters, await media.AcousticValuesAsync(r),
                engine == AcousticEngine.Name, RoomAcoustics.Names, AcousticParameters.All);
        });

        // Viewer keys the integration has removed (its NPCs, guests): SL viewers drop them from their lists.
        room.MapPost("/viewers-gone", (HttpContext http, ViewerKeysGoneCommand body, RoomManager rooms) =>
            Results.Ok(new { reported = rooms.ViewerKeysGone(ResolveRoom(http, rooms), body) }));

        // What may change after creation: whether the integration shows web and bot participants in-world, the room's
        // acoustics, its metadata (merged by top-level key; null removes one), and its engine and distance curve (the
        // media takes them when the room is next empty; until then the room shows what is in use as inUse).
        room.MapPatch("/", (HttpContext http, UpdateRoomCommand body, RoomManager rooms) =>
            rooms.UpdateRoom(ResolveRoom(http, rooms), body));

        // Mixing statistics from the room's engine (encoders, talkers, clusters…): 404 when media is disabled.
        room.MapGet("/media", async (HttpContext http, RoomManager rooms, IRoomMedia media) =>
            await media.StatsAsync(ResolveRoom(http, rooms)) is { } stats ? Results.Ok(stats) : Results.NotFound());

        room.MapDelete("/", (HttpContext http, RoomManager rooms) =>
        {
            rooms.DeleteRoom(ResolveRoom(http, rooms));
            return Results.NoContent();
        });

        var participants = room.MapGroup("/participants");

        participants.MapPost("/", (HttpContext http, AddParticipantCommand body, RoomManager rooms, Connections connections) =>
        {
            var roomId = ResolveRoom(http, rooms);
            var join = rooms.AddParticipant(roomId, body);
            var id = join.Participant.Id;
            connections.Brought(http, id);
            return Results.Created(
                $"/api/rooms/{roomId}/participants/{id}",
                new JoinResponse(id, roomId, join.JoinToken, $"/signal/{id}", join.ExpiresAt, join.ReplacedParticipantId));
        });

        participants.MapGet("/", (HttpContext http, RoomManager rooms) => rooms.ListParticipants(ResolveRoom(http, rooms)));

        // Many participants' positions at once: the simulator's avatar positions, a few times a second.
        room.MapPost("/poses", (HttpContext http, PoseBatchCommand body, RoomManager rooms) =>
            rooms.UpdatePoses(ResolveRoom(http, rooms), body));

        // Audio files played into the room from a place (#58).
        var sources = room.MapGroup("/sources");
        sources.MapGet("/", (HttpContext http, RoomManager rooms) => rooms.ListSources(ResolveRoom(http, rooms)));
        sources.MapPost("/", (HttpContext http, AddSourceCommand body, RoomManager rooms) =>
        {
            var source = rooms.AddSource(ResolveRoom(http, rooms), body);
            return Results.Created($"/api/rooms/{source.RoomId}/sources/{source.Id}", source);
        });
        sources.MapPost("/positions", (HttpContext http, MoveSourcesCommand body, RoomManager rooms) =>
            rooms.MoveSources(ResolveRoom(http, rooms), body));
        sources.MapGet("/{sourceId:guid}", (HttpContext http, Guid sourceId, RoomManager rooms) =>
            rooms.GetSource(ResolveRoom(http, rooms), sourceId));
        sources.MapPatch("/{sourceId:guid}", (HttpContext http, Guid sourceId, UpdateSourceCommand body, RoomManager rooms) =>
            rooms.UpdateSource(ResolveRoom(http, rooms), sourceId, body));
        sources.MapDelete("/{sourceId:guid}", (HttpContext http, Guid sourceId, RoomManager rooms) =>
        {
            rooms.RemoveSource(ResolveRoom(http, rooms), sourceId);
            return Results.NoContent();
        });

        MapParticipant(participants.MapGroup($"/{{{ParticipantId}:guid}}"));
        MapParticipant(participants.MapGroup($"/by-external/{{{ParticipantExternalId}}}"));
    }

    private static void MapParticipant(RouteGroupBuilder participant)
    {
        participant.MapGet("/", (HttpContext http, RoomManager rooms) =>
        {
            var (roomId, participantId) = ResolveParticipant(http, rooms);
            return rooms.GetParticipant(roomId, participantId);
        });

        participant.MapPatch("/", (HttpContext http, UpdateParticipantCommand body, RoomManager rooms) =>
        {
            var (roomId, participantId) = ResolveParticipant(http, rooms);
            return rooms.UpdateParticipant(roomId, participantId, body);
        });

        participant.MapDelete("/", (HttpContext http, RoomManager rooms) =>
        {
            var (roomId, participantId) = ResolveParticipant(http, rooms);
            rooms.RemoveParticipant(roomId, participantId);
            return Results.NoContent();
        });
    }

    private static Guid ResolveRoom(HttpContext http, RoomManager rooms)
    {
        var values = http.Request.RouteValues;
        return values.TryGetValue(RoomId, out var id)
            ? Guid.Parse((string)id!)
            : rooms.ResolveRoom((string)values[RoomExternalId]!);
    }

    private static (Guid RoomId, Guid ParticipantId) ResolveParticipant(HttpContext http, RoomManager rooms)
    {
        var roomId = ResolveRoom(http, rooms);
        var values = http.Request.RouteValues;
        var participantId = values.TryGetValue(ParticipantId, out var id)
            ? Guid.Parse((string)id!)
            : rooms.ResolveParticipant(roomId, (string)values[ParticipantExternalId]!);
        return (roomId, participantId);
    }
}

/// <summary>When the process started, for <c>/api/status</c>.</summary>
public sealed class ServerClock(TimeProvider time)
{
    public DateTimeOffset StartedAt { get; } = time.GetUtcNow();

    public TimeSpan Uptime => time.GetUtcNow() - StartedAt;
}
