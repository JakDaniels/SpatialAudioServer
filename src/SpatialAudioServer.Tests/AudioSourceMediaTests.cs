// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using Gst;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SpatialAudioServer.LoadTest;
using SpatialAudioServer.Media;
using SpatialAudioServer.Media.Engines;
using SpatialAudioServer.Rooms;

namespace SpatialAudioServer.Tests;

/// <summary>Audio sources as people in the room hear them, and how their files are played.</summary>
[Collection("media")]
public sealed class AudioSourceMediaTests : MediaTestBase
{
    private const double Tone = 1400; // a whole number of waves in a second, so a loop joins up
    private readonly TempDir _media;

    public AudioSourceMediaTests() : this(new TempDir())
    {
    }

    private AudioSourceMediaTests(TempDir media)
        : base(AcousticEngine.Name, new Dictionary<string, string?>
        {
            ["Media:Sources:Folder"] = media.Path,
            ["Media:IdleRoomTimeout"] = "00:00:00",
        }) => _media = media;

    /// <summary>A second (or more) of the tone, encoded.</summary>
    private void MakeFile(string name, string encoder = "wavenc", int seconds = 1)
    {
        using var pipeline = (Pipeline)Global.ParseLaunch(
            $"audiotestsrc freq={Tone} volume=0.5 samplesperbuffer=960 num-buffers={50 * seconds} ! audio/x-raw,rate=48000,channels=1 ! " +
            $"audioconvert ! {encoder} ! filesink name=file")!;
        using (var file = pipeline.GetByName("file"))
        {
            file!.SetProperty("location", _media.File(name));
        }
        pipeline.SetState(State.Playing);
        using var bus = pipeline.GetBus();
        using var message = bus.TimedPopFiltered(ClockTime.FromMilliseconds(10_000), MessageType.Eos | MessageType.Error);
        pipeline.SetState(State.Null);
        Assert.Equal(MessageType.Eos, message?.Type);
    }

    private async Task<AudioSourceDetails> AddAsync(Guid room, object source) =>
        await (await Api.PostAsJsonAsync($"/api/rooms/{room}/sources", source)).Read<AudioSourceDetails>();

    private async Task<AudioSourceDetails> ChangeAsync(AudioSourceDetails source, object change) =>
        await (await Api.PatchAsJsonAsync($"/api/rooms/{source.RoomId}/sources/{source.Id}", change)).Read<AudioSourceDetails>();

