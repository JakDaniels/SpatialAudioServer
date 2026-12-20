// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using Gst;
using Gst.GLib;
using SpatialAudioServer.Rooms;

namespace SpatialAudioServer.Media;

/// <summary>
/// Plays one audio source's file in a pipeline of its own, apart from the room's, so that a broken or slow one goes
/// silent and never holds the voices up. What it decodes goes through a named channel (GStreamer's inter plugin) to the
/// room's mixer input, which makes silence whenever there is nothing to take.
/// <code>
/// own pipeline:  filesrc → decodebin → mono or stereo, 48 kHz → queue → interaudiosink ~ channel
/// room:          channel ~ interaudiosrc → acousticmultimixer.sink_N        (<see cref="Engines.ISourceInputs"/>)
/// </code>
/// A loop is played as GStreamer segments: at the end of one, the next is asked for while the queue still plays, so
/// there is no gap.
/// </summary>
/// <remarks>One thread per source does everything to its pipeline; the other members only leave it a note.</remarks>
internal sealed class SourcePlayer : IDisposable
{
    /// <summary>What this needs of GStreamer. The server runs without them, and plays no sources.</summary>
    public static readonly IReadOnlyList<string> Elements = ["interaudiosrc", "interaudiosink", "filesrc", "decodebin"];

    /// <summary>GStreamer is loaded and has the <see cref="Elements"/> (<see cref="GstRuntime"/>).</summary>
    public static bool Available { get; set; }

