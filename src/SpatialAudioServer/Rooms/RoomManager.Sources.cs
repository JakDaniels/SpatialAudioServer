// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using SpatialAudioServer.Configuration;
using SpatialAudioServer.Media;
using SpatialAudioServer.Media.Engines;

namespace SpatialAudioServer.Rooms;

/// <summary>The rooms' audio sources (<see cref="AudioSourceSnapshot"/>).</summary>
public sealed partial class RoomManager
{
    public const double MaxSourceVolume = 4;

    private SourceOptions SourceSettings => mediaOptions.Value.Sources;

    public IReadOnlyList<AudioSourceDetails> ListSources(Guid roomId)
    {
        var states = media.SourceStates(roomId);
        lock (_lock)
        {
            var room = FindRoom(roomId);
            return room.Sources.Values.OrderBy(s => s.CreatedAt).Select(s => Details(room, s, states)).ToList();
        }
    }

    public AudioSourceDetails GetSource(Guid roomId, Guid sourceId)
    {
        var states = media.SourceStates(roomId);
        lock (_lock)
        {
            var room = FindRoom(roomId);
            return Details(room, FindSource(room, sourceId), states);
        }
    }

    public AudioSourceDetails AddSource(Guid roomId, AddSourceCommand command)
    {
        new Validation()
            .Required("name", command.Name, Validation.MaxNameLength)
            .Required("url", command.Url, SourceFiles.MaxUrlLength)
            .Check("url", command.Url is null || SourceFiles.UrlProblem(command.Url, SourceSettings.Streams) is null, SourceFiles.UrlProblem(command.Url ?? "", SourceSettings.Streams) ?? "")
            .Check("position", command.Position is not null, "is required")
            .Position("position", command.Position)
            .Position("rightPosition", command.RightPosition)
            .Range("volume", command.Volume, 0, MaxSourceVolume)
            .Optional("owner", command.Owner, Validation.MaxExternalIdLength)
            .SourceShape(command.Direction, command.Shape, command.Cone, command.Range, command.ToeIn)
            .Check("cone", ShapeOf(command.Shape, command.Cone, SourceShapes.Everywhere) != SourceShapes.Custom || command.Cone is not null,
                "is needed for the custom shape")
            .ThrowIfInvalid();
        AudioSourceSnapshot source;
        IReadOnlyList<AudioSourceSnapshot> all;
        long revision;
        lock (_lock)
        {
            var room = FindRoom(roomId);
            if (!SourceSettings.Enabled)
            {
                throw new ConflictException("Audio sources are turned off on this server (Media:Sources:Enabled).");
            }
            var name = command.Name!.Trim();
            CheckSourceName(room, name, null);
            if (room.Sources.Count >= SourceSettings.MaxPerRoom)
            {
                throw new LimitExceededException($"The room already has {SourceSettings.MaxPerRoom} audio sources, the most allowed.");
            }
            if (_rooms.Values.Sum(r => r.Sources.Count) >= SourceSettings.MaxTotal)
            {
                throw new LimitExceededException($"The server already has {SourceSettings.MaxTotal} audio sources, the most allowed.");
            }
            var now = time.GetUtcNow();
            source = new AudioSourceSnapshot(Guid.NewGuid(), roomId, name, command.Url!.Trim(), command.Position!,
                command.Volume ?? 1, command.Loop ?? false, command.Playing ?? true, command.Owner, now)
            {
                RightPosition = command.RightPosition,
                Direction = command.Direction,
                Shape = ShapeOf(command.Shape, command.Cone, SourceShapes.Everywhere),
                Cone = ShapeOf(command.Shape, command.Cone, SourceShapes.Everywhere) == SourceShapes.Custom ? command.Cone : null,
                Range = command.Range is > 0 ? command.Range : null,
                ToeIn = command.ToeIn ?? 0,
            };
            sources.Save(source);
            room.Sources[source.Id] = source;
            activity.Event("source.added", roomId, detail: $"{source.Name} ({source.Url})");
            (all, revision) = SourcesChanged(room);
        }
        log.LogInformation("Room {RoomId}: audio source {SourceId} added ({Url})", roomId, source.Id, source.Url);
        media.SourcesChanged(roomId, all, revision);
        return GetSource(roomId, source.Id);
    }

