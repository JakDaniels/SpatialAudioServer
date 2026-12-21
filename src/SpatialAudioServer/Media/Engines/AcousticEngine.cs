// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Gst;
using SpatialAudioServer.Rooms;
using static SpatialAudioServer.Media.Engines.MediaBlocks;

namespace SpatialAudioServer.Media.Engines;

/// <summary>
/// The whole room's mix in one <c>acousticmultimixer</c> element (its own plugin and repository,
/// github.com/JakDaniels/acousticmultimixer): each participant has a slot N, their voice goes into its <c>sink_N</c>
/// and what they hear comes out of its <c>mix_N</c>, stereo, everyone else placed by distance and direction. Gains,
/// mutes, poses and a viewer's own mutes and volumes are the slot pad's properties; the element computes the
/// rendering itself with the same formulas as <see cref="Spatial.DistancePolicy"/>. One Opus encoder per listener.
/// <code>
/// room:      silence → acousticmultimixer.sink_0 (muted: keeps the live mixer running when nobody talks)
/// source:    webrtcbin → OpusDecoder → acousticmultimixer.sink_N
/// listener:  acousticmultimixer.mix_N → queue → OpusEncoder → webrtcbin
/// files:     interaudiosrc → acousticmultimixer.sink_N (numbers after the participants'; mix_N not used);
///            stereo: interaudiosrc → tee → audiomixmatrix (one side each) → a sink_N each
/// </code>
/// Available only when the plugin is installed (<see cref="MixEngines"/>).
/// </summary>
internal sealed class AcousticEngine : IMixEngine, ISourceInputs
{
    public const string Name = "acoustic";

    /// <summary>The GStreamer element this engine needs.</summary>
    public const string Element = "acousticmultimixer";

    internal const string MonoCaps = "audio/x-raw,format=F32LE,layout=interleaved,rate=48000,channels=1";

    internal const string StereoCaps = "audio/x-raw,format=F32LE,layout=interleaved,rate=48000,channels=2,channel-mask=(bitmask)0x3";

    private readonly MixEngineContext _context;
    private readonly ConcurrentDictionary<Guid, Member> _members = new();
    private readonly ConcurrentDictionary<Guid, LevelMeter> _levels = new();
    private readonly Element _mixer;
    private readonly Element _silence;
    private readonly Element _silenceCaps;
    private readonly Member?[] _slots; // [0] is the silence; under _slotLock
    private readonly Dictionary<Guid, SourceInput> _sources = []; // worker
    private readonly int _sourceSlots;
    private readonly Lock _slotLock = new();
    private readonly Lock _applyLock = new();
    private bool _updatePosted; // worker: an update is queued

    public AcousticEngine(MixEngineContext context)
    {
        _context = context;
        var id = context.RoomId.ToString("N")[..8];
        _slots = new Member?[context.MaxParticipants + 1];
        _sourceSlots = context.SpatialSettings is not null && RoomManager.PlaysSources(true, Name, context.Options.Sources)
            ? context.Options.Sources.MaxPerRoom * 2 // all may be stereo; a spare input costs nothing measurable
            : 0;
        _mixer = ElementFactory.MakeWithProperties(Element, new Dictionary<string, object?>
        {
            ["name"] = $"acoustic-{id}",
            ["max-participants"] = (uint)(_slots.Length + _sourceSlots),
        }) ?? throw new InvalidOperationException($"GStreamer element {Element} is missing.");
        _mixer.SetProperty("latency", (ulong)context.Options.MixerLatencyMs * 1_000_000);
        SetRoom(context.Acoustics);
        ApplyParameters(context.AcousticParameters);

        _silence = Silence($"silence-{id}");
        _silenceCaps = Make("capsfilter", $"silencecaps-{id}");
        using (var caps = Caps.FromString(MonoCaps))
        {
            _silenceCaps.SetProperty("caps", caps);
        }
        Add(context.Pipeline, _mixer, _silenceCaps, _silence);
        var silencePad = _mixer.RequestPadSimple("sink_0") ?? throw new InvalidOperationException("No mixer pad for the silence.");
        silencePad.SetProperty("mute", true);
        Link(_silenceCaps.GetStaticPad("src"), silencePad, "silence → mixer");
        Link(_silence.GetStaticPad("src"), _silenceCaps.GetStaticPad("sink"), "silence → caps");
        foreach (var element in new[] { _mixer, _silenceCaps, _silence })
        {
            element.SyncStateWithParent();
        }
    }

