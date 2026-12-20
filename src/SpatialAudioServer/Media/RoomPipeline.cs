// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using Gst;
using Gst.WebRTC;
using SpatialAudioServer.Configuration;
using SpatialAudioServer.Media.Engines;
using SpatialAudioServer.Rooms;

namespace SpatialAudioServer.Media;

/// <summary>
/// One GStreamer pipeline per room. This class owns each participant's webrtcbin endpoint (offer/answer, ICE,
/// connection state) and the order of teardown; the room's <see cref="IMixEngine"/> owns everything between a
/// participant's incoming RTP and the RTP sent back to them.
/// </summary>
/// <remarks>
/// Every graph change runs on the room's <see cref="RoomWorker"/>, except handing a newly announced incoming pad to
/// the engine, which must happen synchronously in pad-added (the streaming thread pushes as soon as the handler returns).
/// </remarks>
internal sealed class RoomPipeline : IDisposable
{
    private readonly Pipeline _pipeline;
    private readonly RoomWorker _worker;
    private readonly MediaOptions _options;
    private readonly ILogger _log;
    private readonly IMixEngine _engine;
    private readonly ConcurrentDictionary<Guid, ParticipantMedia> _participants = new();
    private readonly BusWatcher _bus;
    private readonly ViewerData _viewers;
    private readonly Timer? _inactivity;
    private readonly string _sourceFolder;
    private readonly ConcurrentDictionary<Guid, SourcePlayer> _sources = new(); // changed on the worker
    private readonly ConcurrentDictionary<Guid, (string Url, TimeSpan Duration)> _durations;
    private int _disposed;

    /// <param name="durations">Filled in as the sources' files are opened.</param>
    public RoomPipeline(RoomSnapshot room, MediaOptions options, ILogger log, string sourceFolder,
        ConcurrentDictionary<Guid, (string Url, TimeSpan Duration)> durations, ViewerDepartures? departures = null)
    {
        _sourceFolder = sourceFolder;
        _durations = durations;
        var roomId = room.Id;
        RoomId = roomId;
        EngineName = room.Engine;
        SpatialProfile = room.SpatialProfile;
        _options = options;
        _log = log;
        _pipeline = Pipeline.New($"room-{roomId:N}");
        _worker = new RoomWorker($"room-{roomId.ToString()[..8]}", log);
        if (_pipeline.SetState(State.Playing) == StateChangeReturn.Failure)
        {
            throw new InvalidOperationException($"Room {roomId} pipeline refused to go to PLAYING.");
        }
        _bus = new BusWatcher(_pipeline, $"room-{roomId.ToString()[..8]}", log);
        Spatial = room.Spatial;
        _engine = MixEngines.Create(room.Engine, new MixEngineContext(roomId, room.MaxParticipants, _pipeline, _worker, options, log, room.Spatial,
            room.SpatialProfile, room.Acoustics, room.AcousticParameters));
        _viewers = new ViewerData(_worker, options, () => _engine.InputLevels,
            id => _participants.TryGetValue(id, out var p) ? p.Endpoint?.Rtc : null, departures);
        if (options.InactiveConnectionTimeout > TimeSpan.Zero)
        {
            var every = TimeSpan.FromMilliseconds(Math.Clamp(options.InactiveConnectionTimeout.TotalMilliseconds / 4, 250, 5000));
            _inactivity = new Timer(_ => _worker.Post(CheckInactivity), null, every, every);
        }
    }