    public AudioSourceDetails UpdateSource(Guid roomId, Guid sourceId, UpdateSourceCommand command)
    {
        new Validation()
            .Optional("name", command.Name, Validation.MaxNameLength)
            .Check("url", command.Url is null || SourceFiles.UrlProblem(command.Url, SourceSettings.Streams) is null, SourceFiles.UrlProblem(command.Url ?? "", SourceSettings.Streams) ?? "")
            .Position("position", command.Position)
            .Position("rightPosition", command.RightPosition)
            .Range("volume", command.Volume, 0, MaxSourceVolume)
            .Optional("owner", command.Owner, Validation.MaxExternalIdLength)
            .SourceShape(command.Direction, command.Shape, command.Cone, command.Range, command.ToeIn)
            .ThrowIfInvalid();
        var states = media.SourceStates(roomId);
        IReadOnlyList<AudioSourceSnapshot> all;
        long revision;
        lock (_lock)
        {
            var room = FindRoom(roomId);
            var was = FindSource(room, sourceId);
            var name = command.Name?.Trim() ?? was.Name;
            CheckSourceName(room, name, sourceId);
            new Validation()
                .Check("stereo", command.Stereo != true || command.RightPosition is not null || was.RightPosition is not null, "needs a rightPosition")
                .Check("stereo", command.Stereo != false || command.RightPosition is null, "cannot be false with a rightPosition")
                .ThrowIfInvalid();
            var now = time.GetUtcNow();
            var source = was with
            {
                Name = name,
                Url = command.Url?.Trim() ?? was.Url,
                Position = command.Position ?? was.Position,
                RightPosition = command.Stereo == false ? null : command.RightPosition ?? was.RightPosition,
                Volume = command.Volume ?? was.Volume,
                Loop = command.Loop ?? was.Loop,
                Playing = command.Playing ?? was.Playing,
                Owner = command.Owner ?? was.Owner,
                Direction = command.Direction ?? was.Direction,
                Shape = ShapeOf(command.Shape, command.Cone, was.Shape),
                Cone = ShapeOf(command.Shape, command.Cone, was.Shape) == SourceShapes.Custom ? command.Cone ?? was.Cone : null,
                Range = command.Range is { } range ? range > 0 ? range : null : was.Range,
                ToeIn = command.ToeIn ?? was.ToeIn,
            };
            new Validation().Check("cone", source.Shape != SourceShapes.Custom || source.Cone is not null, "is needed for the custom shape")
                .ThrowIfInvalid();
            if (source.Url != was.Url || command.Restart == true)
            {
                source = source with { Clock = new PlayClock(TimeSpan.Zero, now, was.Clock.Jump + 1) };
            }
            else if (source.Playing != was.Playing || source.Loop != was.Loop)
            {
                // Where it is now, within the file: a loop that is to stop after this round has not ended long ago.
                var duration = states.TryGetValue(sourceId, out var state) ? state.Duration : null;
                var position = was.PositionAt(now);
                if (was.Loop)
                {
                    position = duration is { } length ? WithinLoop(position, length) : source.Loop ? position : TimeSpan.Zero;
                }
                source = source with { Clock = was.Clock with { Position = position, At = now } };
            }
            if (source == was)
            {
                return Details(room, was, states);
            }
            sources.Save(source);
            room.UnsavedSources.Remove(sourceId);
            room.Sources[sourceId] = source;
            if (Describe(was, source, command.Restart == true) is { Length: > 0 } what)
            {
                activity.Event("source.updated", roomId, detail: $"{source.Name}: {what}");
            }
            (all, revision) = SourcesChanged(room);
        }
        media.SourcesChanged(roomId, all, revision);
        return GetSource(roomId, sourceId);
    }