    /// <summary>Decoded ahead: what is played while a loop goes back to the start.</summary>
    private static readonly TimeSpan Ahead = TimeSpan.FromMilliseconds(500);
    /// <summary>
    /// Handed over this long before it is due, so the mixer input does not run dry on a busy machine. (The sink's own
    /// render delay does nothing for that: it is added to the pipeline's latency and taken off again.)
    /// </summary>
    private static readonly TimeSpan Lead = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);
    private static readonly ClockTime Poll = ClockTime.FromMilliseconds(50);

    /// <summary>A source that has only just been added starts at its beginning, not where it would have reached.</summary>
    private static readonly TimeSpan JustStarted = TimeSpan.FromSeconds(2);

    /// <summary>Shorter files are not looped: going round would take more work than playing.</summary>
    private static readonly TimeSpan ShortestLoop = TimeSpan.FromMilliseconds(100);

    private readonly string _channel;
    private readonly string _folder;
    private readonly ILogger _log;
    private readonly Action<string, TimeSpan> _durationKnown;
    private readonly Action<int, AudioSourceStatus> _failed;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _changed = new();
    private volatile AudioSourceSnapshot _wanted;
    private volatile bool _stop;
    private volatile Status _status = new(AudioSourceStatus.Starting);

    private readonly string _caps;

    private Pipeline? _pipeline;
    private Bus? _bus;
    private TimeSpan _duration;
    private bool _atEnd; // the end was reached while waiting for something else
    private long? _endsAt; // Environment.TickCount64: the last of the file is in the queue

    public SourcePlayer(AudioSourceSnapshot source, string channel, string folder, Action<string, TimeSpan> durationKnown,
        Action<int, AudioSourceStatus> failed, ILogger log)
    {
        _wanted = source;
        Stereo = source.RightPosition is not null;
        _caps = Stereo ? Engines.AcousticEngine.StereoCaps : Engines.AcousticEngine.MonoCaps;
        _channel = channel;
        _folder = folder;
        _durationKnown = durationKnown;
        _failed = failed;
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = $"source-{Engines.MediaBlocks.ShortId(source.Id)}" };
        _thread.Start();
    }

    private sealed record Status(AudioSourceStatus Value);

    /// <summary>Hands over left and right (a mono file: the same in both); fixed, as the mixer inputs are made to match.</summary>
    public bool Stereo { get; }

    public AudioSourceStatus State => _status.Value;

    private static int _channels;

    /// <summary>
    /// A name for the channel between the two pipelines, for one player alone: a room that empties and fills again may
    /// start a source's next player before the last has closed, and closing empties the channel.
    /// </summary>
    public static string NewChannel(Guid sourceId) => $"sas-source-{sourceId:N}-{Interlocked.Increment(ref _channels)}";

    public void Update(AudioSourceSnapshot source)
    {
        _wanted = source;
        _changed.Set();
    }

    /// <summary>Does not wait: the thread stops the pipeline when it gets to it (<see cref="Join"/>).</summary>
    public void Dispose()
    {
        _stop = true;
        _changed.Set();
    }

    public void Join(TimeSpan timeout) => _thread.Join(timeout);

    private void Run()
    {
        int? jump = null;
        while (!_stop)
        {
            var wanted = _wanted;
            try
            {
                if (jump != wanted.Clock.Jump)
                {
                    jump = wanted.Clock.Jump;
                    Close();
                    _status = new(wanted.Playing ? AudioSourceStatus.Starting : AudioSourceStatus.Paused);
                }
                Follow(wanted);
                if (_pipeline is null)
                {
                    _changed.Wait();
                    _changed.Reset();
                }
                else
                {
                    HandleMessage();
                }
            }
            catch (Exception ex)
            {
                Fail(wanted, ex.Message);
            }
        }
        Close();
    }

    /// <summary>Opens, pauses or resumes as wanted; nothing once it has ended or failed (until the next jump).</summary>
    private void Follow(AudioSourceSnapshot wanted)
    {
        switch (_status.Value)
        {
            case AudioSourceStatus.Starting or AudioSourceStatus.Paused when wanted.Playing:
                if (_pipeline is null && !Open(wanted))
                {
                    return;
                }
                SetState(Gst.State.Playing);
                _status = new(AudioSourceStatus.Playing);
                break;
            case AudioSourceStatus.Playing when !wanted.Playing:
                SetState(Gst.State.Paused);
                _status = new(AudioSourceStatus.Paused);
                break;
            case AudioSourceStatus.Playing when _endsAt is { } end && Environment.TickCount64 >= end:
                Close();
                _status = new(AudioSourceStatus.Ended);
                break;
        }
    }

    /// <summary>Opens the file at the place it should have reached; false if it is not to be played.</summary>
    private bool Open(AudioSourceSnapshot source)
    {
        if (SourceFiles.Find(_folder, source.Url) is not { } path)
        {
            _log.LogWarning("Room {RoomId}: audio source {Name}: no file {Url} in {Folder}", source.RoomId, source.Name, source.Url, _folder);
            _failed(source.Clock.Jump, AudioSourceStatus.FileNotFound);
            _status = new(AudioSourceStatus.FileNotFound);
            return false;
        }
        if (!SourceFiles.IsAudio(path))
        {
            Fail(source, "it is not a WAV, Ogg, FLAC or MP3 file");
            return false;
        }
        _pipeline = (Pipeline)(Global.ParseLaunch(
            $"filesrc name=file ! decodebin ! audioconvert ! audioresample ! {_caps} ! " +
            $"queue max-size-buffers=0 max-size-bytes=0 max-size-time={(long)Ahead.TotalMilliseconds * 1_000_000} ! " +
            $"interaudiosink channel={_channel} ts-offset=-{(long)Lead.TotalMilliseconds * 1_000_000}") ?? throw new InvalidOperationException("no pipeline"));
        using (var file = _pipeline.GetByName("file"))
        {
            file!.SetProperty("location", path);
        }
        _bus = _pipeline.GetBus();
        SetState(Gst.State.Paused);
        if (!WaitUntilReady())
        {
            return false; // stopping
        }
        _duration = _pipeline.QueryDuration(Format.Time, out var ns) && ns > 0 ? TimeSpan.FromTicks(ns / 100) : TimeSpan.Zero;
        if (_duration > TimeSpan.Zero)
        {
            _durationKnown(source.Url, _duration);
        }
        var at = source.PositionAt(DateTimeOffset.UtcNow);
        if (at < JustStarted)
        {
            at = TimeSpan.Zero;
        }
        else if (source.Loop)
        {
            at = RoomManager.WithinLoop(at, _duration);
        }
        else if (_duration > TimeSpan.Zero && at >= _duration)
        {
            Close();
            _status = new(AudioSourceStatus.Ended); // while nobody was there
            return false;
        }
        _atEnd = false;
        Seek(at, SeekFlags.Flush | SeekFlags.Segment);
        return WaitUntilReady();
    }

    private void Seek(TimeSpan at, SeekFlags flags)
    {
        if (!_pipeline!.Seek(1.0, Format.Time, flags, SeekType.Set, at.Ticks * 100, SeekType.None, -1))
        {
            throw new InvalidOperationException("it cannot be played from a given place");
        }
    }

    /// <summary>Waits for the file to be opened, or for a seek to be done. False when told to stop meanwhile.</summary>
    private bool WaitUntilReady()
    {
        var deadline = Environment.TickCount64 + (long)OpenTimeout.TotalMilliseconds;
        while (!_stop)
        {
            // Asking for some messages throws the others away, and near the end of a file its end comes before it is ready.
            using var message = _bus!.TimedPopFiltered(Poll, MessageType.AsyncDone | MessageType.Error | MessageType.SegmentDone);
            if (message?.Type == MessageType.SegmentDone)
            {
                _atEnd = true;
                continue;
            }
            if (message?.Type == MessageType.Error)
            {
                throw new InvalidOperationException(message.ParseError().Item1.Message);
            }
            if (message is not null)
            {
                return true;
            }
            if (Environment.TickCount64 > deadline)
            {
                throw new InvalidOperationException("it could not be opened in time");
            }
        }
        return false;
    }

    private void HandleMessage()
    {
        if (_atEnd)
        {
            _atEnd = false;
            EndReached();
            return;
        }
        using var message = _bus!.TimedPopFiltered(Poll, MessageType.SegmentDone | MessageType.Eos | MessageType.Error | MessageType.Latency);
        switch (message?.Type)
        {
            case MessageType.Latency:
                _pipeline!.RecalculateLatency();
                break;
            case MessageType.Error:
                throw new InvalidOperationException(message.ParseError().Item1.Message);
            case MessageType.SegmentDone or MessageType.Eos:
                EndReached();
                break;
        }
    }

    /// <summary>All of the file is decoded, and the last of it is in the queue: round again, or let that play out.</summary>
    private void EndReached()
    {
        if (_wanted.Loop && (_duration == TimeSpan.Zero || _duration >= ShortestLoop))
        {
            Seek(TimeSpan.Zero, SeekFlags.Segment); // no flush: what is queued plays on
        }
        else
        {
            _endsAt = Environment.TickCount64 + (long)(Ahead + Lead).TotalMilliseconds + 200;
        }
    }

    private void SetState(Gst.State state)
    {
        if (_pipeline!.SetState(state) == StateChangeReturn.Failure)
        {
            using var message = _bus!.TimedPopFiltered(ClockTime.FromMilliseconds(0), MessageType.Error);
            throw new InvalidOperationException(message?.ParseError().Item1.Message ?? $"it would not go to {state}");
        }
    }

    private void Fail(AudioSourceSnapshot source, string why)
    {
        _log.LogWarning("Room {RoomId}: audio source {Name} ({Url}) cannot be played: {Why}", source.RoomId, source.Name, source.Url, why);
        Close();
        _failed(source.Clock.Jump, AudioSourceStatus.Failed);
        _status = new(AudioSourceStatus.Failed);
    }

    private void Close()
    {
        _endsAt = null;
        _atEnd = false;
        if (_pipeline is { } pipeline)
        {
            _pipeline = null;
            pipeline.SetState(Gst.State.Null);
            _bus?.Dispose();
            _bus = null;
            pipeline.Dispose();
        }
    }
}