    /// <summary>
    /// Worker: a connection that says it is connected but has delivered no audio for Media:InactiveConnectionTimeout
    /// is reported failed, so the sweeper removes it like any other dead connection; if audio comes back first, it is
    /// reported connected again. GStreamer 1.28 notices a vanished client by itself (ICE consent freshness, ~27 s);
    /// 1.24 does not, so there this is the only way. Clients send RTP all the time, also when muted (silence or DTX
    /// frames).
    /// </summary>
    private void CheckInactivity()
    {
        var now = Environment.TickCount64;
        var timeout = (long)_options.InactiveConnectionTimeout.TotalMilliseconds;
        foreach (var p in _participants.Values)
        {
            if (p.Endpoint is not { Removed: false, Connected: true } endpoint)
            {
                continue;
            }
            var silentFor = now - Volatile.Read(ref endpoint.LastInbound);
            if (!endpoint.Inactive && silentFor >= timeout)
            {
                endpoint.Inactive = true;
                _log.LogWarning("Room {RoomId}: participant {ParticipantId} has sent nothing for {Seconds:F0} s; reporting its connection failed",
                    RoomId, p.Id, silentFor / 1000.0);
                StateChanged?.Invoke(p.Id, ParticipantState.Failed);
            }
            else if (endpoint.Inactive && silentFor < timeout)
            {
                endpoint.Inactive = false;
                _log.LogInformation("Room {RoomId}: participant {ParticipantId} is sending again", RoomId, p.Id);
                StateChanged?.Invoke(p.Id, ParticipantState.Connected);
            }
        }
    }

    /// <summary>The integration reports these viewer keys gone (see <see cref="ViewerData.Gone"/>).</summary>
    public void ViewerKeysGone(IReadOnlyList<string> keys) => _worker.Post(() => _viewers.Gone(keys));

    public Guid RoomId { get; }

    public string EngineName { get; }

    /// <summary>The distance curve the engine was made with (null: the server's default).</summary>
    public string? SpatialProfile { get; }

    public bool Spatial { get; }

    /// <summary>Raised on webrtcbin's thread when a participant's connection state changes.</summary>
    public event Action<Guid, ParticipantState>? StateChanged;

    /// <summary>Raised on an audio source's own thread when it cannot be played: its id, its clock's jump, what is wrong.</summary>
    public event Action<Guid, int, AudioSourceStatus>? SourceFailed;

    /// <summary>Raised on webrtcbin's SCTP thread for each text message on a participant's data channel.</summary>
    public event Action<Guid, string>? DataReceived;

    /// <summary>(source, listener) pairs the engine is mixing. For tests and stats.</summary>
    public Task<int> MixedPairsAsync() => _worker.InvokeAsync(() => _engine.MixedPairs);

    public Task<IReadOnlyDictionary<string, long>> CountersAsync() => _worker.InvokeAsync(() => _engine.Counters);

    public Task<RoomMediaStats> StatsAsync() =>
        _worker.InvokeAsync(() => new RoomMediaStats(EngineName, Spatial, _engine.MixedPairs, _engine.Counters));

    /// <summary>
    /// Engine stats plus, per participant, the input level and the connection's statistics. The get-stats requests
    /// go out on the worker (endpoints cannot be removed meanwhile); the replies are awaited off it.
    /// </summary>
    public async Task<RoomLiveStats> LiveStatsAsync()
    {
        var (media, levels, requests) = await _worker.InvokeAsync(() => (
            new RoomMediaStats(EngineName, Spatial, _engine.MixedPairs, _engine.Counters),
            _engine.InputLevels,
            _participants.Values.Select(p => (p.Id, Request: p.Endpoint is { } e ? TryRequestStats(e.Rtc) : null)).ToList()));
        var participants = await System.Threading.Tasks.Task.WhenAll(requests.Select(async r => new ParticipantLiveStats(
            r.Id,
            levels.TryGetValue(r.Id, out var rms) ? Math.Round(20 * Math.Log10(Math.Max(rms, 1e-5)), 1) : null,
            r.Request is null ? null : await r.Request.ResultAsync(TimeSpan.FromSeconds(2)))));
        return new RoomLiveStats(media, participants);
    }

    private WebRtcBin.StatsRequest? TryRequestStats(WebRtcBin rtc)
    {
        try
        {
            return rtc.RequestStats();
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Room {RoomId}: get-stats failed", RoomId);
            return null;
        }
    }