    private async Task<AudioSourceDetails> UntilAsync(AudioSourceDetails source, AudioSourceStatus status)
    {
        var deadline = System.DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var now = await (await Api.GetAsync($"/api/rooms/{source.RoomId}/sources/{source.Id}")).Read<AudioSourceDetails>();
            if (now.Status == status)
            {
                return now;
            }
            Assert.True(System.DateTime.UtcNow < deadline, $"{source.Name} is {now.Status}, not {status}");
            await System.Threading.Tasks.Task.Delay(50);
        }
    }

    [SkippableFact]
    public async System.Threading.Tasks.Task A_looped_file_is_heard_from_its_place_with_the_voices_and_can_be_moved_paused_and_removed()
    {
        var room = await CreateRoomAsync(spatial: true);
        MakeFile("tone.wav");
        var facingEast = new Quat(0, 0, 0, 1);
        var listener = await JoinAsync(room.Id, 0, talking: false, position: new Vec3(0, 0, 0), orientation: facingEast);
        var talker = await JoinAsync(room.Id, 1, position: new Vec3(5, 0, 0), orientation: facingEast);
        var source = await AddAsync(room.Id, new { name = "tone", url = "file:tone.wav", loop = true, position = new Vec3(0, 5, 0) });

        var measured = await SettleAndMeasureAsync([listener, talker], c => c == listener ? [talker.ToneHz, Tone] : [Tone],
            TimeSpan.FromSeconds(5));
        Assert.All(measured.Values, p => Assert.True(p[Tone] > 0.99, $"gaps: {p[Tone]:P1}"));
        var (left, right) = listener.Meter.Levels()[Tone];
        Assert.True(left > right * 1.3, $"a source to the north, facing east: {left:F3} {right:F3}");

        // Moved to the other side, and louder.
        await Api.PostAsJsonAsync($"/api/rooms/{room.Id}/sources/positions",
            new { sources = new[] { new { id = source.Id, position = new Vec3(0, -5, 0) } } });
        await ChangeAsync(source, new { volume = 1.5 });
        await System.Threading.Tasks.Task.Delay(500);
        await SettleAndMeasureAsync([listener], _ => [talker.ToneHz, Tone]);
        var after = listener.Meter.Levels()[Tone];
        Assert.True(after.Right > after.Left * 1.3, $"then to the south: {after.Left:F3} {after.Right:F3}");
        Assert.InRange(after.Right / left, 1.3, 1.7);

        var playing = await UntilAsync(source, AudioSourceStatus.Playing);
        Assert.Equal(1, playing.DurationSeconds!.Value, 0.05);
        Assert.Equal(AudioSourceStatus.Paused, (await ChangeAsync(source, new { playing = false })).Status);
        AssertHears(await SettleAndMeasureAsync([listener], _ => [talker.ToneHz]), _ => [talker.ToneHz]);
        await ChangeAsync(source, new { playing = true });
        await SettleAndMeasureAsync([listener], _ => [talker.ToneHz, Tone]);
        Assert.Equal(HttpStatusCode.NoContent, (await Api.DeleteAsync($"/api/rooms/{room.Id}/sources/{source.Id}")).StatusCode);
        AssertHears(await SettleAndMeasureAsync([listener], _ => [talker.ToneHz]), _ => [talker.ToneHz]);
    }

    [SkippableFact]
    public async System.Threading.Tasks.Task A_speaker_is_quieter_behind_and_a_short_range_is_not_heard_far_off()
    {
        var room = await CreateRoomAsync(spatial: true);
        MakeFile("tone.wav");
        var listener = await JoinAsync(room.Id, 0, talking: false, position: new Vec3(0, 0, 0), orientation: new Quat(0, 0, 0, 1));
        // 5 m east of the listener, facing them (west).
        var source = await AddAsync(room.Id, new
        {
            name = "speaker", url = "file:tone.wav", loop = true, position = new Vec3(5, 0, 0), direction = new Vec3(-1, 0, 0), shape = "speaker",
        });
        await SettleAndMeasureAsync([listener], _ => [Tone]);
        var facing = listener.Meter.Levels()[Tone];

        // Turned away: the speaker's outer level (0.3) and its low-pass (3 kHz, a little off a 1.4 kHz tone).
        await Api.PostAsJsonAsync($"/api/rooms/{room.Id}/sources/positions",
            new { sources = new[] { new SourceMove(source.Id, Direction: new Vec3(1, 0, 0)) } });
        await System.Threading.Tasks.Task.Delay(500);
        await SettleAndMeasureAsync([listener], _ => [Tone]);
        var away = listener.Meter.Levels()[Tone];
        Assert.InRange((away.Left + away.Right) / (facing.Left + facing.Right), 0.15, 0.45);

        // A range of 3 m: not heard 5 m away.
        await ChangeAsync(source, new { range = 3 });
        AssertHears(await SettleAndMeasureAsync([listener], _ => []), _ => []);
    }

    [SkippableFact]
    public async System.Threading.Tasks.Task Toe_in_turns_a_stereo_sources_sides_towards_the_middle()
    {
        var room = await CreateRoomAsync(spatial: true);
        MakeFile("tone.wav");
        var listener = await JoinAsync(room.Id, 0, talking: false, position: new Vec3(0, 0, 0), orientation: new Quat(0, 0, 0, 1));
        // Facing west, towards the listener, 5 m away, the sides 3 m either side: each sees the listener 31° off its axis.
        // Left of west is south. A narrow cone, so turning in (to 1° off) is louder and turning out (61° off) quieter.
        var source = await AddAsync(room.Id, new
        {
            name = "pair", url = "file:tone.wav", loop = true, position = new Vec3(5, -3, 0), rightPosition = new Vec3(5, 3, 0),
            direction = new Vec3(-1, 0, 0), cone = new SourceCone(20, 90, 0.1, 20000),
        });
        async System.Threading.Tasks.Task<double> Heard(double toeIn)
        {
            await ChangeAsync(source, new { toeIn });
            await System.Threading.Tasks.Task.Delay(500);
            await SettleAndMeasureAsync([listener], _ => [Tone]);
            var level = listener.Meter.Levels()[Tone];
            return level.Left + level.Right;
        }
        var straight = await Heard(0);
        var turnedIn = await Heard(30);
        var turnedOut = await Heard(-30);
        Assert.True(turnedIn > straight * 1.15, $"in {turnedIn}, straight {straight}");
        Assert.True(straight > turnedOut * 1.15, $"straight {straight}, out {turnedOut}");
    }

    [SkippableFact]
    public async System.Threading.Tasks.Task A_stereo_files_sides_are_heard_each_from_their_own_place()
    {
        var room = await CreateRoomAsync(spatial: true);
        // A second of 600 Hz on the left and 1400 Hz on the right, 16 bits.
        using (var wav = new BinaryWriter(File.Create(_media.File("stereo.wav"))))
        {
            const int bytes = 48000 * 4;
            wav.Write("RIFF"u8);
            wav.Write(36 + bytes);
            wav.Write("WAVEfmt "u8);
            wav.Write(16);
            wav.Write((short)1);
            wav.Write((short)2);
            wav.Write(48000);
            wav.Write(bytes);
            wav.Write((short)4);
            wav.Write((short)16);
            wav.Write("data"u8);
            wav.Write(bytes);
            for (var i = 0; i < 48000; i++)
            {
                wav.Write((short)(16000 * Math.Sin(2 * Math.PI * 600 * i / 48000)));
                wav.Write((short)(16000 * Math.Sin(2 * Math.PI * 1400 * i / 48000)));
            }
        }
        var listener = await JoinAsync(room.Id, 0, talking: false, position: new Vec3(0, 0, 0), orientation: new Quat(0, 0, 0, 1));
        var north = new Vec3(0, 5, 0);
        var south = new Vec3(0, -5, 0);
        async System.Threading.Tasks.Task HeardFrom(double tone, bool left)
        {
            await SettleAndMeasureAsync([listener], _ => [600, 1400]);
            var level = listener.Meter.Levels()[tone];
            Assert.True(left ? level.Left > level.Right * 1.3 : level.Right > level.Left * 1.3, $"{tone} Hz: {level.Left:F3} {level.Right:F3}");
        }

        var source = await AddAsync(room.Id, new { name = "s", url = "file:stereo.wav", loop = true, position = north, rightPosition = south });
        await HeardFrom(600, left: true);
        await HeardFrom(1400, left: false);

        // The right side alone moves over.
        await Api.PostAsJsonAsync($"/api/rooms/{room.Id}/sources/positions", new { sources = new[] { new { id = source.Id, rightPosition = north } } });
        await System.Threading.Tasks.Task.Delay(500);
        await HeardFrom(1400, left: true);
        await HeardFrom(600, left: true);

        // Mono: both from the one place; and stereo again while it plays.
        Assert.Null((await ChangeAsync(source, new { stereo = false, position = south })).RightPosition);
        await System.Threading.Tasks.Task.Delay(500);
        await HeardFrom(600, left: false);
        await HeardFrom(1400, left: false);
        await ChangeAsync(source, new { rightPosition = north });
        await System.Threading.Tasks.Task.Delay(500);
        await HeardFrom(600, left: false);
        await HeardFrom(1400, left: true);

        // A room's whole allowance may be stereo.
        MakeFile("tone.wav");
        for (var i = 0; i < 3; i++)
        {
            var more = await AddAsync(room.Id, new { name = $"more{i}", url = "file:tone.wav", loop = true, position = north, rightPosition = south });
            await UntilAsync(more, AudioSourceStatus.Playing);
        }
        Assert.Equal(HttpStatusCode.NoContent, (await Api.DeleteAsync($"/api/rooms/{room.Id}/sources/{source.Id}")).StatusCode);
        AssertHears(await SettleAndMeasureAsync([listener], _ => [Tone]), _ => [Tone]); // 600 Hz gone, a mono file from both places
    }

    [SkippableFact]
    public async System.Threading.Tasks.Task It_says_what_became_of_a_file_and_carries_on_after_the_room_was_empty()
    {
        var room = await CreateRoomAsync(spatial: true);
        MakeFile("tone.wav");
        MakeFile("long.wav", seconds: 60);
        File.WriteAllText(_media.File("list.ogg"), "#EXTM3U\nhttp://127.0.0.1:1/x.ogg\n");
        var at = new Vec3(3, 0, 0);
        var waiting = await AddAsync(room.Id, new { name = "long", url = "file:long.wav", position = at });
        Assert.Equal(AudioSourceStatus.Waiting, waiting.Status);
        Assert.Equal(AudioSourceStatus.FileNotFound,
            (await AddAsync(room.Id, new { name = "none", url = "file:none.ogg", position = at, loop = true })).Status);
        await System.Threading.Tasks.Task.Delay(2500); // plays on in time, although nobody is there

        var listener = await JoinAsync(room.Id, 0, talking: false, position: new Vec3(0, 0, 0));
        var reached = await UntilAsync(waiting, AudioSourceStatus.Playing);
        Assert.InRange(reached.PositionSeconds!.Value, 2.5, 20);
        Assert.Equal(60, reached.DurationSeconds!.Value, 0.1);
        await ChangeAsync(waiting, new { playing = false });

        var once = await AddAsync(room.Id, new { name = "once", url = "file:tone.wav", position = at });
        await UntilAsync(once, AudioSourceStatus.Playing);
        await UntilAsync(once, AudioSourceStatus.Ended);
        await ChangeAsync(once, new { restart = true });
        await UntilAsync(once, AudioSourceStatus.Playing);
        await UntilAsync(once, AudioSourceStatus.Ended);
        await UntilAsync(await AddAsync(room.Id, new { name = "list", url = "file:list.ogg", position = at }), AudioSourceStatus.Failed);

        var failures = Server.Services.GetRequiredService<Storage.ActivityLog>().RecentEvents().Where(e => e.Kind == "source.failed").ToList();
        Assert.Single(failures, e => e.Detail!.StartsWith("list: cannot be played"));
        Assert.Single(failures, e => e.Detail!.StartsWith("none: file not found"));

        // A matrix room takes a source, and says that it is not heard.
        var other = await (await Api.PostAsJsonAsync("/api/rooms", new { name = "m", engine = "matrix", spatial = true })).Read<RoomSnapshot>();
        Assert.Equal(AudioSourceStatus.NotHeard, (await AddAsync(other.Id, new { name = "t", url = "file:tone.wav", position = at })).Status);

        await Api.DeleteAsync($"/api/rooms/{room.Id}/participants/{listener.ParticipantId}");
        Assert.Equal(AudioSourceStatus.Paused, (await UntilAsync(waiting, AudioSourceStatus.Paused)).Status);
        await ChangeAsync(waiting, new { playing = true });
        await UntilAsync(waiting, AudioSourceStatus.Waiting);

        // Empty and full again at once, a few times: the last player's closing does not silence the next.
        var replaced = await JoinAsync(room.Id, 0, talking: false, position: new Vec3(0, 0, 0));
        for (var i = 0; i < 3; i++)
        {
            await SettleAndMeasureAsync([replaced], _ => [Tone], TimeSpan.FromMilliseconds(500));
            await Api.DeleteAsync($"/api/rooms/{room.Id}/participants/{replaced.ParticipantId}");
            replaced = await JoinAsync(room.Id, 0, talking: false, position: new Vec3(0, 0, 0));
        }
        AssertHears(await SettleAndMeasureAsync([replaced], _ => [Tone]), _ => [Tone]);
    }

    /// <summary>Every sample of five rounds of a one-second loop: how much of it is silence.</summary>
    [SkippableTheory]
    [InlineData("wavenc", "wav", 1)]
    [InlineData("flacenc", "flac", 1)]
    [InlineData("vorbisenc ! oggmux", "ogg", 1)]
    [InlineData("opusenc ! oggmux", "opus.ogg", 1)]
    [InlineData("lamemp3enc", "mp3", 20)] // its encoder pads a file at both ends
    public async System.Threading.Tasks.Task Loops_join_up(string encoder, string extension, double mostSilentMsPerRound)
    {
        Server.CreateClient().Dispose(); // loads GStreamer
        Skip.IfNot(SourcePlayer.Available, "GStreamer lacks what audio sources need");
        Skip.If(ElementFactory.Find(encoder.Split(' ')[0]) is null, $"no {encoder}");
        MakeFile($"tone.{extension}", encoder);

        var heard = await PlayAsync($"tone.{extension}", TimeSpan.Zero, TimeSpan.FromSeconds(6));
        var first = Array.FindIndex(heard, s => Math.Abs(s) > 0.05f);
        Assert.True(first >= 0, "nothing was heard");
        var rounds = heard.AsSpan(first, 5 * 48000);
        // Stretches of half a millisecond or more: the wave itself passes zero.
        var gaps = new List<(double At, double Ms)>();
        for (int i = 0, run = 0; i < rounds.Length; i++)
        {
            if (Math.Abs(rounds[i]) < 0.002f)
            {
                run++;
                continue;
            }
            if (run >= 24)
            {
                gaps.Add(((i - run) / 48.0, run / 48.0));
            }
            run = 0;
        }
        var where = string.Join(", ", gaps.Select(g => $"{g.Ms:F1} ms at {g.At:F0} ms"));
        var perRound = gaps.Sum(g => g.Ms) / 5;
        // GStreamer 1.24's FLAC loses about 40 ms when the player seeks back to the start (25 ms a round in all), where
        // 1.26 and later lose nothing: allowed there until the player loops FLAC another way (issue #64).
        var flac = Gst.ElementFactory.Find("flacdec")?.GetPlugin()?.GetVersion() ?? "";
        if (extension == "flac" && System.Version.TryParse(flac, out var version) && version < new System.Version(1, 26))
        {
            mostSilentMsPerRound = 30;
        }
        Assert.True(perRound <= mostSilentMsPerRound, $"{extension}: {perRound:F1} ms of silence a round: {where}");
        Console.WriteLine($"LOOP {extension}: {where}");
    }

    /// <summary>
    /// The player decodes ahead, so a loop begun near its end (a room that fills again), or a very short one, is at its end
    /// before it has begun to play.
    /// </summary>
    [SkippableTheory]
    [InlineData(1000, 2600)]
    [InlineData(1000, 2990)]
    [InlineData(300, 0)]
    public async System.Threading.Tasks.Task A_loop_goes_round_wherever_it_starts(int fileMs, int startMs)
    {
        Server.CreateClient().Dispose(); // loads GStreamer
        Skip.IfNot(SourcePlayer.Available, "GStreamer lacks what audio sources need");
        MakeFile("tone.wav");
        if (fileMs < 1000)
        {
            var whole = File.ReadAllBytes(_media.File("tone.wav"));
            File.WriteAllBytes(_media.File("tone.wav"), whole[..(44 + (whole.Length - 44) * fileMs / 1000 / 8 * 8)]);
        }
        for (var i = 0; i < 4; i++)
        {
            var heard = await PlayAsync("tone.wav", TimeSpan.FromMilliseconds(startMs), TimeSpan.FromSeconds(2.5));
            Assert.Contains(heard.AsSpan(heard.Length - 12000).ToArray(), s => Math.Abs(s) > 0.05f);
        }
    }

    /// <summary>What a looped file's player hands over in a while, begun as if it had been going for some time.</summary>
    private async System.Threading.Tasks.Task<float[]> PlayAsync(string file, TimeSpan from, TimeSpan time)
    {
        var source = new AudioSourceSnapshot(Guid.NewGuid(), Guid.NewGuid(), "tone", $"file:{file}", new Vec3(0, 0, 0), 1, true, true,
            null, DateTimeOffset.UtcNow)
        {
            Clock = new PlayClock(from, DateTimeOffset.UtcNow, 0),
        };
        var channel = SourcePlayer.NewChannel(source.Id);
        var samples = new List<float>();
        using var pipeline = (Pipeline)Global.ParseLaunch(
            $"interaudiosrc channel={channel} latency-time=40000000 period-time=20000000 ! " +
            $"{AcousticEngine.MonoCaps} ! fakesink name=end")!;
        using (var end = pipeline.GetByName("end"))
        {
            NativeProbes.AddDataProbe(end!.GetStaticPad("sink")!, data =>
            {
                lock (samples)
                {
                    samples.AddRange(MemoryMarshal.Cast<byte, float>(data));
                }
            });
        }
        pipeline.SetState(State.Playing);
        var player = new SourcePlayer(source, channel, _media.Path, new SpatialAudioServer.Configuration.SourceOptions(), (_, _) => { }, (_, _) => { }, NullLogger.Instance);
        await System.Threading.Tasks.Task.Delay(time);
        Assert.Equal(AudioSourceStatus.Playing, player.State);
        player.Dispose();
        player.Join(TimeSpan.FromSeconds(5));
        pipeline.SetState(State.Null);

        lock (samples)
        {
            return [.. samples];
        }
    }
}
