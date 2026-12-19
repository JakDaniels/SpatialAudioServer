// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using SpatialAudioServer.Api;
using SpatialAudioServer.Hosting;
using SpatialAudioServer.Media;
using SpatialAudioServer.Rooms;

namespace SpatialAudioServer.LoadTest;

/// <summary>
/// Load generator: fills rooms on a running server with fake clients (each sending its own tone), checks every
/// client hears everyone else and not itself, and reports server CPU/memory from /api/status.
/// Run it on a different machine from the server for meaningful CPU numbers: each fake client costs about as much
/// as the server spends per participant.
/// </summary>
/// <remarks>Explicit entry point: a top-level-statements Program would clash with the server's Program in the tests.</remarks>
public static class LoadTestProgram
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static async Task<int> Main(string[] args)
    {
        try
        {
            return await RunMainAsync(args);
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"Failed: {ex.Message}"); // the clients have already left
            return 1;
        }
    }

    private static async Task<int> RunMainAsync(string[] args)
    {
        if (args is ["--version"])
        {
            Console.WriteLine(AppVersion.Of(typeof(Program).Assembly));
            return 0;
        }
        if (args is ["--help"] or ["-h"] or ["-?"] or ["/?"])
        {
            Console.WriteLine(Options.Usage);
            return 0;
        }
        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(Options.Usage);
            return 2;
        }

        using var logs = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning));
        new GstRuntime(logs.CreateLogger<GstRuntime>()).Initialize();

        using var handler = new HttpClientHandler();
        if (options.Insecure)
        {
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        }
        using var http = new HttpClient(handler) { BaseAddress = options.Server, Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.Add("X-Api-Key", options.ApiKey);
        // The server's Connections page shows who is using it.
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"SpatialAudioServer.LoadTest/{AppVersion.Of(typeof(Program).Assembly).Split('+')[0]}");

        if (options.Room is { } roomId)
        {
            return await JoinRoomAsync(http, options, roomId, logs);
        }

        var status = await Status(http);
        var engines = options.Engines.Count > 0 ? options.Engines
            : [options.Spatial ? status.DefaultSpatialEngine ?? status.DefaultEngine : status.DefaultEngine];
        var results = new List<RunResult>();
        foreach (var engine in engines)
        {
            if (results.Count > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(3)); // let the previous run's teardown finish
            }
            results.Add(await RunAsync(http, options, engine, logs));
        }

        if (results.Count > 1)
        {
            Console.WriteLine();
            Console.WriteLine($"{"engine",-20} {"result",-6} {"CPU %core",9} {"% of all",8} {"MB",6} {"threads",7} {"heard min",9}");
            foreach (var r in results)
            {
                Console.WriteLine($"{r.Engine,-20} {(r.Pass ? "PASS" : "FAIL"),-6} {r.CpuCores * 100,9:F0} {r.CpuCores * 100 / r.Cores,8:F0} " +
                    $"{r.MemoryBytes / 1048576.0,6:F0} {r.Threads,7} {r.HeardMin,9:P1}");
            }
        }
        return results.All(r => r.Pass) ? 0 : 1;
    }

    /// <summary>
    /// The --around point: "X,Y,Z", or the position of the room's participant with that display name (e.g. an avatar
    /// in OpenSim, which uses global coordinates). Null (after an error message) when there is no such participant.
    /// </summary>
    private static async Task<Vec3?> Centre(HttpClient http, IReadOnlyList<Guid> roomIds, string around)
    {
        var parts = around.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length == 3 && parts.All(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
        {
            var v = parts.Select(p => double.Parse(p, CultureInfo.InvariantCulture)).ToArray();
            return new Vec3(v[0], v[1], v[2]);
        }
        foreach (var roomId in roomIds)
        {
            var list = await http.GetFromJsonAsync<JsonElement>($"api/rooms/{roomId}/participants", Json);
            foreach (var p in list.EnumerateArray())
            {
                if (string.Equals(p.GetProperty("displayName").GetString(), around, StringComparison.OrdinalIgnoreCase)
                    && p.TryGetProperty("position", out var pos) && pos.ValueKind == JsonValueKind.Object)
                {
                    return new Vec3(pos.GetProperty("x").GetDouble(), pos.GetProperty("y").GetDouble(), pos.GetProperty("z").GetDouble());
                }
            }
        }
        Console.Error.WriteLine($"--around: no participant named \"{around}\" with a position in room {string.Join(" or ", roomIds)}.");
        return null;
    }

    /// <summary>
    /// Room mode: adds fake speakers to an existing room (for listening tests in a browser) and keeps them there until
    /// Ctrl+C or --duration. Only its own participants are removed on exit; the room stays.
    /// </summary>
    private static async Task<int> JoinRoomAsync(HttpClient http, Options options, Guid roomId, ILoggerFactory logs)
    {
        using var room = await http.GetAsync($"api/rooms/{roomId}");
        if (!room.IsSuccessStatusCode)
        {
            Console.Error.WriteLine($"Room {roomId}: {(int)room.StatusCode} {await room.Content.ReadAsStringAsync()}");
            return 2;
        }
        var info = await room.Content.ReadFromJsonAsync<JsonElement>(Json);

        // An OpenSim region's room: each bot goes to the room a viewer standing where it does would be in (its parcel's,
        // or the region's), from the parcel maps the region module publishes; none where voice is off. --one-room: all
        // in this room.
        var placement = options.OneRoom ? null : await RegionRooms.LoadAsync(http, roomId, info, Json);
        if (placement is not null)
        {
            Console.WriteLine($"Region room: bots join the room of the parcel they stand in ({placement.Parcels.Count} parcel room(s) " +
                $"with their own voice{(placement.HasVoiceOff ? "; none where voice is off" : "")}; --one-room keeps them all here)");
        }

        var clips = new List<AudioClip>();
        var n = options.Participants;
        // --spatial: rings of 8 compass points round the centre (where the browser client stands); see BotLayout.
        // --random replaces the rings with places anywhere in the region (or a square round the centre).
        var places = Enumerable.Range(0, n)
            .Select(i => options.Spatial && options.Random is null ? BotLayout.Place(i, n, options.Radius) : null).ToList();
        var centre = new Vec3(0, 0, 0);
        if (options.Around is { } around)
        {
            if (await Centre(http, placement?.All.Select(r => r.Id).ToList() ?? [roomId], around) is not { } found)
            {
                return 2;
            }
            centre = found;
            Console.WriteLine($"Bots stand round {around} at {centre.X:0.#}, {centre.Y:0.#}, {centre.Z:0.#}");
        }
        // Where each bot stands and so what it says (region-local whole metres; see SpokenPosition).
        var region = RoomRegion.From(info);
        IReadOnlyList<RandomPlace>? scattered = null;
        if (options.Random is { } random)
        {
            if (options.Around is null)
            {
                // No --around: scatter round the middle of the region (the room's, else the first --region-size square).
                centre = region is { } r ? new Vec3(r.X + r.SizeX / 2, r.Y + r.SizeY / 2, 0)
                    : new Vec3(options.RegionSize / 2.0, options.RegionSize / 2.0, 0);
            }
            var seed = options.Seed ?? Random.Shared.Next();
            var area = RandomLayout.Area(centre, region, options.RegionSize, random.Size);
            scattered = RandomLayout.Places(n, new Random(seed), area, centre.Z);
            Console.WriteLine($"Bots stand at random in {area.MinX:0.#}..{area.MaxX:0.#}, {area.MinY:0.#}..{area.MaxY:0.#} " +
                $"at height {centre.Z:0.#} (--seed {seed} repeats this)");
        }
        // Where each bot is: where it was put, then where the server says it is (an in-world NPC stands on the ground,
        // and can be pushed or moved by a script). A bot that joins again after a server restart joins where it was.
        var current = Enumerable.Range(0, n).Select(i => scattered is not null ? scattered[i].Position
            : places[i]?.Position is { } p ? new Vec3(centre.X + p.X, centre.Y + p.Y, centre.Z + p.Z) : null).ToArray();
        Vec3? PositionOf(int i) => current[i];
        var spoken = Enumerable.Range(0, n)
            .Select(i => PositionOf(i) is { } p ? SpokenPosition.Local(p, region, options.RegionSize) : ((int, int, int)?)null).ToList();
        var phrases = Enumerable.Range(0, n).Select(i => SpokenPosition.Text(options.Name, i + 1, spoken[i])).ToList();
        // Speaking bots chatter (each on its own, random pauses) unless --in-turn or a -together keyword.
        SpeechMode Mode(bool together) => together ? SpeechMode.Together : options.InTurn ? SpeechMode.InTurn : SpeechMode.Chatter;
        string Describe(SpeechMode mode, IReadOnlyList<AudioClip> arranged) => mode switch
        {
            SpeechMode.Chatter => $"chattering (each on its own, {options.Pause} pauses)",
            SpeechMode.Together => $"speaking together, a {arranged[0].Length.TotalSeconds:F1} s cycle",
            _ => $"taking turns, a {arranged[0].Length.TotalSeconds:F1} s cycle",
        };
        // A chattering bot's line said again with its new position (one source of speech only); else null.
        Func<int, AudioClip>? speak = null;
        foreach (var file in options.AudioFiles)
        {
            var keyword = file.ToLowerInvariant();
            if (keyword is "voices" or "voices-together")
            {
                // Pre-rendered natural voices (any platform): each bot's line joined from its voice's clips.
                var mode = Mode(keyword == "voices-together");
                var voices = BotVoices.Load(options.VoicesDirectory);
                var lines = Enumerable.Range(0, n).Select(i => voices.Line(i, spoken[i])).ToList();
                var arranged = AudioClip.Arrange(lines, phrases.Select(p => $"\"{p}\"").ToList(), mode, options.Pause);
                clips.AddRange(arranged);
                if (mode == SpeechMode.Chatter && options.AudioFiles.Count == 1)
                {
                    speak = i => AudioClip.Arrange([voices.Line(i, spoken[i])], [$"\"{phrases[i]}\""], mode, options.Pause)[0];
                }
                Console.WriteLine($"Audio: {voices.Voices.Count} voices from {voices.Directory} {Describe(mode, arranged)}, e.g. {arranged[^1].Path}");
                continue;
            }
            if (keyword is "flite" or "flite-together")
            {
                // Synthesised on the spot with libflite (Linux): robotic, but needs no voice files.
                var mode = Mode(keyword == "flite-together");
                var voices = AudioClip.Speech(phrases, mode, options.Pause);
                clips.AddRange(voices);
                if (mode == SpeechMode.Chatter && options.AudioFiles.Count == 1)
                {
                    speak = i => AudioClip.Speech([phrases[i]], mode, options.Pause, firstVoice: i)[0];
                }
                Console.WriteLine($"Audio: {voices.Count} flite voices {Describe(mode, voices)}, e.g. {voices[^1].Path}");
                continue;
            }
            if (keyword is "white-noise" or "pink-noise")
            {
                // Broadband, for hearing filters (air absorption, head shadow) that speech hides.
                clips.Add(AudioClip.Noise(pink: keyword == "pink-noise"));
                Console.WriteLine($"Audio: {clips[^1].Path}, continuous");
                continue;
            }
            var clip = AudioClip.Load(file);
            clips.Add(clip);
            Console.WriteLine($"Audio {clip.Path}: {clip.Length.TotalSeconds:F1} s");
        }

        var talkers = Math.Min(options.Talkers ?? n, n);
        var volume = options.Volume ?? (clips.Count > 0 ? 1.0 : 0.1);
        var tones = Enumerable.Range(0, n).Select(i => 300.0 + 50 * i).ToArray();
        Console.WriteLine($"Joining room \"{info.GetProperty("name").GetString()}\" ({roomId}) on {options.Server} with {n} " +
            $"participant(s), {talkers} talking ({(clips.Count > 0 ? "audio" : "tones")}) at volume {volume:F2}");

        var roomSpatial = info.TryGetProperty("spatial", out var flag) && flag.GetBoolean();
        if (options.Spatial && !roomSpatial)
        {
            Console.WriteLine("Note: the room is not spatial, so positions are ignored (create it with Spatial ticked).");
        }

        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        // Bot i (null: not in a room: it stands where voice is off), and the room it is in.
        var bots = new FakeClient?[n];
        var botRoom = new Guid[n];
        IEnumerable<FakeClient> Clients() => bots.OfType<FakeClient>();

        // Bot i joins (again, after a server restart, or in another room after moving across a parcel border: same
        // name and audio, where it is now). Null where voice is off.
        async Task<FakeClient?> Join(int i)
        {
            var name = BotName(options, i);
            var position = PositionOf(i);
            var target = new BotRoom(roomId, "");
            if (placement is not null && position is { } standing)
            {
                if (placement.RoomAt(standing) is not { } found)
                {
                    Console.WriteLine($"  {name} stands where voice is off: not joined");
                    return null;
                }
                target = found;
            }
            var orientation = scattered?[i].Orientation;
            var join = await Post<JoinResponse>(http, $"api/rooms/{target.Id}/participants", new { displayName = name, position, orientation });
            botRoom[i] = target.Id;
            // Each client of a shared clip starts at a different point so they don't speak in unison.
            var clip = clips.Count > 0 ? clips[i % clips.Count] : null;
            var sharing = clips.Count > 0 ? (n + clips.Count - 1) / clips.Count : 1;
            var offset = clip is null ? 0 : (int)((long)clip.Pcm.Length * (i / Math.Max(1, clips.Count)) / sharing);
            var client = new FakeClient(name, tones[i], tones, options.JitterBufferMs, logs.CreateLogger("fake"), volume,
                talking: i < talkers, clip: clip, clipOffsetBytes: offset);
            try
            {
                await client.ConnectAsync(http, join.ParticipantId, join.JoinToken, inWorldAvatar: options.Npc);
            }
            catch
            {
                client.Dispose();
                throw;
            }
            Console.WriteLine($"  {name} joined{(placement is null ? "" : $" {target.Name}")} ({join.ParticipantId}){(i < talkers ? "" : ", silent")}" +
                (places[i] is { } place ? $", {place.Distance:0.#} m {BotLayout.Describe(place.Octant)}" : "") +
                (scattered?[i] is { } at && position is { } p ? $", at {p.X:0.#}, {p.Y:0.#}, {p.Z:0.#} facing {at.Facing:0}°" : ""));
            return client;
        }

        // A server restart (its start time changes) loses every participant: the bots then join again.
        async Task<DateTimeOffset?> StartedAt()
        {
            try
            {
                return (await Status(http)).StartedAt;
            }
            catch (Exception)
            {
                return null; // still down
            }
        }
        var startedAt = await StartedAt();

        // Where the server has each bot now (an NPC on the ground, pushed, or moved by a script): a chattering bot
        // whose spoken position changed says its new one from its next line.
        var spatialRoom = roomSpatial && options.Spatial;
        async Task FollowPositions()
        {
            var positions = new Dictionary<Guid, Vec3>();
            foreach (var inRoom in botRoom.Where((_, i) => bots[i] is not null).Distinct())
            {
                JsonElement list;
                try
                {
                    list = await http.GetFromJsonAsync<JsonElement>($"api/rooms/{inRoom}/participants", Json);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
                {
                    return; // the server is busy or restarting: next time
                }
                foreach (var p in list.EnumerateArray())
                {
                    if (p.TryGetProperty("position", out var pos) && pos.ValueKind == JsonValueKind.Object
                        && Guid.TryParse(p.GetProperty("id").GetString(), out var id))
                    {
                        positions[id] = new Vec3(pos.GetProperty("x").GetDouble(), pos.GetProperty("y").GetDouble(), pos.GetProperty("z").GetDouble());
                    }
                }
            }
            for (var i = 0; i < n; i++)
            {
                if (bots[i] is not { } bot || !positions.TryGetValue(bot.ParticipantId, out var now))
                {
                    continue;
                }
                current[i] = now;
                var local = SpokenPosition.Local(now, region, options.RegionSize);
                if (spoken[i] != local)
                {
                    spoken[i] = local;
                    phrases[i] = SpokenPosition.Text(options.Name, i + 1, local);
                    if (speak is not null && i < talkers)
                    {
                        clips[i] = speak(i); // also for joining again
                        bot.ReplaceClip(clips[i]);
                    }
                    Console.WriteLine($"  {bot.Name} is now at {now.X:0.#}, {now.Y:0.#}, {now.Z:0.#}" +
                        (speak is not null && i < talkers ? $": \"{phrases[i]}\"" : ""));
                }
                // Moved across a parcel border (pushed, or by a script): into the room there, as a viewer goes.
                if (placement is not null && placement.RoomAt(now)?.Id != botRoom[i])
                {
                    var left = botRoom[i];
                    try
                    {
                        bots[i] = await Join(i);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"  {bot.Name} could not join the room it moved into ({ex.Message}); staying");
                        continue;
                    }
                    try
                    {
                        await bot.LeaveAsync(http);
                    }
                    catch (Exception)
                    {
                        await http.DeleteAsync($"api/rooms/{left}/participants/{bot.ParticipantId}");
                    }
                    bot.Dispose();
                    if (bots[i] is null)
                    {
                        Console.WriteLine($"  {bot.Name} moved where voice is off: left");
                    }
                }
            }
        }
        try
        {
            for (var i = 0; i < n && !stop.IsCancellationRequested; i++)
            {
                bots[i] = await Join(i);
            }

            Console.WriteLine(options.DurationSet
                ? $"Running for {options.Duration.TotalSeconds:F0} s (Ctrl+C to leave early)"
                : "Running until Ctrl+C");
            var until = options.DurationSet ? DateTime.UtcNow + options.Duration : DateTime.MaxValue;
            var reported = new HashSet<FakeClient>();
            var rejoin = new HashSet<int>(); // bots to join again after a server restart
            for (var tick = 1; !stop.IsCancellationRequested && DateTime.UtcNow < until; tick++)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stop.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                if (Clients().Any(c => c.Removed || c.IceError is not null || !c.AudioFlowing)
                    && await StartedAt() is { } now && now != startedAt)
                {
                    Console.WriteLine("The server restarted: joining again");
                    startedAt = now;
                    reported.Clear();
                    rejoin.UnionWith(Enumerable.Range(0, n).Where(i => bots[i] is not null));
                }
                foreach (var i in rejoin.ToList())
                {
                    if (stop.IsCancellationRequested)
                    {
                        break;
                    }
                    try
                    {
                        var again = await Join(i);
                        bots[i]?.Dispose();
                        bots[i] = again;
                        rejoin.Remove(i);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"  {BotName(options, i)} could not join again ({ex.Message}); trying again in a second");
                    }
                }
                if (rejoin.Count > 0)
                {
                    continue;
                }
                foreach (var gone in Clients().Where(c => c.Removed && reported.Add(c)))
                {
                    Console.WriteLine($"  {gone.Name} was removed by the server");
                }
                if (!Clients().Any())
                {
                    Console.WriteLine("No bot is in a room (they all stand where voice is off); exiting.");
                    return 0;
                }
                if (Clients().All(c => c.Removed))
                {
                    HttpResponseMessage check;
                    try
                    {
                        check = await http.GetAsync($"api/rooms/{roomId}");
                    }
                    catch (HttpRequestException)
                    {
                        continue; // the server is going or restarting: decided once it answers
                    }
                    using var _ = check;
                    Console.WriteLine(check.StatusCode == System.Net.HttpStatusCode.NotFound
                        ? "The room was deleted; exiting."
                        : "Every bot was removed from the room; exiting.");
                    return 0;
                }
                if (tick % 3 == 0 && spatialRoom)
                {
                    await FollowPositions();
                }
                if (tick % 10 == 0)
                {
                    var active = Clients().Where(c => !c.Removed).ToList();
                    var failed = active.Where(c => c.IceError is not null).Select(c => c.Name).ToList();
                    Console.WriteLine($"  {active.Count(c => c.AudioFlowing)}/{active.Count} receiving audio" +
                        (failed.Count > 0 ? $"; ICE exchange failed: {string.Join(", ", failed)}" : ""));
                }
            }
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            Console.WriteLine("Leaving…");
            for (var i = 0; i < n; i++)
            {
                if (bots[i] is not { } client)
                {
                    continue;
                }
                if (client.Removed)
                {
                    client.Dispose(); // already gone on the server
                    continue;
                }
                try
                {
                    await client.LeaveAsync(http);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"  {client.Name}: leave failed ({ex.Message}); removing it via the control API");
                    await http.DeleteAsync($"api/rooms/{botRoom[i]}/participants/{client.ParticipantId}");
                }
                client.Dispose();
            }
        }
    }

    /// <summary>The display name: "Bot 1", "Bot 2", … (counted from 1).</summary>
    private static string BotName(Options options, int index) => $"{options.Name} {index + 1}";

    private sealed record RunResult(string Engine, bool Pass, double CpuCores, int Cores, long MemoryBytes, int Threads, double HeardMin);

    private static async Task<RunResult> RunAsync(HttpClient http, Options options, string engine, ILoggerFactory logs)
    {
        var n = options.Participants;
        var talkers = Math.Min(options.Talkers ?? n, n);
        var volume = Math.Min(0.1, 0.6 / Math.Max(1, talkers)); // keep the sum of the tones heard under full scale
        var tones = Enumerable.Range(0, n).Select(i => 300.0 + 50 * i).ToArray(); // exact Goertzel bins at 20 ms
        Console.WriteLine($"Server {options.Server}, engine {engine}{(options.Spatial ? ", spatial" : "")}: {options.Rooms} room(s) x {n} " +
            $"participants ({talkers} talking), tone volume {volume:F3}");
        // Spatial: everyone somewhere in a 30 m square facing anywhere (few listeners share a rendering, so close to
        // the worst case for clustering), all within range; distant talkers are quieter, so the meter listens lower.
        var random = new Random(1234);

        var rooms = new List<Guid>();
        var clients = new List<(FakeClient Client, int Room)>();
        try
        {
            for (var r = 0; r < options.Rooms; r++)
            {
                var room = await Post<RoomSnapshot>(http, "api/rooms",
                    new { name = $"loadtest-{engine}-{r}", maxParticipants = n, engine, spatial = options.Spatial });
                rooms.Add(room.Id);
                for (var i = 0; i < n; i++)
                {
                    var yaw = random.NextDouble() * Math.PI; // half-angle for the quaternion about z
                    var join = await Post<JoinResponse>(http, $"api/rooms/{room.Id}/participants", options.Spatial
                        ? new
                        {
                            displayName = $"load-{r}-{i}",
                            position = (object)new Vec3(random.NextDouble() * 30, random.NextDouble() * 30, 22),
                            orientation = (object)new Quat(0, 0, Math.Sin(yaw), Math.Cos(yaw)),
                        }
                        : new { displayName = $"load-{r}-{i}", position = (object)null!, orientation = (object)null! });
                    var client = new FakeClient($"r{r}p{i}", tones[i], tones, options.JitterBufferMs, logs.CreateLogger("fake"), volume,
                        talking: i < talkers, threshold: options.Spatial ? volume / 10 : null); // codec artefacts reach ~volume/20
                    clients.Add((client, r));
                    await client.ConnectAsync(http, join.ParticipantId, join.JoinToken);
                }
                Console.WriteLine($"  room {r}: {n} connected");
            }

            var settle = Stopwatch.StartNew();
            while (settle.Elapsed < TimeSpan.FromSeconds(45))
            {
                clients.ForEach(c => c.Client.Meter.Reset());
                await Task.Delay(1000);
                if (clients.All(c => Score(c, clients).HeardFraction >= 0.99))
                {
                    break;
                }
            }
            // Warm-up: engines finish building after everyone connects (matrix-shared finds its talkers, builds their
            // personal mixes and splits listeners into clusters) and .NET is still compiling hot paths. Measuring
            // straight away counted that one-off work as steady-state CPU.
            Console.WriteLine($"Settled in {settle.Elapsed.TotalSeconds:F1} s; warming up for {options.Warmup.TotalSeconds:F0} s, " +
                $"then measuring for {options.Duration.TotalSeconds:F0} s");
            await Task.Delay(options.Warmup);

            var before = await Status(http);
            var wall = Stopwatch.StartNew();
            var self = Process.GetCurrentProcess().TotalProcessorTime;
            clients.ForEach(c => c.Client.Meter.Reset());
            await Task.Delay(options.Duration);
            var after = await Status(http);
            var elapsed = wall.Elapsed.TotalSeconds;
            var selfCpu = (Process.GetCurrentProcess().TotalProcessorTime - self).TotalSeconds;

            var scores = clients.Select(c => Score(c, clients)).ToList();
            var serverCpu = (after.Process.CpuSeconds - before.Process.CpuSeconds) / elapsed;
            var pairs = options.Rooms * n * (n - 1);
            Console.WriteLine();
            Console.WriteLine($"engine            {engine}");
            Console.WriteLine($"participants      {clients.Count} ({pairs} source→listener pairs)");
            Console.WriteLine($"server CPU        {serverCpu * 100:F0}% of one core = {serverCpu * 100 / after.Process.ProcessorCount:F0}% of {after.Process.ProcessorCount} cores");
            Console.WriteLine($"server memory     {after.Process.WorkingSetBytes / 1048576.0:F0} MB, {after.Process.Threads} threads");
            Console.WriteLine($"load tool CPU     {selfCpu / elapsed * 100:F0}% of one core (shares the machine if run on the server)");
            if (await MediaStats(http, rooms[0]) is { } stats)
            {
                Console.WriteLine($"room 0 media      {string.Join(", ", stats.Counters.Select(c => $"{c.Key} {c.Value}"))}");
            }
            Console.WriteLine($"heard (others)    min {scores.Min(s => s.HeardFraction):P1}, mean {scores.Average(s => s.MeanPresence):P1} of frames");
            Console.WriteLine($"heard (self)      max {scores.Max(s => s.SelfPresence):P1} of frames (must be ~0: mix-minus)");
            Console.WriteLine($"leaked (other rooms) max {scores.Max(s => s.ForeignPresence):P1}");

            var ok = scores.All(s => s.HeardFraction >= 0.99 && s.SelfPresence < 0.02 && s.ForeignPresence < 0.02);
            if (!ok)
            {
                // Who failed and what they heard: tone → presence (and mean L/R amplitude).
                foreach (var (client, room) in clients.Where((c, i) =>
                    scores[i] is var s && !(s.HeardFraction >= 0.99 && s.SelfPresence < 0.02 && s.ForeignPresence < 0.02)))
                {
                    var levels = client.Meter.Levels();
                    Console.WriteLine($"  {client.Name} ({client.ToneHz} Hz, {(client.Talking ? "talking" : "silent")}) hears " +
                        string.Join(", ", client.Meter.Presence().Where(p => p.Value > 0.02)
                            .Select(p => $"{p.Key}:{p.Value:P0} (L {levels[p.Key].Left:F3} R {levels[p.Key].Right:F3})")));
                }
            }
            Console.WriteLine(ok ? "RESULT: PASS" : "RESULT: FAIL");
            return new RunResult(engine, ok, serverCpu, after.Process.ProcessorCount, after.Process.WorkingSetBytes, after.Process.Threads,
                scores.Min(s => s.HeardFraction));
        }
        finally
        {
            foreach (var (client, _) in clients)
            {
                client.Dispose();
            }
            foreach (var room in rooms)
            {
                await http.DeleteAsync($"api/rooms/{room}");
            }
        }
    }

    /// <summary>
    /// HeardFraction: share of same-room others whose tone was present in more than half the frames.
    /// MeanPresence: average presence of those tones. Self/Foreign: worst presence of own tone / other rooms' tones
    /// (rooms reuse the same tones, so foreign leakage is only detectable as "too many" — reported for one room only).
    /// </summary>
    private static (double HeardFraction, double MeanPresence, double SelfPresence, double ForeignPresence) Score(
        (FakeClient Client, int Room) me, List<(FakeClient Client, int Room)> all)
    {
        var presence = me.Client.Meter.Presence();
        // Expected: every other talker in the same room.
        var others = all.Where(o => o.Room == me.Room && o.Client != me.Client && o.Client.Talking).Select(o => o.Client.ToneHz).ToList();
        if (others.Count == 0)
        {
            return (1, 1, presence[me.Client.ToneHz], 0);
        }
        var heard = others.Count(t => presence[t] > 0.5) / (double)others.Count;
        var mean = others.Average(t => presence[t]);
        // A tone that is an exact multiple of a talker's (600 Hz = 2 × 300 Hz) also catches that talker's codec
        // harmonics, and one at 2a − b of two talkers (2 × 400 − 300 = 500 Hz) their third-order intermodulation:
        // faint (~volume/12 at worst, seen in spatial rooms where one talker is near) but above the low spatial
        // threshold. Such a tone cannot show a leak, so it is not judged.
        var talkers = all.Where(o => o.Room == me.Room && o.Client.Talking).Select(o => o.Client.ToneHz).ToList();
        bool Harmonic(double hz) =>
            talkers.Any(t => hz > t && Math.Abs(hz / t - Math.Round(hz / t)) < 1e-9)
            || talkers.Any(a => talkers.Any(b => a != b && Math.Abs(2 * a - b - hz) < 1e-9));
        var foreign = presence.Where(p => p.Key != me.Client.ToneHz && !others.Contains(p.Key) && !Harmonic(p.Key))
            .Select(p => p.Value).DefaultIfEmpty(0).Max();
        var self = Harmonic(me.Client.ToneHz) ? 0 : presence[me.Client.ToneHz];
        return (heard, mean, self, foreign);
    }

    private static async Task<T> Post<T>(HttpClient http, string path, object body)
    {
        using var response = await http.PostAsJsonAsync(path, body);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"POST {path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    /// <summary>The room's engine counters (encoders, clusters…), or null from a server without the endpoint.</summary>
    private static async Task<RoomMediaStats?> MediaStats(HttpClient http, Guid roomId)
    {
        using var response = await http.GetAsync($"api/rooms/{roomId}/media");
        return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<RoomMediaStats>(Json) : null;
    }

    private static async Task<StatusResponse> Status(HttpClient http) =>
        (await http.GetFromJsonAsync<StatusResponse>("api/status", Json))!;

    /// <summary>--random: anywhere in the region, or (with <see cref="Size"/>) a square of that many metres round the centre.</summary>
    private sealed record RandomArea(double? Size);

    private sealed record Options(
        System.Uri Server, string ApiKey, int Participants, int Rooms, TimeSpan Duration, uint JitterBufferMs, bool Insecure,
        IReadOnlyList<string> Engines, int? Talkers, Guid? Room, IReadOnlyList<string> AudioFiles, double? Volume, string Name,
        bool DurationSet, bool Spatial, double Radius, TimeSpan Warmup, string? VoicesDirectory, string? Around, bool Npc,
        int RegionSize, RandomArea? Random, int? Seed, bool InTurn, PauseRange Pause, bool OneRoom)
    {
        public const string Usage =
            "Usage: SpatialAudioServer.LoadTest --api-key KEY [--server http://host:5000] [--participants 4] [--rooms 1]\n" +
            "                                   [--duration 20] [--warmup 10] [--jitter-ms 100] [--insecure] [--engine a,b,...]\n" +
            "                                   [--talkers K] [--spatial]\n" +
            "       SpatialAudioServer.LoadTest --version | --help\n" +
            "  The API key can also come from SAS_API_KEY. --insecure accepts the server's self-signed certificate.\n" +
            "  --engine runs the same load against each named mix engine in turn and prints a comparison\n" +
            "  (default: the server's default engine; GET /api/status lists them).\n" +
            "  --talkers K: only the first K clients in each room send their tone (default: all); the rest send silence.\n" +
            "  --spatial: spatial rooms, everyone placed at random in a 30 m square facing a random way.\n" +
            "\n" +
            "Room mode (listening tests): SpatialAudioServer.LoadTest --api-key KEY --room ROOM_ID [--participants 4]\n" +
            "                                   [--audio voices|file.wav[,...]] [--spatial [--radius 5] [--around X,Y,Z|NAME]] [--talkers K]\n" +
            "                                   [--volume 1.0] [--name Bot] [--duration SECONDS] [--voices DIR] [--npc]\n" +
            "                                   [--region-size 256] [--random [SIZE]] [--seed N] [--in-turn] [--pause 2-30] [--one-room]\n" +
            "  Adds participants to an existing room (e.g. one you are in with the browser client) and keeps them there\n" +
            "  until Ctrl+C or --duration, then removes them; the room is left alone. They send a tone each, or speak:\n" +
            "  --audio voices: natural pre-rendered voices (scripts/loadtest-linux-x64/voices; --voices DIR elsewhere).\n" +
            "  Each bot says \"Hello, I am Bot 1\" (--name changes \"Bot\" for flite), and with --spatial \"at position X, Y,\n" +
            "  Z\" (whole metres, region-local). They chatter: each repeats its line on its own, with a random pause after\n" +
            "  it (--pause MIN-MAX seconds, default 2-30, or one value; longer pauses, fewer talking at once); --in-turn\n" +
            "  has them take turns instead, voices-together all speak at once. flite /\n" +
            "  flite-together: the same words synthesised by libflite\n" +
            "  (Linux only, robotic). white-noise / pink-noise: steady noise across the whole spectrum, to hear\n" +
            "  filtering by distance and direction. Or loop audio files (any format GStreamer decodes; shared round-robin).\n" +
            "  --volume scales what they send (default 1.0 for audio, 0.1 for tones).\n" +
            "  --spatial (spatial rooms): bots stand on the 8 compass points of rings round the centre, where the browser\n" +
            "  client puts you facing east: bots 1-8 on the first ring (--radius, default 5 m), 9-16 10 m further out, ….\n" +
            "  --around (implies --spatial): the rings' centre, a point or the participant with that display name (e.g. an\n" +
            "  OpenSim avatar: they use global coordinates).\n" +
            "  --region-size M: the spoken position is global mod M (default 256) when the room does not say its region\n" +
            "  (the OpenSim module records each region's corner and size, var-regions included, in its rooms).\n" +
            "  --random [SIZE] (implies --spatial): bots stand at random, facing any way, anywhere in the room's region\n" +
            "  (or in a SIZE m square round the centre: --around, else the middle of the region), at the centre's height; NPCs settle onto the ground themselves.\n" +
            "  --seed N repeats a layout (each run prints its seed).\n" +
            "  An OpenSim region's room (region:<uuid>) puts each bot in the room a viewer standing there would be in: its\n" +
            "  parcel's when the parcel has its own voice, else the region's; none where voice is off (from the maps the\n" +
            "  region module publishes). A bot moved across a parcel border joins the room there. --one-room: all in ROOM_ID.\n" +
            "  --npc: ask the room's region (OpenSim module, WebUserAvatars = optional or always) to show each bot in-world\n" +
            "  as an NPC at its position.";

        public static Options Parse(string[] args)
        {
            var server = new System.Uri("http://localhost:5000/");
            var key = Environment.GetEnvironmentVariable("SAS_API_KEY");
            int participants = 4, rooms = 1;
            var duration = TimeSpan.FromSeconds(20);
            uint jitter = 100;
            var insecure = false;
            var engines = new List<string>();
            int? talkers = null;
            Guid? room = null;
            var audio = new List<string>();
            double? volume = null;
            var name = "Bot";
            var durationSet = false;
            var spatial = false;
            var radius = 5.0;
            var warmup = TimeSpan.FromSeconds(10);
            string? voices = null;
            string? around = null;
            var npc = false;
            var regionSize = 256;
            RandomArea? random = null;
            int? seed = null;
            var inTurn = false;
            var pause = PauseRange.Default;
            var oneRoom = false;
            for (var i = 0; i < args.Length; i++)
            {
                string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
                switch (args[i])
                {
                    case "--server": server = new System.Uri(Value().TrimEnd('/') + "/"); break;
                    case "--api-key": key = Value(); break;
                    case "--participants": participants = int.Parse(Value(), CultureInfo.InvariantCulture); break;
                    case "--rooms": rooms = int.Parse(Value(), CultureInfo.InvariantCulture); break;
                    case "--duration": duration = TimeSpan.FromSeconds(double.Parse(Value(), CultureInfo.InvariantCulture)); durationSet = true; break;
                    case "--room": room = Guid.TryParse(Value(), out var id) ? id : throw new ArgumentException("--room needs a room ID (a UUID)."); break;
                    case "--audio": audio.AddRange(Value().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                    case "--volume": volume = double.Parse(Value(), CultureInfo.InvariantCulture); break;
                    case "--name": name = Value(); break;
                    case "--spatial": spatial = true; break;
                    case "--around": around = Value(); spatial = true; break;
                    case "--radius": radius = double.Parse(Value(), CultureInfo.InvariantCulture); break;
                    case "--warmup": warmup = TimeSpan.FromSeconds(double.Parse(Value(), CultureInfo.InvariantCulture)); break;
                    case "--voices": voices = Value(); break;
                    case "--npc": npc = true; break;
                    case "--region-size": regionSize = int.Parse(Value(), CultureInfo.InvariantCulture); break;
                    case "--random":
                        // An optional size: taken when the next argument is a number.
                        double? size = null;
                        if (i + 1 < args.Length && double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
                        {
                            size = s > 0 ? s : throw new ArgumentException("--random SIZE must be more than 0 m.");
                            i++;
                        }
                        random = new RandomArea(size);
                        spatial = true;
                        break;
                    case "--seed": seed = int.Parse(Value(), CultureInfo.InvariantCulture); break;
                    case "--in-turn": inTurn = true; break;
                    case "--pause": pause = PauseRange.Parse(Value()); break;
                    case "--one-room": oneRoom = true; break;
                    case "--jitter-ms": jitter = uint.Parse(Value(), CultureInfo.InvariantCulture); break;
                    case "--insecure": insecure = true; break;
                    case "--talkers": talkers = int.Parse(Value(), CultureInfo.InvariantCulture); break;
                    case "--engine": engines.AddRange(Value().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                    default: throw new ArgumentException($"Unknown argument {args[i]}.");
                }
            }
            if (string.IsNullOrEmpty(key))
            {
                throw new ArgumentException("An API key is required (--api-key or SAS_API_KEY).");
            }
            if (participants is < 1 or > 32 || rooms < 1)
            {
                throw new ArgumentException("--participants must be 1–32 and --rooms at least 1.");
            }
            if (talkers is < 0)
            {
                throw new ArgumentException("--talkers must be 0 or more.");
            }
            if (audio.Count > 0 && room is null)
            {
                throw new ArgumentException("--audio needs --room: the load test measures tones, so it can't use audio files.");
            }
            if (npc && room is null)
            {
                throw new ArgumentException("--npc needs --room: NPCs are for bots in an OpenSim region's room.");
            }
            if (room is not null && engines.Count > 0)
            {
                throw new ArgumentException("--engine can't be used with --room: the room already has its engine.");
            }
            if (random is not null && room is null)
            {
                throw new ArgumentException("--random needs --room: it places bots in an existing room.");
            }
            if (regionSize < 1)
            {
                throw new ArgumentException("--region-size must be at least 1 m.");
            }
            if (volume is < 0 or > 10)
            {
                throw new ArgumentException("--volume must be between 0 and 10.");
            }
            return new Options(server, key, participants, rooms, duration, jitter, insecure, engines, talkers, room, audio, volume, name,
                durationSet, spatial, radius, warmup, voices, around, npc, regionSize, random, seed, inTurn, pause, oneRoom);
        }
    }
}