    /// <summary>The room's pipeline in Graphviz form (GStreamer's debug dump), taken on the worker.</summary>
    public Task<string> PipelineDotAsync() =>
        _worker.InvokeAsync(() => Global.DebugBinToDotData(_pipeline, DebugGraphDetails.All));

    /// <summary>A snapshot for the admin pipeline view (bins in <paramref name="expand"/> with their children), taken on the worker.</summary>
    public Task<PipelineGraph> GraphAsync(IReadOnlySet<string> expand) =>
        _worker.InvokeAsync(() => PipelineGraphReader.Read(_pipeline, EngineName, _participants.Keys.ToList(), RoomId, expand));

    /// <summary>One element's properties, or null if there is no element at that path.</summary>
    public Task<GraphElementDetails?> ElementDetailsAsync(string path) =>
        _worker.InvokeAsync(() => PipelineGraphReader.Details(_pipeline, path));

    public void AddParticipant(ParticipantSnapshot participant) => _worker.Post(() =>
    {
        if (_participants.TryAdd(participant.Id, new ParticipantMedia(participant.Id)))
        {
            _engine.ParticipantAdded(participant);
            _viewers.Added(participant);
        }
    });

    /// <summary>The room's acoustics changed.</summary>
    public void UpdateRoom(RoomSnapshot room) => _worker.Post(() => _engine.RoomUpdated(room));

    /// <summary>The room's audio sources, all of them: starts, changes and stops their players and mixer inputs to match.</summary>
    public void SetSources(IReadOnlyList<AudioSourceSnapshot> sources) => _worker.Post(() =>
    {
        if (_engine is not ISourceInputs inputs || !RoomManager.PlaysSources(Spatial, EngineName, _options.Sources))
        {
            return;
        }
        foreach (var id in _sources.Where(p =>
            sources.FirstOrDefault(s => s.Id == p.Key) is not { } s || p.Value.Stereo != (s.RightPosition is not null)).Select(p => p.Key).ToList())
        {
            _sources.TryRemove(id, out var player);
            player!.Dispose();
            inputs.RemoveSource(id);
        }
        foreach (var source in sources)
        {
            if (_sources.TryGetValue(source.Id, out var player))
            {
                inputs.UpdateSource(source);
                player.Update(source);
            }
            else if (_sources.Count < _options.Sources.MaxPerRoom) // more only if the limit was lowered since
            {
                var channel = SourcePlayer.NewChannel(source.Id);
                inputs.AddSource(source, channel); // before the player, so that its input is there to take the audio
                _sources[source.Id] = new SourcePlayer(source, channel, _sourceFolder, _options.Sources,
                    (url, duration) => _durations[source.Id] = (url, duration),
                    (jump, status) => SourceFailed?.Invoke(source.Id, jump, status), _log);
            }
        }
    });

    public AudioSourceStatus? SourceStatus(Guid sourceId) => _sources.TryGetValue(sourceId, out var player) ? player.State : null;

    /// <summary>The acoustic values in effect, when the room's engine is the acoustic one; else null.</summary>
    public Task<System.Text.Json.Nodes.JsonObject?> AcousticValuesAsync() =>
        _worker.InvokeAsync(() => (_engine as AcousticEngine)?.AcousticValues());

    public void UpdateParticipant(ParticipantSnapshot participant) => _worker.Post(() =>
    {
        if (_participants.ContainsKey(participant.Id))
        {
            _engine.ParticipantUpdated(participant);
            _viewers.Updated(participant);
        }
    });

    public void RemoveParticipant(Guid participantId) => _worker.Post(() =>
    {
        if (_participants.TryRemove(participantId, out var p))
        {
            RemoveEndpoint(p);
            _engine.ParticipantRemoved(participantId);
            _viewers.Removed(participantId);
            _log.LogInformation("Room {RoomId}: participant {ParticipantId} media removed", RoomId, participantId);
        }
    });

