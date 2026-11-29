// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;
using System.Text.Json;

namespace SpatialAudioServer.LoadTest;

/// <summary>
/// The speaking bots' pre-rendered voices (<c>scripts/loadtest-linux-x64/voices</c>, made with
/// <c>scripts/render-voices.py</c>): per voice, greeting clips ("Hello, I am, Bot 3"), "at position", the digits (each
/// both as "three," and "three.") and "minus". A bot's line is its voice's clips joined ("Hello, I am, Bot 3 at
/// position three three. two five six. one zero zero."), so no speech engine is needed where the load tool runs, on Linux or Windows. Bot N speaks in voice (N − 1) mod the number of voices.
/// </summary>
public sealed class BotVoices
{
    private const string Manifest = "voices.json";
    private const int Format = 2;
    private static readonly int Pause = AudioClip.Rate * 3 / 10; // 0.3 s between the coordinates
    private static readonly int Gap = AudioClip.Rate / 10; // 0.1 s after the greeting and "at position"
    private static readonly int WordGap = AudioClip.Rate / 20; // 50 ms between the digits of a number
    private const short Quiet = 300; // about −40 dBFS: what is trimmed off a clip's ends

    private readonly string _directory;
    private readonly Dictionary<string, short[]> _decoded = [];

    private BotVoices(string directory, ManifestFile manifest)
    {
        _directory = directory;
        Voices = manifest.Voices.Select(v => v.Id).ToList();
        Names = manifest.Names;
    }

    public string Directory => _directory;

    public IReadOnlyList<string> Voices { get; }

    /// <summary>Name clips exist for bots 1 to this.</summary>
    public int Names { get; }

    /// <summary>
    /// The voices in <paramref name="directory"/>, or else the first found of: <c>voices</c> next to the load tool, then
    /// <c>scripts/loadtest-linux-x64/voices</c> above the load tool or the current directory (running from the repo).
    /// </summary>
    public static BotVoices Load(string? directory = null)
    {
        var found = directory is not null
            ? Path.GetFullPath(directory)
            : Candidates().FirstOrDefault(d => File.Exists(Path.Combine(d, Manifest)))
              ?? throw new FileNotFoundException(
                  "No bot voices found: expected voices/voices.json next to the load tool or scripts/loadtest-linux-x64/voices " +
                  "in the repository (or give --voices DIR).");
        var manifest = JsonSerializer.Deserialize<ManifestFile>(File.ReadAllText(Path.Combine(found, Manifest)),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new InvalidDataException($"Empty {Manifest} in {found}.");
        if (manifest.Format != Format || manifest.Voices.Count == 0)
        {
            throw new InvalidDataException($"{Path.Combine(found, Manifest)}: unsupported format {manifest.Format} or no voices.");
        }
        return new BotVoices(found, manifest);
    }

    /// <summary>
    /// Bot <paramref name="index"/>'s line (48 kHz mono samples): its greeting, and its region-local position when
    /// <paramref name="at"/> is given (see <see cref="SpokenPosition"/>).
    /// </summary>
    public short[] Line(int index, (int X, int Y, int Z)? at)
    {
        var number = index + 1;
        if (number > Names)
        {
            throw new ArgumentOutOfRangeException(nameof(index), $"The voices have greetings for {Names} bots only.");
        }
        var voice = Voices[index % Voices.Count];
        var parts = new List<(short[] Clip, int GapAfter)> { (Clip(voice, $"hello-{number:00}"), Gap) };
        if (at is { } p)
        {
            parts.Add((Clip(voice, "at-position"), Gap));
            foreach (var value in new[] { p.X, p.Y, p.Z })
            {
                foreach (var word in SpokenPosition.Words(value))
                {
                    parts.Add((Clip(voice, $"num-{word}"), WordGap));
                }
                parts[^1] = (parts[^1].Clip, Pause);
            }
        }
        var line = new short[parts.Sum(x => x.Clip.Length + x.GapAfter) - parts[^1].GapAfter];
        var offset = 0;
        foreach (var (clip, gap) in parts)
        {
            clip.CopyTo(line, offset);
            offset += clip.Length + gap;
        }
        return line;
    }

    private short[] Clip(string voice, string name)
    {
        var path = Path.Combine(_directory, voice, name + ".ogg");
        if (!_decoded.TryGetValue(path, out var samples))
        {
            samples = Trim(MemoryMarshal.Cast<byte, short>(AudioClip.Load(path).Pcm));
            _decoded[path] = samples;
        }
        return samples;
    }

    /// <summary>A clip without the silence Piper leaves at its ends (5 ms kept), so joined words run on naturally.</summary>
    private static short[] Trim(ReadOnlySpan<short> samples)
    {
        var margin = AudioClip.Rate / 200;
        int first = 0, last = samples.Length - 1;
        while (first < samples.Length && Math.Abs((int)samples[first]) < Quiet)
        {
            first++;
        }
        while (last > first && Math.Abs((int)samples[last]) < Quiet)
        {
            last--;
        }
        if (first >= samples.Length)
        {
            return samples.ToArray();
        }
        first = Math.Max(0, first - margin);
        last = Math.Min(samples.Length - 1, last + margin);
        return samples[first..(last + 1)].ToArray();
    }

    private static IEnumerable<string> Candidates()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "voices");
        foreach (var start in new[] { AppContext.BaseDirectory, System.IO.Directory.GetCurrentDirectory() })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                yield return Path.Combine(dir.FullName, "scripts", "loadtest-linux-x64", "voices");
            }
        }
    }

    private sealed record ManifestFile(int Format, int Names, List<VoiceEntry> Voices);

    private sealed record VoiceEntry(string Id, string Model, int? Speaker, string Credit);
}
