// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Gst;
using SpatialAudioServer.LoadTest;
using Task = System.Threading.Tasks.Task;

namespace SpatialAudioServer.Tests;

/// <summary>
/// The load tool's room mode loops audio files through fake clients. The clip here is a sine at a test tone's
/// frequency, so the tone meter can check it is decoded, resampled, looped and paced in real time.
/// </summary>
[Collection("media")]
public sealed class AudioClipTests() : MediaTestBase(SpatialAudioServer.Media.Engines.MixEngines.Default), IDisposable
{
    private readonly TempDir _files = new();

    [Fact]
    public void A_file_is_decoded_to_48_kHz_mono()
    {
        var clip = AudioClip.Load(MakeSineWav(Tones[1], seconds: 1));

        Assert.Equal(48000 * 2, clip.Pcm.Length, tolerance: 2 * 480); // 1 s of S16 mono, give or take resampler edges
    }

    [Fact]
    public void Flite_voices_take_turns_over_one_cycle()
    {
        var voices = AudioClip.Speech(["Bot 0. East, ahead of you.", "Bot 1. North, on your left.", "Bot 2."]);

        Assert.Equal(3, voices.Count);
        Assert.All(voices, v => Assert.Equal(voices[0].Pcm.Length, v.Pcm.Length));
        Assert.InRange(voices[0].Length.TotalSeconds, 2, 15); // three short phrases and their pauses
        var samples = voices.Select(v => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(v.Pcm).ToArray()).ToList();
        Assert.All(samples, s => Assert.True(s.Count(x => x != 0) > AudioClip.Rate / 4, "every voice speaks (≥ 0.25 s of sound)"));
        for (var i = 0; i < samples[0].Length; i++)
        {
            Assert.True(samples.Count(s => s[i] != 0) <= 1, $"voices overlap at sample {i}");
        }
        var lone = Assert.Single(AudioClip.Speech(["Bot 0."]));
        Assert.Equal(0, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(lone.Pcm)[^1]); // ends in a pause
    }

    [Fact]
    public void Chattering_voices_are_each_just_their_line_with_random_pauses()
    {
        var voices = AudioClip.Speech(["Bot 0.", "Hello, I am, Bot 1 at position 1 2 8."], SpeechMode.Chatter);

        Assert.Equal(2, voices.Count);
        Assert.All(voices, v => Assert.Equal(PauseRange.Default, v.Pause));
        Assert.True(voices[1].Pcm.Length > voices[0].Pcm.Length, "no shared cycle: each clip is as long as its line");
        Assert.Null(AudioClip.Speech(["Bot 0."])[0].Pause); // in turn: a fixed, seamless cycle
        var slow = new PauseRange(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60));
        Assert.All(AudioClip.Speech(["Bot 0."], SpeechMode.Chatter, slow), v => Assert.Equal(slow, v.Pause));
    }

    [Theory]
    [InlineData("2-30", 2, 30)]
    [InlineData("20 - 60", 20, 60)]
    [InlineData("5", 5, 5)]
    [InlineData("0.5-1.5", 0.5, 1.5)]
    public void Pauses_are_a_range_or_one_value_in_seconds(string text, double min, double max)
    {
        Assert.Equal(new PauseRange(TimeSpan.FromSeconds(min), TimeSpan.FromSeconds(max)), PauseRange.Parse(text));
    }

    [Theory]
    [InlineData("30-2")]
    [InlineData("-5")]
    [InlineData("a-b")]
    [InlineData("1-2-3")]
    [InlineData("4000")]
    public void Bad_pauses_are_refused(string text)
    {
        Assert.Throws<ArgumentException>(() => PauseRange.Parse(text));
    }

    [Fact]
    public void Flite_voices_together_all_start_speaking_at_once()
    {
        var voices = AudioClip.Speech(["Bot 0.", "Bot 1.", "Bot 2."], SpeechMode.Together);

        Assert.All(voices, v =>
        {
            var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(v.Pcm);
            Assert.InRange(samples.IndexOfAnyExcept((short)0), 0, AudioClip.Rate / 5); // speaking within 0.2 s of the start
        });
    }

    [Fact]
    public void The_committed_voices_say_each_bots_greeting_and_position()
    {
        var voices = BotVoices.Load(); // found in the repository (scripts/loadtest-linux-x64/voices)

        Assert.True(voices.Voices.Count >= 2, "several voices");
        Assert.True(voices.Names >= 32, "a greeting for every bot a room can hold");
        var nameOnly = voices.Line(11, at: null); // "Hello, I am Bot 12."
        var placed = voices.Line(11, (128, 4096, -7)); // "… at position one two eight. four zero nine six. minus seven."
        Assert.True(nameOnly.Length > AudioClip.Rate / 2, "the greeting is spoken");
        Assert.True(placed.Length > nameOnly.Length + 2 * AudioClip.Rate, "the position follows the greeting");
        Assert.NotEqual(voices.Line(0, null).Length, voices.Line(1, null).Length); // different voices take turns
    }

    [Fact]
    public void A_missing_file_is_reported()
    {
        Assert.Throws<FileNotFoundException>(() => AudioClip.Load(_files.File("missing.wav")));
    }

    [Fact]
    public async Task A_looped_clip_is_heard_by_the_others_and_not_by_itself()
    {
        var room = await CreateRoomAsync();
        // 1 s clip, measured over 3 s: the loop point must not leave gaps.
        var clip = AudioClip.Load(MakeSineWav(Tones[1], seconds: 1));
        var clients = new List<FakeClient>
        {
            await JoinAsync(room.Id, 0),
            await JoinAsync(room.Id, 1, clip: clip),
            await JoinAsync(room.Id, 2, talking: false),
        };

        var measured = await SettleAndMeasureAsync(clients, Others(clients.Where(c => c.Talking)), TimeSpan.FromSeconds(3));

        AssertHears(measured, Others(clients.Where(c => c.Talking)));
    }

    /// <summary>A full-scale sine at 44.1 kHz stereo, so loading has to resample and downmix.</summary>
    private string MakeSineWav(double hz, int seconds)
    {
        var path = _files.File($"sine-{hz}.wav");
        using var pipeline = (Pipeline)Global.ParseLaunch(
            $"audiotestsrc wave=sine volume=1.0 freq={hz.ToString(CultureInfo.InvariantCulture)} samplesperbuffer=441 " +
            $"num-buffers={seconds * 100} ! audio/x-raw,rate=44100,channels=2 ! wavenc ! filesink location=\"{path}\"");
        pipeline.SetState(State.Playing);
        using var bus = pipeline.GetBus();
        using var done = bus.TimedPopFiltered(ClockTime.FromSeconds(10), MessageType.Eos | MessageType.Error);
        pipeline.SetState(State.Null);
        Assert.True(done is { Type: MessageType.Eos }, "Could not write the test WAV.");
        return path;
    }

    public new void Dispose()
    {
        base.Dispose();
        _files.Dispose();
    }
}