    private Pipeline Pipeline => _context.Pipeline;

    public int MixedPairs
    {
        get
        {
            var sources = _members.Values.Where(m => m.SourceLinked).Select(m => m.Id).ToList();
            var listeners = _members.Values.Where(m => m.Listener is { Linked: true }).Select(m => m.Id).ToList();
            return sources.Count * listeners.Count - sources.Intersect(listeners).Count();
        }
    }

    public IReadOnlyDictionary<string, long> Counters
    {
        get
        {
            lock (_slotLock)
            {
                return new Dictionary<string, long>
                {
                    ["slots"] = _slots.Length - 1,
                    ["slotsInUse"] = _slots.Skip(1).Count(m => m is not null),
                    ["encoders"] = _members.Values.Count(m => m.Listener is not null),
                };
            }
        }
    }

    public IReadOnlyDictionary<Guid, double> InputLevels => _levels.ToDictionary(l => l.Key, l => l.Value.Level);

    public void RoomUpdated(RoomSnapshot room)
    {
        SetRoom(room.Acoustics);
        ApplyParameters(room.AcousticParameters);
    }

    /// <summary>What each element property was last set to, so a change sets only what changed.</summary>
    private readonly Dictionary<string, string> _applied = new(StringComparer.Ordinal);
    private readonly HashSet<string> _missingWarned = new(StringComparer.Ordinal);

    /// <summary>
    /// The room's acoustic parameters onto the element: each set one, and for the rest the value that leaves the
    /// preset in charge or the room's distance curve. Properties a plugin from before them lacks are skipped (with a
    /// warning when the room sets them).
    /// </summary>
    private void ApplyParameters(JsonObject? parameters)
    {
        var curveChanged = false;
        foreach (var (property, value) in Spatial.AcousticParameters.ElementSettings(parameters, _context.SpatialSettings))
        {
            if (_applied.TryGetValue(property, out var was) && was == value)
            {
                continue;
            }
            if (!NativeGObject.HasProperty(_mixer.Handle, property))
            {
                if (parameters?.ContainsKey(Spatial.AcousticParameters.Find(property)!.Key) == true && _missingWarned.Add(property))
                {
                    _context.Log.LogWarning("Room {RoomId}: acoustic parameter {Property} needs a newer acousticmultimixer plugin",
                        _context.RoomId, property);
                }
                continue;
            }
            Global.UtilSetObjectArg(_mixer, property, value);
            _applied[property] = value;
            if (property is "reference-distance" or "max-range")
            {
                curveChanged = true;
            }
        }
        if (curveChanged)
        {
            ReapplySourceShapes(); // their ranges stretch the room's curve
        }
    }

    /// <summary>Worker: the room's acoustic values in effect (<see cref="Spatial.AcousticParameters.Values"/>).</summary>
    public JsonObject AcousticValues() => ReadValues(_mixer);

    private static JsonObject ReadValues(Element mixer) =>
        Spatial.AcousticParameters.Values(
            NativeGObject.HasProperty(mixer.Handle, "room-parameters") ? NativeGObject.ReadProperty(mixer.Handle, "room-parameters", int.MaxValue) : null,
            property => NativeGObject.SerializeProperty(mixer.Handle, property));

    /// <summary>
    /// What a room would sound like, for a room whose media is not running the acoustic engine: a throwaway element
    /// set up as the engine would, read and dropped. Null without the plugin.
    /// </summary>
    public static JsonObject? PreviewValues(string? acoustics, JsonObject? parameters, Spatial.SpatialOptions? curve)
    {
        if (ElementFactory.Find(Element) is null)
        {
            return null;
        }
        var mixer = ElementFactory.MakeWithProperties(Element, new Dictionary<string, object?> { ["max-participants"] = 1u });
        if (mixer is null)
        {
            return null;
        }
        try
        {
            if (NativeGObject.HasProperty(mixer.Handle, "room"))
            {
                Global.UtilSetObjectArg(mixer, "room", acoustics ?? Spatial.RoomAcoustics.Outdoor);
            }
            foreach (var (property, value) in Spatial.AcousticParameters.ElementSettings(parameters, curve))
            {
                if (NativeGObject.HasProperty(mixer.Handle, property))
                {
                    Global.UtilSetObjectArg(mixer, property, value);
                }
            }
            return ReadValues(mixer);
        }
        finally
        {
            mixer.Dispose();
        }
    }

