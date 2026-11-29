// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using Gst;
using Gst.GLib;

namespace SpatialAudioServer.LoadTest;

/// <summary>
/// An audio file decoded once to 48 kHz mono S16LE in memory, for fake clients to loop instead of a tone.
/// Several clients share one clip, each starting at its own offset so they don't speak in unison.
/// </summary>
/// <summary>How speaking bots' lines are arranged.</summary>
public enum SpeechMode
{
    /// <summary>Each bot repeats its line on its own, a random pause (<see cref="PauseRange"/>, <c>--pause</c>) after
    /// each: a room of people chattering.</summary>
    Chatter,

    /// <summary>One after another, in a fixed cycle (<c>--in-turn</c>).</summary>
    InTurn,

    /// <summary>All at once, in a fixed cycle (<c>voices-together</c>, <c>flite-together</c>).</summary>
    Together,
}

/// <summary>
/// The pause after a chattering bot's line: a random length from <see cref="Min"/> to <see cref="Max"/>
/// (<c>--pause MIN-MAX</c>, or one value for a fixed pause).
/// </summary>
public sealed record PauseRange(TimeSpan Min, TimeSpan Max)
{
    /// <summary>
    /// 2-30 s: with 28 bots saying their position (about 6.5 s a line) about 8 talk at once, so the silence gate has
    /// quiet voices to skip (0.4-10 s had about 16 talking, and most of the rest still in their hold or room tail).
    /// </summary>
    public static readonly PauseRange Default = new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30));

    /// <summary>"MIN-MAX" or "SECONDS" (seconds, 0 to 3600).</summary>
    public static PauseRange Parse(string text)
    {
        var parts = text.Split('-', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 2
            || !parts.All(p => double.TryParse(p, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)
                && v is >= 0 and <= 3600))
        {
            throw new ArgumentException($"--pause needs MIN-MAX or SECONDS, 0 to 3600 s (not \"{text}\").");
        }
        var values = parts.Select(p => double.Parse(p, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var (min, max) = (values[0], values[^1]);
        return min <= max
            ? new PauseRange(TimeSpan.FromSeconds(min), TimeSpan.FromSeconds(max))
            : throw new ArgumentException($"--pause: the shortest pause ({min} s) is longer than the longest ({max} s).");
    }

    public override string ToString() => Min == Max
        ? $"{Min.TotalSeconds:0.#} s"
        : $"{Min.TotalSeconds:0.#}-{Max.TotalSeconds:0.#} s";
}

public sealed class AudioClip
{
    public const int Rate = 48000;
    public const string Caps = "audio/x-raw,format=S16LE,rate=48000,channels=1,layout=interleaved";

    private AudioClip(string path, byte[] pcm, PauseRange? pause = null)
    {
        Path = path;
        Pcm = pcm;
        Pause = pause;
    }

    /// <summary>
    /// Null: the clip loops seamlessly. Otherwise it is said once, then a random pause in this range, and again; it
    /// starts after a random wait of up to the longest pause, so chattering bots do not all begin together.
    /// </summary>
    public PauseRange? Pause { get; }

    public string Path { get; }

    /// <summary>Mono S16LE samples at 48 kHz.</summary>
    public byte[] Pcm { get; }

    public TimeSpan Length => TimeSpan.FromSeconds(Pcm.Length / 2.0 / Rate);

    /// <summary>Decodes any file GStreamer can play (WAV, OGG/Opus, FLAC, MP3, …) via a temporary raw file.</summary>
    public static AudioClip Load(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            throw new FileNotFoundException($"Audio file not found: {full}", full);
        }
        var raw = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sas-clip-{Guid.NewGuid():N}.raw");
        try
        {
            using var pipeline = (Pipeline)Global.ParseLaunch(
                $"filesrc location=\"{Escape(full)}\" ! decodebin ! audioconvert ! audioresample ! {Caps} ! " +
                $"filesink location=\"{Escape(raw)}\"");
            pipeline.SetState(State.Playing);
            using var bus = pipeline.GetBus();
            using var message = bus.TimedPopFiltered(ClockTime.FromSeconds(120), MessageType.Eos | MessageType.Error);
            pipeline.SetState(State.Null);
            if (message is null)
            {
                throw new InvalidOperationException($"Decoding {full} timed out.");
            }
            if (message.Type == MessageType.Error)
            {
                (GException error, string? debug) = message.ParseError();
                throw new InvalidOperationException($"Cannot decode {full}: {error.Message} ({debug})");
            }
            var pcm = File.ReadAllBytes(raw);
            if (pcm.Length < Rate * 2 / 10)
            {
                throw new InvalidOperationException($"{full} decoded to less than 100 ms of audio.");
            }
            return new AudioClip(full, pcm[..(pcm.Length & ~1)]);
        }
        finally
        {
            File.Delete(raw);
        }
    }

    /// <summary>
    /// Synthesised speech, no file needed: one clip per phrase, spoken by flite (<see cref="FliteSpeech"/>) in
    /// rotating voices. Every clip is one cycle long. Taking turns, each phrase sits in its own slot of the cycle (so
    /// clients given clips 0, 1, 2… speak one after another, like a conversation); <paramref name="together"/>, they
    /// all start at once. A pause follows each phrase.
    /// </summary>
    public static IReadOnlyList<AudioClip> Speech(IReadOnlyList<string> phrases, SpeechMode mode = SpeechMode.InTurn,
        PauseRange? pause = null, int firstVoice = 0)
    {
        if (phrases.Count == 0)
        {
            throw new ArgumentException("No phrases to speak.", nameof(phrases));
        }
        var spoken = phrases.Select((text, i) => FliteSpeech.Say(text, FliteSpeech.Voices[(firstVoice + i) % FliteSpeech.Voices.Length])).ToList();
        return Arrange(spoken, phrases.Select(p => $"\"{p}\"").ToList(), mode, pause);
    }

    /// <summary>
    /// One clip per spoken line (48 kHz mono samples), every clip one cycle long. Taking turns, each line sits in its
    /// own slot of the cycle, so clients given clips 0, 1, 2… speak one after another; together, they all start at
    /// once. A pause follows each line. Chattering, each clip is just its line, with random pauses (<paramref name="pause"/>,
    /// by default <see cref="PauseRange.Default"/>).
    /// </summary>
    public static IReadOnlyList<AudioClip> Arrange(IReadOnlyList<short[]> spoken, IReadOnlyList<string> labels,
        SpeechMode mode = SpeechMode.InTurn, PauseRange? pause = null)
    {
        if (spoken.Count == 0)
        {
            throw new ArgumentException("Nothing to speak.", nameof(spoken));
        }
        if (mode == SpeechMode.Chatter)
        {
            return spoken.Select((s, i) =>
            {
                var pcm = new byte[s.Length * 2];
                s.AsSpan().CopyTo(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(pcm.AsSpan()));
                return new AudioClip(labels[i], pcm, pause ?? PauseRange.Default);
            }).ToList();
        }
        var together = mode == SpeechMode.Together;
        var gap = Rate * 4 / 10; // 0.4 s after each line
        var cycle = together ? spoken.Max(s => s.Length) + gap : spoken.Sum(s => s.Length + gap);
        var clips = new List<AudioClip>();
        var offset = 0;
        for (var i = 0; i < spoken.Count; i++)
        {
            var pcm = new byte[cycle * 2];
            spoken[i].AsSpan().CopyTo(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(pcm.AsSpan()).Slice(offset));
            clips.Add(new AudioClip(labels[i], pcm));
            if (!together)
            {
                offset += spoken[i].Length + gap;
            }
        }
        return clips;
    }

    /// <summary>
    /// Steady noise, which covers the whole spectrum (unlike a voice), so filtering by distance and direction is easy
    /// to hear: white (equal power per hertz: bright, hissy) or <paramref name="pink"/> (equal power per octave:
    /// fuller, closer to how speech and music spread). 10 s, looped; −20 dBFS RMS, about a voice's level.
    /// </summary>
    public static AudioClip Noise(bool pink, int seed = 1)
    {
        var random = new Random(seed);
        var samples = new double[Rate * 10];
        double b0 = 0, b1 = 0, b2 = 0, b3 = 0, b4 = 0, b5 = 0, b6 = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            // Gaussian white noise (Box-Muller).
            var white = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
            if (!pink)
            {
                samples[i] = white;
                continue;
            }
            // Paul Kellet's pink filter: −3 dB per octave, within 0.05 dB from 9 Hz to the top at 48 kHz.
            b0 = 0.99886 * b0 + white * 0.0555179;
            b1 = 0.99332 * b1 + white * 0.0750759;
            b2 = 0.96900 * b2 + white * 0.1538520;
            b3 = 0.86650 * b3 + white * 0.3104856;
            b4 = 0.55000 * b4 + white * 0.5329522;
            b5 = -0.7616 * b5 - white * 0.0168980;
            samples[i] = b0 + b1 + b2 + b3 + b4 + b5 + b6 + white * 0.5362;
            b6 = white * 0.115926;
        }
        var rms = Math.Sqrt(samples.Average(s => s * s));
        var scale = 0.1 / rms * short.MaxValue; // −20 dBFS
        var pcm = new byte[samples.Length * 2];
        var output = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(pcm.AsSpan());
        for (var i = 0; i < samples.Length; i++)
        {
            output[i] = (short)Math.Clamp(Math.Round(samples[i] * scale), short.MinValue, short.MaxValue);
        }
        return new AudioClip(pink ? "pink noise" : "white noise", pcm);
    }

    private static string Escape(string path) => path.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