    /// <summary>Builds (or rebuilds) the participant's endpoint from the browser's offer and returns the answer.</summary>
    public Task<string> AnswerOfferAsync(Guid participantId, string offerSdp) => _worker.InvokeAsync(() =>
    {
        if (!_participants.TryGetValue(participantId, out var p))
        {
            throw new NotFoundException($"Participant {participantId} has no media in room {RoomId}.");
        }
        // The send branch payloads with the offer's Opus payload type (Chrome 111, Firefox 109).
        var payloadType = WebRtcBin.OpusPayloadType(offerSdp)
            ?? throw new ArgumentException("The offer has no Opus audio.");
        var mline = WebRtcBin.FirstAudioMLine(offerSdp)
            ?? throw new ArgumentException("The offer has no audio m-line.");

        if (p.Endpoint is not null)
        {
            _log.LogInformation("Room {RoomId}: participant {ParticipantId} re-offered; rebuilding its endpoint", RoomId, participantId);
            RemoveEndpoint(p);
        }

        var endpoint = BuildEndpoint(p);
        p.Endpoint = endpoint;
        try
        {
            // Deterministic answerer order (see WebRtcBin.PrepareSendPad): offer first, then bind the send branch to
            // the offered m-line's transceiver by requesting that m-line's sink pad explicitly.
            endpoint.Rtc.ApplyRemoteOffer(offerSdp);
            Pad rtcSink;
            using (var codec = Caps.FromString(MediaBlocks.SendCaps(payloadType)) ?? throw new InvalidOperationException("Bad send caps."))
            {
                rtcSink = endpoint.Rtc.PrepareSendPad(mline, codec);
            }
            endpoint.ListenerAttached = true;
            _engine.AttachListener(p.Id, payloadType, rtcSink);
            return endpoint.Rtc.CreateAndApplyAnswer();
        }
        catch
        {
            RemoveEndpoint(p);
            throw;
        }
    });

    public void AddRemoteCandidates(Guid participantId, IEnumerable<IceCandidate> candidates)
    {
        var rtc = RtcOf(participantId);
        foreach (var candidate in candidates)
        {
            rtc.AddRemoteCandidate(candidate);
        }
    }

    public Task<CandidateBatch> WaitForLocalCandidatesAsync(Guid participantId, int since, TimeSpan wait, CancellationToken cancel) =>
        RtcOf(participantId).WaitForLocalCandidatesAsync(since, wait, cancel);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try
        {
            _worker.InvokeAsync(() =>
            {
                foreach (var p in _participants.Values)
                {
                    RemoveEndpoint(p);
                    _engine.ParticipantRemoved(p.Id);
                }
                _participants.Clear();
                foreach (var player in _sources.Values)
                {
                    player.Dispose();
                }
                _engine.Dispose();
                _pipeline.SetState(State.Null);
                return true;
            }).Wait(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Room {RoomId}: teardown failed", RoomId);
        }
        foreach (var player in _sources.Values)
        {
            player.Dispose();
            player.Join(TimeSpan.FromSeconds(2));
        }
        _inactivity?.Dispose();
        _viewers.Dispose();
        _worker.Dispose();
        _bus.Dispose();
        _pipeline.Dispose();
    }

    private WebRtcBin RtcOf(Guid participantId) =>
        _participants.TryGetValue(participantId, out var p) && p.Endpoint is { } endpoint
            ? endpoint.Rtc
            : throw new ConflictException($"Participant {participantId} has not sent an offer yet.");