    /// <summary>
    /// The element's <c>room</c> (its early reflections) from the room's acoustics; null is outdoor. A plugin from
    /// before rooms existed has no such property, and every room sounds outdoor.
    /// </summary>
    private void SetRoom(string? acoustics)
    {
        if (NativeGObject.HasProperty(_mixer.Handle, "room"))
        {
            Global.UtilSetObjectArg(_mixer, "room", acoustics ?? Spatial.RoomAcoustics.Outdoor);
        }
        else if (acoustics is not null)
        {
            _context.Log.LogWarning("Room {RoomId}: acoustics {Acoustics} needs a newer acousticmultimixer plugin; it sounds outdoor",
                _context.RoomId, acoustics);
        }
    }

    public void ParticipantAdded(ParticipantSnapshot participant) => _members.TryAdd(participant.Id, new Member(participant));

    public void ParticipantUpdated(ParticipantSnapshot participant)
    {
        if (!_members.TryGetValue(participant.Id, out var member))
        {
            return;
        }
        member.Snapshot = participant;
        // Poses arrive often (each viewer up to 10/s, the simulator for everyone at once): one update per burst.
        if (!_updatePosted)
        {
            _updatePosted = true;
            _context.Worker.Post(() =>
            {
                _updatePosted = false;
                ApplyAll();
            });
        }
    }

    public void ParticipantRemoved(Guid participantId) => _members.TryRemove(participantId, out _);

    public void AttachListener(Guid participantId, int payloadType, Pad rtcSink)
    {
        var member = _members[participantId];
        var id = ShortId(participantId);
        var queue = Make("queue", $"q-{id}");
        queue.SetProperty("max-size-buffers", 0u);
        queue.SetProperty("max-size-bytes", 0u);
        queue.SetProperty("max-size-time", (ulong)_context.Options.ChainQueueMs * 1_000_000);
        Global.UtilSetObjectArg(queue, "leaky", "downstream");
        var listener = new ListenerPart(queue, OpusEncoder($"egress-{id}", payloadType, _context.Options));
        member.Listener = listener;
        try
        {
            var slot = TakeSlot(member);
            Add(Pipeline, queue, listener.Encoder);
            Link(queue.GetStaticPad("src"), listener.Encoder.GetStaticPad("sink"), "queue → encoder");
            Link(listener.Encoder.GetStaticPad("src"), rtcSink, "encoder → webrtcbin");
            listener.Encoder.SyncStateWithParent();
            queue.SyncStateWithParent();
            // Linking the output is what makes the mixer mix it.
            Link(slot.MixPad, queue.GetStaticPad("sink"), "mixer → listener");
            listener.Linked = true;
        }
        catch
        {
            Disconnect(participantId);
            Release(participantId);
            throw;
        }
    }

    public void AttachSource(Guid participantId, Pad rtpSource)
    {
        // Streaming thread: link synchronously (webrtcbin pushes as soon as this returns).
        if (!_members.TryGetValue(participantId, out var member))
        {
            return;
        }
        var id = ShortId(participantId);
        var decoder = OpusDecoder($"ingress-{id}");
        Add(Pipeline, decoder);
        var meter = _levels[participantId] = new LevelMeter();
        var src = decoder.GetStaticPad("src");
        AddLevelProbe(src, rms => meter.Add(rms));
        member.Source = decoder;
        var slot = TakeSlot(member);
        Link(src, slot.SinkPad, "source → mixer");
        member.SourceLinked = true;
        decoder.SyncStateWithParent();
        Link(rtpSource, decoder.GetStaticPad("sink"), "webrtcbin → source");
    }

    public void Disconnect(Guid participantId)
    {
        if (!_members.TryGetValue(participantId, out var member) || member.Slot is not { } slot)
        {
            return;
        }
        if (member.Listener is { Linked: true } listener)
        {
            if (listener.Queue.GetStaticPad("sink") is { } queueSink)
            {
                UnlinkWhenIdle(slot.MixPad, queueSink, _context.Log, $"{slot.MixPad.Name} → {listener.Queue.Name}");
            }
            listener.Linked = false;
        }
        if (member.Source is { } source && source.GetStaticPad("src") is { } pad && pad.IsLinked())
        {
            UnlinkWhenIdle(pad, slot.SinkPad, _context.Log, $"{source.Name} → {slot.SinkPad.Name}");
        }
        member.SourceLinked = false;
    }