    /// <summary>Moves sources. They may move often, so the places are stored a little later (<see cref="SaveMovedSources"/>).</summary>
    public MoveSourcesResult MoveSources(Guid roomId, MoveSourcesCommand command)
    {
        var moves = command.Sources ?? [];
        if (moves.Count > MaxPoseBatch)
        {
            throw new LimitExceededException($"At most {MaxPoseBatch} sources per request.");
        }
        var validation = new Validation();
        for (var i = 0; i < moves.Count; i++)
        {
            validation
                .Check($"sources[{i}].position", moves[i].Position is not null || moves[i].RightPosition is not null || moves[i].Direction is not null,
                    "or rightPosition or direction is required")
                .Position($"sources[{i}].position", moves[i].Position)
                .Position($"sources[{i}].rightPosition", moves[i].RightPosition)
                .SourceShape(moves[i].Direction, null, null, null, prefix: $"sources[{i}].");
        }
        validation.ThrowIfInvalid();
        var unknown = new List<Guid>();
        IReadOnlyList<AudioSourceSnapshot> all;
        long revision;
        lock (_lock)
        {
            var room = FindRoom(roomId);
            foreach (var move in moves)
            {
                if (!room.Sources.TryGetValue(move.Id, out var source))
                {
                    unknown.Add(move.Id);
                }
                else if (source with
                    {
                        Position = move.Position ?? source.Position,
                        RightPosition = move.RightPosition ?? source.RightPosition,
                        Direction = move.Direction ?? source.Direction,
                    } is var moved && moved != source)
                {
                    room.Sources[move.Id] = moved;
                    room.UnsavedSources.Add(move.Id);
                }
            }
            (all, revision) = SourcesChanged(room);
        }
        media.SourcesChanged(roomId, all, revision);
        return new MoveSourcesResult(moves.Count - unknown.Count, unknown);
    }

    public void RemoveSource(Guid roomId, Guid sourceId)
    {
        IReadOnlyList<AudioSourceSnapshot> all;
        long revision;
        lock (_lock)
        {
            var room = FindRoom(roomId);
            var source = FindSource(room, sourceId);
            sources.Delete(sourceId);
            room.Sources.Remove(sourceId);
            room.UnsavedSources.Remove(sourceId);
            activity.Event("source.removed", roomId, detail: source.Name);
            (all, revision) = SourcesChanged(room);
        }
        log.LogInformation("Room {RoomId}: audio source {SourceId} removed", roomId, sourceId);
        media.SourcesChanged(roomId, all, revision);
    }

    public SourceChoices SourceChoices() =>
        new(SourceSettings.Enabled, SourceFolder, SourceFiles.List(SourceFolder), SourceSettings.MaxPerRoom, SourceSettings.MaxTotal,
            SourceSettings.Streams);

    /// <summary>The media could not play a source: into the event log, once for each try.</summary>
    private void SourceFailed(Guid roomId, Guid sourceId, int jump, AudioSourceStatus status)
    {
        lock (_lock)
        {
            if (!_rooms.TryGetValue(roomId, out var room) || !room.Sources.TryGetValue(sourceId, out var source) || source.Clock.Jump != jump
                || !room.FailuresLogged.Add((sourceId, jump)))
            {
                return; // gone or changed meanwhile, or the same again because the room filled again
            }
            activity.Event("source.failed", roomId,
                detail: $"{source.Name}: {status switch
                {
                    AudioSourceStatus.FileNotFound => "file not found",
                    AudioSourceStatus.Refused => "an address the server may not reach",
                    _ => "cannot be played",
                }} ({(SourceStreams.IsStream(source.Url) && Uri.TryCreate(source.Url, UriKind.Absolute, out var u) ? SourceStreams.Shown(u) : source.Url)})");
        }
    }

    /// <summary>Stores where sources have moved to since last time (every few seconds, and when the server stops).</summary>
    public void SaveMovedSources()
    {
        lock (_lock)
        {
            foreach (var room in _rooms.Values.Where(r => r.UnsavedSources.Count > 0))
            {
                foreach (var id in room.UnsavedSources)
                {
                    sources.Save(room.Sources[id]);
                }
                room.UnsavedSources.Clear();
            }
        }
    }

    internal static TimeSpan WithinLoop(TimeSpan position, TimeSpan duration) =>
        duration > TimeSpan.Zero ? TimeSpan.FromTicks(position.Ticks % duration.Ticks) : TimeSpan.Zero;