    private Endpoint BuildEndpoint(ParticipantMedia p)
    {
        var rtc = new WebRtcBin($"webrtc-{MediaBlocks.ShortId(p.Id)}", _options.JitterBufferMs);
        rtc.ConfigureIceServers(_options.IceServers, $"server-{MediaBlocks.ShortId(p.Id)}");
        rtc.ConfigureNetwork(_options.Network);
        MediaBlocks.Add(_pipeline, rtc.Element);
        var endpoint = new Endpoint(rtc);
        rtc.IncomingPad += pad => OnIncomingPad(p, endpoint, pad);
        rtc.ConnectionStateChanged += state =>
        {
            if (endpoint.Removed)
            {
                return; // a replaced endpoint (re-offer) must not report over its successor, e.g. a late "closed"
            }
            if (state == WebRTCPeerConnectionState.Failed)
            {
                _log.LogWarning("Room {RoomId}: participant {ParticipantId} connection failed: {Diagnostics}",
                    RoomId, p.Id, rtc.Diagnostics());
            }
            if (state == WebRTCPeerConnectionState.Connected)
            {
                _worker.Post(() =>
                {
                    if (!endpoint.Removed)
                    {
                        _viewers.Connected(p.Id);
                    }
                });
            }
            _worker.Post(() =>
            {
                // The inactivity clock starts at connection: a client that never sends counts as inactive too.
                endpoint.Connected = state == WebRTCPeerConnectionState.Connected;
                endpoint.Inactive = false;
                Volatile.Write(ref endpoint.LastInbound, Environment.TickCount64);
                if (endpoint.Connected && !endpoint.Removed && !endpoint.TransportWatched)
                {
                    endpoint.TransportWatched = WatchTransport(rtc, endpoint);
                    _log.LogDebug("Room {RoomId}: participant {ParticipantId} transport watched: {Watched}", RoomId, p.Id, endpoint.TransportWatched);
                }
            });
            StateChanged?.Invoke(p.Id, Map(state));
        };
        rtc.DataChannelOpened += () => _log.LogInformation("Room {RoomId}: participant {ParticipantId} data channel '{Label}' is open",
            RoomId, p.Id, rtc.DataChannelLabel);
        rtc.DataMessage += text =>
        {
            if (endpoint.Removed)
            {
                return;
            }
            Volatile.Write(ref endpoint.LastInbound, Environment.TickCount64);
            if (text.Contains("\"j\"", StringComparison.Ordinal) && SlData.Parse(text) is { Joined: true } join)
            {
                _worker.Post(() =>
                {
                    if (!endpoint.Removed)
                    {
                        _viewers.ViewerJoined(p.Id, join.Primary);
                    }
                });
            }
            DataReceived?.Invoke(p.Id, text);
        };
        // Only webrtcbin starts now; the engine starts its send branch once it is linked to the negotiated transceiver.
        rtc.Element.SyncStateWithParent();
        return endpoint;
    }

    /// <summary>
    /// Worker: counts everything the client sends as a sign of life, not only its audio: RTCP receiver reports and
    /// data-channel traffic arrive through webrtcbin's ICE source too. A client that only listens (an SL viewer with no
    /// microphone, or muted with no input device) sends no RTP at all, but keeps reporting what it receives; one that
    /// has vanished sends nothing. True once the transport was found.
    /// </summary>
    /// <summary>An element's factory name, disposing the factory's wrapper.</summary>
    internal static string? FactoryName(Element element)
    {
        using var factory = element.GetFactory();
        return factory?.Name;
    }

    private static bool WatchTransport(WebRtcBin rtc, Endpoint endpoint)
    {
        if (rtc.Element is not Bin bin)
        {
            return false;
        }
        // Every wrapper made here is disposed before returning: these are webrtcbin's own elements (DTLS ones among
        // them), and a wrapper left to the garbage collector would release its element after webrtcbin and the rest of
        // the connection had gone, and finalising a DTLS element then crashed (#33).
        using var iterator = bin.IterateRecurse();
        var inner = iterator.Items<Element>().ToList();
        var found = 0;
        try
        {
            foreach (var source in inner.Where(e => FactoryName(e) == "nicesrc"))
            {
                using var src = source.GetStaticPad("src");
                if (src is not null)
                {
                    NativeProbes.AddActivityProbe(src, PadProbeType.Buffer | PadProbeType.BufferList,
                        () => Volatile.Write(ref endpoint.LastInbound, Environment.TickCount64));
                    found++;
                }
            }
        }
        finally
        {
            foreach (var element in inner)
            {
                element.Dispose();
            }
        }
        return found > 0;
    }