    public void Release(Guid participantId)
    {
        if (!_members.TryGetValue(participantId, out var member))
        {
            return;
        }
        if (member.Listener is { } listener)
        {
            Remove(Pipeline, [listener.Queue, listener.Encoder]);
            member.Listener = null;
        }
        if (member.Source is { } source)
        {
            Remove(Pipeline, [source]);
            member.Source = null;
            _levels.TryRemove(participantId, out _);
        }
        FreeSlot(member);
    }

    public void Dispose()
    {
        foreach (var id in _members.Keys.ToList())
        {
            Disconnect(id);
            Release(id);
        }
        _members.Clear();
        foreach (var id in _sources.Keys.ToList())
        {
            RemoveSource(id);
        }
        Remove(Pipeline, [_silence, _silenceCaps, _mixer]);
    }

    public void AddSource(AudioSourceSnapshot source, string channelName)
    {
        var stereo = source.RightPosition is not null;
        var free = Enumerable.Range(_slots.Length, _sourceSlots).Except(_sources.Values.SelectMany(s => s.Outputs).Select(o => o.Number))
            .Take(stereo ? 2 : 1).ToList();
        if (free.Count < (stereo ? 2 : 1))
        {
            _context.Log.LogWarning("Room {RoomId}: no mixer input left for audio source {Name}", _context.RoomId, source.Name);
            return;
        }
        var id = ShortId(source.Id);
        var channel = Make("interaudiosrc", $"source-{id}");
        channel.SetProperty("channel", channelName);
        channel.SetProperty("latency-time", SourceLatency);
        channel.SetProperty("period-time", SourcePeriod);
        var capsfilter = Make("capsfilter", $"sourcecaps-{id}");
        using (var caps = Caps.FromString(stereo ? StereoCaps : MonoCaps))
        {
            capsfilter.SetProperty("caps", caps);
        }
        var input = _sources[source.Id] = new SourceInput(channel, capsfilter, free.Select(n => new SourceOutput(n,
            _mixer.RequestPadSimple($"sink_{n}") ?? throw new InvalidOperationException($"No mixer pad sink_{n}."))).ToList());
        UpdateSource(source); // its place before its audio
        if (!stereo)
        {
            Add(Pipeline, capsfilter, channel);
            Link(capsfilter.GetStaticPad("src"), input.Outputs[0].SinkPad, "audio source → mixer");
        }
        else
        {
            // One stream until here, so that left and right cannot drift apart.
            var tee = Make("tee", $"sourcetee-{id}");
            var sides = new[] { "left", "right" }.Select((side, i) =>
            {
                var matrix = Make("audiomixmatrix", $"source{side}-{id}");
                matrix.SetProperty("in-channels", 2u);
                matrix.SetProperty("out-channels", 1u);
                Global.UtilSetObjectArg(matrix, "matrix", i == 0 ? "<<(double)1, (double)0>>" : "<<(double)0, (double)1>>");
                return matrix;
            }).ToList();
            input.Splitter.AddRange([tee, .. sides]);
            Add(Pipeline, [.. sides, tee, capsfilter, channel]);
            Link(capsfilter.GetStaticPad("src"), tee.GetStaticPad("sink"), "audio source → tee");
            for (var i = 0; i < 2; i++)
            {
                Link(sides[i].GetStaticPad("src"), input.Outputs[i].SinkPad, "audio source → mixer");
                Link(tee.RequestPadSimple("src_%u"), sides[i].GetStaticPad("sink"), "tee → side");
            }
            foreach (var element in input.Splitter.AsEnumerable().Reverse())
            {
                element.SyncStateWithParent();
            }
        }
        Link(channel.GetStaticPad("src"), capsfilter.GetStaticPad("sink"), "audio source → caps");
        capsfilter.SyncStateWithParent();
        channel.SyncStateWithParent();
    }

    public void UpdateSource(AudioSourceSnapshot source)
    {
        if (!_sources.TryGetValue(source.Id, out var input))
        {
            return;
        }
        for (var i = 0; i < input.Outputs.Count; i++)
        {
            var output = input.Outputs[i];
            var wanted = new PadSettings(source.Volume, false, i == 0 ? source.Position : source.RightPosition ?? source.Position, null, "trims");
            Apply(output.SinkPad, output.Applied, wanted);
            output.Applied = wanted;
        }
        input.Snapshot = source;
        ApplyShape(input, source);
    }

