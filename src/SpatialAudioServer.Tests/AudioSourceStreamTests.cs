// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using SpatialAudioServer.Media;
using SpatialAudioServer.Media.Engines;
using SpatialAudioServer.Rooms;

namespace SpatialAudioServer.Tests;

/// <summary>
/// Web streams played as audio sources (#58 step 3), against a small web server on 127.0.0.1 (allowed in these
/// settings) that streams a tone live, hangs up, stalls, redirects and serves playlists.
/// </summary>
[Collection("media")]
public sealed class AudioSourceStreamTests : MediaTestBase, IDisposable
{
    private const double Tone = 1400;
    private readonly ToneServer _web = new();

    public AudioSourceStreamTests()
        : base(AcousticEngine.Name, new Dictionary<string, string?>
        {
            ["Media:IdleRoomTimeout"] = "00:00:00",
            ["Media:Sources:AllowedHosts:0"] = "127.0.0.1",
        })
    {
        SourcePlayer.StallTimeout = TimeSpan.FromSeconds(2);
        SourcePlayer.FirstRetry = TimeSpan.FromMilliseconds(300);
    }

    public new void Dispose()
    {
        _web.Dispose();
        base.Dispose();
    }

    private async Task<AudioSourceDetails> AddAsync(Guid room, string name, string url) =>
        await (await Api.PostAsJsonAsync($"/api/rooms/{room}/sources", new { name, url, position = new Vec3(0, 5, 0) })).Read<AudioSourceDetails>();

    private async Task<AudioSourceDetails> UntilAsync(AudioSourceDetails source, Func<AudioSourceStatus, bool> wanted, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var now = await (await Api.GetAsync($"/api/rooms/{source.RoomId}/sources/{source.Id}")).Read<AudioSourceDetails>();
            if (wanted(now.Status))
            {
                return now;
            }
            Assert.True(DateTime.UtcNow < deadline, $"{source.Name} is {now.Status}, not {what}");
            await Task.Delay(50);
        }
    }

    [SkippableFact]
    public async Task A_stream_from_a_playlist_is_heard_live_and_comes_back_after_it_hangs_up()
    {
        var room = await CreateRoomAsync(spatial: true);
        var listener = await JoinAsync(room.Id, 0, talking: false, position: new Vec3(0, 0, 0));
        var source = await AddAsync(room.Id, "radio", $"{_web.Url}/list.m3u");

        AssertHears(await SettleAndMeasureAsync([listener], _ => [Tone]), _ => [Tone]);
        var playing = await UntilAsync(source, s => s == AudioSourceStatus.Playing, "playing");
        Assert.Null(playing.PositionSeconds); // live: no place in time
        Assert.Null(playing.DurationSeconds);

        // It hangs up after 3 s; the source connects again and is heard again.
        await UntilAsync(source, s => s == AudioSourceStatus.Reconnecting || _web.Connections("/hangup") >= 2, "reconnecting");
        await UntilAsync(source, s => s == AudioSourceStatus.Playing && _web.Connections("/hangup") >= 2, "playing again");
        AssertHears(await SettleAndMeasureAsync([listener], _ => [Tone]), _ => [Tone]);

        // Paused, it lets go; played again, it connects afresh.
        var before = _web.Connections("/hangup");
        await Api.PatchAsJsonAsync($"/api/rooms/{room.Id}/sources/{source.Id}", new { playing = false });
        await UntilAsync(source, s => s == AudioSourceStatus.Paused, "paused");
        await Api.PatchAsJsonAsync($"/api/rooms/{room.Id}/sources/{source.Id}", new { playing = true });
        await UntilAsync(source, s => s == AudioSourceStatus.Playing && _web.Connections("/hangup") > before, "connected afresh");
    }

    [SkippableFact]
    public async Task A_stream_that_stalls_is_connected_to_again()
    {
        var room = await CreateRoomAsync(spatial: true);
        await JoinAsync(room.Id, 0, talking: false);
        var source = await AddAsync(room.Id, "stalls", $"{_web.Url}/stall");
        await UntilAsync(source, s => s == AudioSourceStatus.Playing, "playing");
        await UntilAsync(source, s => s == AudioSourceStatus.Reconnecting, "reconnecting after 2 s of nothing");
        await UntilAsync(source, _ => _web.Connections("/stall") >= 2, "connected again");
    }

    [SkippableFact]
    public async Task Addresses_the_server_may_not_reach_are_refused_also_after_a_redirect_or_in_a_playlist()
    {
        var room = await CreateRoomAsync(spatial: true);
        await JoinAsync(room.Id, 0, talking: false);

        // Only 127.0.0.1 is allowed (by address, so also as localhost): 127.0.0.2 is not, though it is on this machine too.
        var redirected = await AddAsync(room.Id, "redirected", $"{_web.Url}/redirect-local");
        var listed = await AddAsync(room.Id, "listed", $"{_web.Url}/list-file.m3u");
        var direct = await AddAsync(room.Id, "direct", $"http://127.0.0.2:{_web.Port}/live");
        foreach (var source in new[] { redirected, listed, direct })
        {
            await UntilAsync(source, s => s == AudioSourceStatus.Refused, "refused");
        }
        Assert.Equal(0, _web.Connections("/live")); // never reached, by any of them
        Assert.Contains(Server.Services.GetRequiredService<Storage.ActivityLog>().RecentEvents(),
            e => e.Kind == "source.failed" && e.Detail?.Contains("redirected", StringComparison.Ordinal) == true);
    }

    /// <summary>A web server speaking just enough HTTP/1.1, on 127.0.0.1.</summary>
    private sealed class ToneServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<string, int> _connections = new();

        public ToneServer()
        {
            _listener.Start();
            _ = Task.Run(AcceptAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public string Url => $"http://127.0.0.1:{Port}";

        public int Connections(string path) => _connections.GetValueOrDefault(path);

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception)
                {
                    return;
                }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var reader = new StreamReader(stream, Encoding.ASCII);
                    var path = (await reader.ReadLineAsync())?.Split(' ')[1] ?? "/";
                    while (await reader.ReadLineAsync() is { Length: > 0 })
                    {
                    }
                    _connections.AddOrUpdate(path, 1, (_, n) => n + 1);
                    switch (path)
                    {
                        case "/list.m3u":
                            await TextAsync(stream, "audio/x-mpegurl", $"#EXTM3U\n#EXTINF:-1,Test radio\n{Url}/hangup\n");
                            break;
                        case "/list-file.m3u":
                            await TextAsync(stream, "audio/x-mpegurl", "#EXTM3U\nfile:///etc/passwd\n");
                            break;
                        case "/redirect-local":
                            await WriteAsync(stream, $"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.2:{Port}/live\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                            break;
                        case "/live":
                            await ToneAsync(stream, TimeSpan.MaxValue, stallAfter: null);
                            break;
                        case "/hangup":
                            await ToneAsync(stream, TimeSpan.FromSeconds(3), stallAfter: null);
                            break;
                        case "/stall":
                            await ToneAsync(stream, TimeSpan.MaxValue, stallAfter: TimeSpan.FromSeconds(1));
                            break;
                        default:
                            await WriteAsync(stream, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                            break;
                    }
                }
                catch (Exception)
                {
                    // The player let go.
                }
            }
        }

        private static Task WriteAsync(NetworkStream stream, string text) => stream.WriteAsync(Encoding.ASCII.GetBytes(text)).AsTask();

        private static Task TextAsync(NetworkStream stream, string type, string body) =>
            WriteAsync(stream, $"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");

        /// <summary>A WAV stream of the tone, mono 48 kHz 16 bits, sent as fast as it plays (half a second ahead at first).</summary>
        private async Task ToneAsync(NetworkStream stream, TimeSpan length, TimeSpan? stallAfter)
        {
            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: audio/wav\r\nConnection: close\r\n\r\n");
            using var header = new MemoryStream();
            using (var wav = new BinaryWriter(header, Encoding.ASCII, leaveOpen: true))
            {
                wav.Write("RIFF"u8);
                wav.Write(int.MaxValue);
                wav.Write("WAVEfmt "u8);
                wav.Write(16);
                wav.Write((short)1);
                wav.Write((short)1);
                wav.Write(48000);
                wav.Write(96000);
                wav.Write((short)2);
                wav.Write((short)16);
                wav.Write("data"u8);
                wav.Write(int.MaxValue - 36);
            }
            await stream.WriteAsync(header.ToArray());
            var clock = Stopwatch.StartNew();
            var chunk = new byte[4800 * 2]; // 100 ms
            long sample = 0;
            var sent = TimeSpan.Zero;
            while (sent < length && !_stop.IsCancellationRequested)
            {
                if (stallAfter is { } stall && sent >= stall)
                {
                    await Task.Delay(Timeout.Infinite, _stop.Token);
                }
                for (var i = 0; i < 4800; i++, sample++)
                {
                    var value = (short)(12000 * Math.Sin(2 * Math.PI * Tone * sample / 48000));
                    chunk[2 * i] = (byte)value;
                    chunk[2 * i + 1] = (byte)(value >> 8);
                }
                await stream.WriteAsync(chunk);
                sent += TimeSpan.FromMilliseconds(100);
                var ahead = sent - clock.Elapsed - TimeSpan.FromMilliseconds(500);
                if (ahead > TimeSpan.Zero)
                {
                    await Task.Delay(ahead);
                }
            }
        }
    }
}