    /// <summary>Streaming thread: hands the participant's incoming audio to the engine.</summary>
    private void OnIncomingPad(ParticipantMedia p, Endpoint endpoint, Pad pad)
    {
        lock (endpoint.Sync)
        {
            if (endpoint.Removed || endpoint.SourceAttached)
            {
                return;
            }
            endpoint.SourceAttached = true;
            NativeProbes.AddActivityProbe(pad, PadProbeType.Buffer, () => Volatile.Write(ref endpoint.LastInbound, Environment.TickCount64));
            _engine.AttachSource(p.Id, pad);
        }
        _log.LogInformation("Room {RoomId}: participant {ParticipantId} audio is arriving", RoomId, p.Id);
    }

    /// <summary>
    /// Worker: the engine takes the participant out of every mix while everything runs, then webrtcbin stops (which
    /// joins its threads, so no callback runs after), then the engine releases the participant's own elements.
    /// </summary>
    private void RemoveEndpoint(ParticipantMedia p)
    {
        if (p.Endpoint is not { } endpoint)
        {
            return;
        }
        lock (endpoint.Sync)
        {
            endpoint.Removed = true; // no source can be attached from here on
        }
        _viewers.EndpointRemoved(p.Id);
        if (endpoint.ListenerAttached || endpoint.SourceAttached)
        {
            _engine.Disconnect(p.Id);
        }
        endpoint.Rtc.Dispose();
        endpoint.Rtc.Element.SetState(State.Null);
        if (endpoint.ListenerAttached || endpoint.SourceAttached)
        {
            _engine.Release(p.Id);
        }
        _pipeline.Remove(endpoint.Rtc.Element);
        // We made this webrtcbin and it is stopped and out of the pipeline, so the wrapper may release it now
        // (GstSharp.Net's ownership rules) instead of when the collector gets to it. That matters on GStreamer 1.24:
        // its ICE agent and threads only go when webrtcbin is finalised (1.28 closes them on the way to NULL).
        endpoint.Rtc.Element.Dispose();
        p.Endpoint = null;
    }

    private static ParticipantState Map(WebRTCPeerConnectionState state) => state switch
    {
        WebRTCPeerConnectionState.Connected => ParticipantState.Connected,
        WebRTCPeerConnectionState.Failed => ParticipantState.Failed,
        WebRTCPeerConnectionState.Disconnected or WebRTCPeerConnectionState.Closed => ParticipantState.Disconnected,
        _ => ParticipantState.Connecting,
    };

    /// <summary>What the room knows about a participant's media. Mutated on the worker only.</summary>
    private sealed class ParticipantMedia(Guid id)
    {
        public Guid Id { get; } = id;
        public Endpoint? Endpoint { get; set; }
    }

    /// <summary>A participant's webrtcbin once they have offered.</summary>
    private sealed class Endpoint(WebRtcBin rtc)
    {
        public object Sync { get; } = new();
        public WebRtcBin Rtc { get; } = rtc;
        public bool ListenerAttached { get; set; }
        public bool SourceAttached { get; set; } // under Sync
        public bool Removed { get; set; } // under Sync
        public bool Connected { get; set; } // worker
        public bool Inactive { get; set; } // worker: reported failed by CheckInactivity
        public long LastInbound; // Environment.TickCount64 of the last thing received (audio, RTCP, data), or of connecting
        public bool TransportWatched; // worker: the probe on webrtcbin's ICE source is in place
    }
}