    /// <summary>
    /// A source's facing, cone, range and silence gate (off: music needs its quiet passages) onto its inputs, where
    /// the plugin has them (0.5.0, acousticmultimixer#12); with an older one it is heard the same all round, with the
    /// room's range, and a warning says so once if it was asked for more.
    /// </summary>
    private void ApplyShape(SourceInput input, AudioSourceSnapshot source)
    {
        if (input.Outputs.Count == 0)
        {
            return;
        }
        _sourceShapes ??= NativeGObject.HasProperty(input.Outputs[0].SinkPad.Handle, "cone-inner");
        if (_sourceShapes != true)
        {
            if ((source.Shape != SourceShapes.Everywhere || source.Range is not null) && _shapeWarned.Add(source.Id))
            {
                _context.Log.LogWarning("Room {RoomId}: audio source {Name}'s shape and range need acousticmultimixer 0.5.0 or later: " +
                    "it is heard the same all round, with the room's range", _context.RoomId, source.Name);
            }
            return;
        }
        var cone = SourceShapes.ConeOf(source);
        var d = source.Direction ?? new Vec3(1, 0, 0);
        var yaw = Math.Atan2(d.Y, d.X) * 180 / Math.PI;
        var pitch = Math.Atan2(d.Z, Math.Sqrt(d.X * d.X + d.Y * d.Y)) * 180 / Math.PI;
        double reference = -1, maxRange = -1; // the room's
        if (source.Range is { } range && RoomCurve() is var (roomReference, roomMax) && roomMax > 0)
        {
            // The room's curve stretched: reference and range scaled together keep its shape.
            reference = roomReference * range / roomMax;
            maxRange = range;
        }
        for (var i = 0; i < input.Outputs.Count; i++)
        {
            // Stereo toe-in: the left side (to the left of the way it faces) turns right, towards the middle; the right turns left.
            var output = input.Outputs[i];
            var turn = input.Outputs.Count == 2 ? (i == 0 ? -source.ToeIn : source.ToeIn) : 0;
            var wanted = new ShapeSettings(yaw + turn, pitch, cone, reference, maxRange);
            if (output.Shape == wanted)
            {
                continue;
            }
            var pad = output.SinkPad;
            if (output.Shape is null)
            {
                pad.SetProperty("silence-threshold", -150.0);
            }
            pad.SetProperty("yaw", wanted.Yaw);
            pad.SetProperty("pitch", pitch);
            pad.SetProperty("cone-inner", cone.Inner);
            pad.SetProperty("cone-outer", cone.Outer);
            pad.SetProperty("cone-outer-gain", cone.OuterGain);
            pad.SetProperty("cone-outer-cutoff", cone.OuterCutoff);
            pad.SetProperty("reference-distance", reference);
            pad.SetProperty("max-range", maxRange);
            output.Shape = wanted;
        }
    }

    private void ReapplySourceShapes()
    {
        foreach (var input in _sources.Values)
        {
            if (input.Snapshot is { Range: not null } source)
            {
                ApplyShape(input, source);
            }
        }
    }