    /// <summary>Whether a room with these plays sources at all.</summary>
    internal static bool PlaysSources(bool spatial, string engine, SourceOptions options) =>
        options.Enabled && options.MaxPerRoom > 0 && spatial && engine == AcousticEngine.Name && MixEngines.Exists(engine)
        && SourcePlayer.Available;

    /// <summary>Under the lock: the room's sources for the media, numbered so that it can tell an older list from a newer one.</summary>
    private static (IReadOnlyList<AudioSourceSnapshot> All, long Revision) SourcesChanged(Room room) =>
        ([.. room.Sources.Values.OrderBy(s => s.CreatedAt)], ++room.SourcesRevision);

    private static AudioSourceSnapshot FindSource(Room room, Guid sourceId) =>
        room.Sources.TryGetValue(sourceId, out var source)
            ? source
            : throw new NotFoundException($"No audio source {sourceId} in room {room.Id}.");

    private static void CheckSourceName(Room room, string name, Guid? except)
    {
        if (room.Sources.Values.Any(s => s.Id != except && s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ConflictException($"The room already has an audio source named '{name}'.");
        }
    }

    /// <summary>What to say of a change in the event log: not volumes and places, which may change all the time.</summary>
    private static string Describe(AudioSourceSnapshot was, AudioSourceSnapshot now, bool restarted)
    {
        var what = new List<string>();
        if (now.Name != was.Name)
        {
            what.Add($"was {was.Name}");
        }
        if (now.Url != was.Url)
        {
            what.Add(now.Url);
        }
        if ((now.RightPosition is null) != (was.RightPosition is null))
        {
            what.Add(now.RightPosition is null ? "mono" : "stereo");
        }
        if (now.Loop != was.Loop)
        {
            what.Add(now.Loop ? "loop" : "once");
        }
        if (now.Playing != was.Playing)
        {
            what.Add(now.Playing ? "playing" : "paused");
        }
        else if (restarted)
        {
            what.Add("from the beginning");
        }
        return string.Join(", ", what);
    }

    /// <summary>Under the lock.</summary>
    private AudioSourceDetails Details(Room room, AudioSourceSnapshot s, IReadOnlyDictionary<Guid, AudioSourceState> states)
    {
        var state = states.GetValueOrDefault(s.Id);
        var stream = SourceStreams.IsStream(s.Url); // joined live: no place in time, no length
        var position = s.PositionAt(time.GetUtcNow());
        var over = !stream && !s.Loop && state?.Duration is { } length && position >= length;
        var status =
            !PlaysSources(room.Spatial, room.EngineInUse, SourceSettings) ? AudioSourceStatus.NotHeard
            : state?.Status is { } known && (s.Playing || known is not (AudioSourceStatus.Playing or AudioSourceStatus.Starting)) ? known
            : !stream && SourceFiles.Find(SourceFolder, s.Url) is null ? AudioSourceStatus.FileNotFound
            : !s.Playing ? AudioSourceStatus.Paused
            : over ? AudioSourceStatus.Ended
            : AudioSourceStatus.Waiting;
        if (state?.Duration is { } duration)
        {
            position = s.Loop ? WithinLoop(position, duration) : position < duration ? position : duration;
        }
        return new AudioSourceDetails(s.Id, s.RoomId, s.Name, s.Url, s.Position, s.Volume, s.Loop, s.Playing, s.Owner, s.CreatedAt, status,
            stream || state?.Duration is null && s.Loop ? null : Math.Round(position.TotalSeconds, 2),
            state?.Duration is { } d ? Math.Round(d.TotalSeconds, 2) : null, s.RightPosition,
            s.Direction, s.Shape, SourceShapes.ConeOf(s), s.Range, s.ToeIn);
    }

    /// <summary>The shape asked for: a cone alone means custom; neither keeps what it was.</summary>
    private static string ShapeOf(string? shape, SourceCone? cone, string was) =>
        shape?.Trim().ToLowerInvariant() ?? (cone is not null ? SourceShapes.Custom : was);

    private string SourceFolder => SourceFiles.Folder(SourceSettings, storage.Value, environment);
}