/// <summary>The address checks and playlist reading of web streams, without media.</summary>
public sealed class SourceStreamsTests
{
    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("2a00:1450:4009:81f::200e", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.2.2.235", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.32.0.1", true)]
    [InlineData("192.168.1.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("169.254.169.254", false)] // cloud metadata
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:8.8.8.8", true)]
    [InlineData("64:ff9b::a00:1", false)] // NAT64 of 10.0.0.1
    [InlineData("2001:db8::1", false)]
    public void Only_internet_addresses_are_public(string address, bool isPublic) =>
        Assert.Equal(isPublic, SourceStreams.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("#EXTM3U\n#EXTINF:-1,Radio\nhttp://radio.example/live\n", "http://radio.example/live")]
    [InlineData("[playlist]\nNumberOfEntries=1\nFile1=https://radio.example:8000/stream\nTitle1=Radio\n", "https://radio.example:8000/stream")]
    [InlineData("\uFEFFrelative/stream.mp3\n", "http://lists.example/dir/relative/stream.mp3")]
    [InlineData("# nothing\n", null)]
    public void A_playlists_first_entry_is_played(string text, string? expected) =>
        Assert.Equal(expected, SourceStreams.FirstEntry(text, new Uri("http://lists.example/dir/list.m3u"))?.ToString());

    [Theory]
    [InlineData("http://radio.example/live", null)]
    [InlineData("https://radio.example:8443/a?b=c", null)]
    [InlineData("http://user:secret@radio.example/live", "must not hold a user name or password")]
    [InlineData("http://", "must be a web address: http:// or https:// and a host")]
    public void How_a_web_address_is_written(string url, string? problem) =>
        Assert.Equal(problem, SourceStreams.UrlProblem(url));
}