    /// <summary>The room's reference distance and range in effect on the mixer.</summary>
    private (double Reference, double MaxRange) RoomCurve()
    {
        static double Read(Element mixer, string property, double fallback) =>
            double.TryParse(NativeGObject.SerializeProperty(mixer.Handle, property), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;
        return (Read(_mixer, "reference-distance", 2), Read(_mixer, "max-range", 60));
    }

    private bool? _sourceShapes;
    private readonly HashSet<Guid> _shapeWarned = [];

    private sealed record ShapeSettings(double Yaw, double Pitch, SourceCone Cone, double Reference, double MaxRange);

    public void RemoveSource(Guid sourceId)
    {
        if (!_sources.Remove(sourceId, out var input))
        {
            return;
        }
        // It makes the audio, so it is stopped before anything is unlinked: one that finds nothing linked reports an error.
        input.Channel.SetState(State.Null);
        Remove(Pipeline, [input.Channel, input.Caps, .. input.Splitter]);
        foreach (var output in input.Outputs)
        {
            _mixer.ReleaseRequestPad(output.SinkPad);
        }
    }

    /// <summary>What a source's input adds to the room's latency query: less than the clients' jitter buffers, so voices wait no longer for it.</summary>
    private const ulong SourceLatency = 40_000_000;
    private const ulong SourcePeriod = 20_000_000;

    /// <param name="outputs">One for a mono source; left and right for a stereo one.</param>
    private sealed class SourceInput(Element channel, Element caps, List<SourceOutput> outputs)
    {
        public Element Channel { get; } = channel;
        public Element Caps { get; } = caps;
        /// <summary>What takes a stereo source apart.</summary>
        public List<Element> Splitter { get; } = [];
        public List<SourceOutput> Outputs { get; } = outputs;
        /// <summary>What it was last set to.</summary>
        public AudioSourceSnapshot? Snapshot { get; set; }
    }

    private sealed class SourceOutput(int number, Pad sinkPad)
    {
        public int Number { get; } = number;
        public Pad SinkPad { get; } = sinkPad;
        public PadSettings? Applied { get; set; }
        public ShapeSettings? Shape { get; set; }
    }

    /// <summary>The participant's slot, taking a free one (and its pads) on first use.</summary>
    private Slot TakeSlot(Member member)
    {
        lock (_slotLock)
        {
            if (member.Slot is { } existing)
            {
                return existing;
            }
            var n = Array.FindIndex(_slots, 1, m => m is null);
            if (n < 0)
            {
                throw new InvalidOperationException($"Room {_context.RoomId}: no free mixer slot for {member.Id}.");
            }
            var sink = _mixer.RequestPadSimple($"sink_{n}") ?? throw new InvalidOperationException($"No mixer pad sink_{n}.");
            var mix = _mixer.GetStaticPad($"mix_{n}") ?? throw new InvalidOperationException($"No mixer pad mix_{n}.");
            _slots[n] = member;
            member.Slot = new Slot(n, sink, mix);
        }
        // Its settings before its audio, and its number in everyone's trims.
        ApplyAll();
        return member.Slot;
    }

    private void FreeSlot(Member member)
    {
        lock (_applyLock) // the same order as ApplyAll
        {
            lock (_slotLock)
            {
                if (member.Slot is not { } slot)
                {
                    return;
                }
                _mixer.ReleaseRequestPad(slot.SinkPad); // also removes mix_N and the number from everyone's trims
                _slots[slot.Number] = null;
                member.Slot = null;
                member.Applied = null;
            }
        }
    }

    /// <summary>Any thread: brings every slot pad's properties up to date with the participants' snapshots.</summary>
    private void ApplyAll()
    {
        lock (_applyLock)
        {
            List<Member> placed;
            lock (_slotLock)
            {
                placed = _slots.Skip(1).OfType<Member>().ToList();
            }
            foreach (var member in placed)
            {
                if (member.Slot is { } slot)
                {
                    var wanted = Wanted(member, placed);
                    Apply(slot.SinkPad, member.Applied, wanted);
                    member.Applied = wanted;
                }
            }
        }
    }

    /// <summary>What the participant's pad properties should be.</summary>
    private PadSettings Wanted(Member member, List<Member> placed)
    {
        var p = member.Snapshot;

        // A viewer's own mute list and volumes (SLData), by the other participants' slots.
        var trims = new StringBuilder("trims");
        if (p.Peers is { Count: > 0 } peers)
        {
            foreach (var other in placed.Where(o => o != member && o.Slot is not null).OrderBy(o => o.Slot!.Number))
            {
                if (peers.TryGetValue(other.Snapshot.ViewerKey, out var peer))
                {
                    var gain = peer.Muted ? 0 : peer.Gain;
                    if (gain != 1)
                    {
                        trims.Append(CultureInfo.InvariantCulture, $",sink_{other.Slot!.Number}=(double){gain:R}");
                    }
                }
            }
        }

        var settings = new PadSettings(p.Gain, p.Muted, null, null, Trims: trims.ToString());
        if (_context.SpatialSettings is not { } spatial)
        {
            return settings; // not spatial: everyone centred
        }
        var pose = Spatial.EffectivePose.Of(p, spatial);
        return settings with
        {
            Speaker = pose.Speaker,
            Listener = pose.Listener is { } at ? new ListenerPose(at, Euler(pose.ListenerOrientation)) : null,
        };
    }

    /// <summary>Sets the properties that differ from what was last set (everything, the first time).</summary>
    private static void Apply(Pad pad, PadSettings? was, PadSettings now)
    {
        if (was?.Gain != now.Gain)
        {
            pad.SetProperty("gain", now.Gain);
        }
        if (was?.Muted != now.Muted)
        {
            pad.SetProperty("mute", now.Muted);
        }
        if (was is null || was.Speaker != now.Speaker)
        {
            if (now.Speaker is { } s)
            {
                pad.SetProperty("x", s.X); // each also sets "positioned"
                pad.SetProperty("y", s.Y);
                pad.SetProperty("z", s.Z);
            }
            else
            {
                pad.SetProperty("positioned", false);
            }
        }
        if (was is null || was.Listener != now.Listener)
        {
            if (now.Listener is { } l)
            {
                pad.SetProperty("listener-x", l.Position.X); // each also sets "listener-separate"
                pad.SetProperty("listener-y", l.Position.Y);
                pad.SetProperty("listener-z", l.Position.Z);
                pad.SetProperty("listener-yaw", l.Yaw);
                pad.SetProperty("listener-pitch", l.Pitch);
                pad.SetProperty("listener-roll", l.Roll);
            }
            else
            {
                pad.SetProperty("listener-separate", false);
            }
        }
        if (was?.Trims != now.Trims)
        {
            Global.UtilSetObjectArg(pad, "trims", now.Trims);
        }
    }

    /// <summary>
    /// A quaternion as the element's yaw, pitch and roll in degrees (its rotation Rz(yaw) · Ry(−pitch) · Rx(roll);
    /// acousticmultimixer's PLAN.md section 3). No orientation: facing +x.
    /// </summary>
    internal static (double Yaw, double Pitch, double Roll) Euler(Quat? q)
    {
        if (q is null)
        {
            return (0, 0, 0);
        }
        var norm = Math.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W);
        if (norm < 1e-9)
        {
            return (0, 0, 0);
        }
        double x = q.X / norm, y = q.Y / norm, z = q.Z / norm, w = q.W / norm;
        var yaw = Math.Atan2(2 * (w * z + x * y), 1 - 2 * (y * y + z * z));
        var pitch = -Math.Asin(Math.Clamp(2 * (w * y - z * x), -1, 1));
        var roll = Math.Atan2(2 * (w * x + y * z), 1 - 2 * (x * x + y * y));
        const double degrees = 180 / Math.PI;
        return (yaw * degrees, pitch * degrees, roll * degrees);
    }

    private sealed record ListenerPose(Vec3 Position, double Yaw, double Pitch, double Roll)
    {
        public ListenerPose(Vec3 position, (double Yaw, double Pitch, double Roll) angles)
            : this(position, angles.Yaw, angles.Pitch, angles.Roll)
        {
        }
    }

    /// <param name="Speaker">Where the voice is (null: heard centred at full volume).</param>
    /// <param name="Listener">Where they hear from (null: everyone centred).</param>
    /// <param name="Trims">This listener's own gains for others, as the element's structure.</param>
    private sealed record PadSettings(double Gain, bool Muted, Vec3? Speaker, ListenerPose? Listener, string Trims);

    private sealed record Slot(int Number, Pad SinkPad, Pad MixPad);

    private sealed class Member(ParticipantSnapshot snapshot)
    {
        public Guid Id { get; } = snapshot.Id;

        public ParticipantSnapshot Snapshot
        {
            get => Volatile.Read(ref _snapshot);
            set => Volatile.Write(ref _snapshot, value);
        }

        private ParticipantSnapshot _snapshot = snapshot;

        /// <summary>Set under the slot lock; read anywhere.</summary>
        public Slot? Slot
        {
            get => Volatile.Read(ref _slot);
            set => Volatile.Write(ref _slot, value);
        }

        private Slot? _slot;

        /// <summary>What was last set on the slot pad; under the apply lock.</summary>
        public PadSettings? Applied { get; set; }

        public ListenerPart? Listener { get; set; }

        /// <summary>The decoder feeding the slot (set on the streaming thread).</summary>
        public Element? Source
        {
            get => Volatile.Read(ref _source);
            set => Volatile.Write(ref _source, value);
        }

        private Element? _source;

        /// <summary>The decoder is linked into the slot (between AttachSource and Disconnect).</summary>
        public bool SourceLinked
        {
            get => Volatile.Read(ref _sourceLinked);
            set => Volatile.Write(ref _sourceLinked, value);
        }

        private bool _sourceLinked;
    }

    private sealed class ListenerPart(Element queue, Bin encoder)
    {
        public Element Queue { get; } = queue;
        public Bin Encoder { get; } = encoder;
        public bool Linked { get; set; }
    }
}
