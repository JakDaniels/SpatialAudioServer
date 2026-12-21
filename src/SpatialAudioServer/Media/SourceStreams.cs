// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace SpatialAudioServer.Media;

/// <summary>A web stream that cannot be played, and whether trying again later could help.</summary>
/// <param name="Refused">The address is one the server may not reach (private, local, link-local, not http or https).</param>
internal sealed class StreamException(string message, bool permanent, bool refused = false) : Exception(message)
{
    public bool Permanent { get; } = permanent;
    public bool Refused { get; } = refused;
}

/// <summary>
/// Fetches the web streams audio sources play (#58 step 3), so that nobody can use the server to reach what they could
/// not reach themselves: every connection is checked against the address actually connected to (so a name that
/// resolves to a private address, or changes between two lookups, is refused), again for each redirect and for each
/// address a playlist names. Only http and https; no proxy, no cookies.
/// </summary>
internal static class SourceStreams
{
    public const int MaxRedirects = 5;
    private const int MaxPlaylists = 3;
    private const int MaxPlaylistBytes = 64 * 1024;
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    private static readonly HttpRequestOptionsKey<IReadOnlyCollection<string>> AllowedHostsKey = new("sas-allowed-hosts");

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, // followed here, each one checked
        UseProxy = false, // a proxy would be the address connected to, and would reach anything
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = ConnectTimeout,
        ConnectCallback = ConnectAsync,
        PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        MaxResponseHeadersLength = 64,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan, // a stream does not end; the caller limits the time to the headers
        DefaultRequestHeaders = { UserAgent = { new ProductInfoHeaderValue("SpatialAudioServer", "1") } },
    };

    public static bool IsStream(string url) =>
        url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// <summary>What is wrong with how a web address is written, or null.</summary>
    public static string? UrlProblem(string url) =>
        !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0
            ? "must be a web address: http:// or https:// and a host"
            : uri.UserInfo.Length > 0 ? "must not hold a user name or password" : null;

    /// <summary>
    /// Opens the stream (following redirects and playlists), ready to read its body. Throws <see cref="StreamException"/>.
    /// </summary>
    /// <param name="allowedHosts">Host names and addresses that may be reached although private or local (Media:Sources:AllowedHosts).</param>
    public static async Task<HttpResponseMessage> OpenAsync(string url, IReadOnlyCollection<string> allowedHosts, CancellationToken token)
    {
        var address = new Uri(url);
        var redirects = 0;
        var playlists = 0;
        while (true)
        {
            if (address.Scheme is not ("http" or "https"))
            {
                throw new StreamException($"{Shown(address)} is not a web address (only http and https)", permanent: true, refused: true);
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Options.Set(AllowedHostsKey, allowedHosts);
            request.Headers.Accept.ParseAdd("audio/*, application/ogg;q=0.9, */*;q=0.5");
            HttpResponseMessage response;
            try
            {
                response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            }
            catch (HttpRequestException e) when (e.InnerException is StreamException refused)
            {
                throw refused;
            }
            catch (HttpRequestException e)
            {
                throw new StreamException($"{Shown(address)}: {e.Message}", permanent: false);
            }

            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                response.Dispose();
                if (++redirects > MaxRedirects)
                {
                    throw new StreamException($"more than {MaxRedirects} redirects", permanent: true);
                }
                address = new Uri(address, location);
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                // 4xx: as asked, it will not work (408 and 429 may later); 5xx: the server may recover.
                throw new StreamException($"{Shown(address)}: HTTP {status} {response.ReasonPhrase}",
                    permanent: status is >= 400 and < 500 and not 408 and not 429);
            }
            if (!IsPlaylist(response, address))
            {
                return response;
            }

            string text;
            using (response)
            {
                text = await ReadPlaylistAsync(response, token);
            }
            if (++playlists > MaxPlaylists)
            {
                throw new StreamException($"more than {MaxPlaylists} playlists, one naming the next", permanent: true);
            }
            if (text.Contains("#EXT-X-", StringComparison.Ordinal))
            {
                throw new StreamException("HLS streams (.m3u8 with segments) cannot be played", permanent: true);
            }
            address = FirstEntry(text, address)
                ?? throw new StreamException($"the playlist {Shown(address)} names no web address", permanent: true);
        }
    }

    /// <summary>
    /// Connects to the first address of the host that the server may reach: a public one, or any if the host (or the
    /// address) is in the allowed list. The check is on the address connected to, so it holds whatever DNS says later.
    /// </summary>
    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var host = context.DnsEndPoint.Host;
        context.InitialRequestMessage.Options.TryGetValue(AllowedHostsKey, out var allowed);
        allowed ??= [];
        var hostAllowed = allowed.Contains(host, StringComparer.OrdinalIgnoreCase);
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, token);
        var usable = addresses.Where(a => hostAllowed || allowed.Contains(a.ToString(), StringComparer.OrdinalIgnoreCase) || IsPublic(a)).ToArray();
        if (usable.Length == 0)
        {
            throw new StreamException(addresses.Length == 0 ? $"{host} has no address"
                : $"{host} is a private, local or link-local address, which the server does not reach (Media:Sources:AllowedHosts)",
                permanent: addresses.Length > 0, refused: addresses.Length > 0);
        }
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(usable, context.DnsEndPoint.Port, token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>An address on the internet: not loopback, private, shared (CGNAT), link-local, multicast, reserved or unspecified.</summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] is 0 or 10 or 127 or >= 224 // this network, private, loopback, multicast and reserved
                || b[0] == 100 && b[1] is >= 64 and < 128 // shared address space (CGNAT)
                || b[0] == 169 && b[1] == 254 // link-local
                || b[0] == 172 && b[1] is >= 16 and < 32
                || b[0] == 192 && b[1] == 168
                || b[0] == 192 && b[1] == 0 && b[2] is 0 or 2 // IETF protocol assignments, documentation
                || b[0] == 198 && b[1] is 18 or 19 // benchmarking
                || b[0] == 198 && b[1] == 51 && b[2] == 100
                || b[0] == 203 && b[1] == 0 && b[2] == 113);
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.IPv6None) || address.IsIPv6LinkLocal
                || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal)
            {
                return false;
            }
            var b = address.GetAddressBytes();
            // NAT64 (64:ff9b::/96) carries an IPv4 address: judged by that one.
            if (b[0] == 0 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4..12].All(x => x == 0))
            {
                return IsPublic(new IPAddress(b[12..]));
            }
            // Only global unicast (2000::/3), and not documentation (2001:db8::/32).
            return (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8);
        }
        return false;
    }

    private static bool IsPlaylist(HttpResponseMessage response, Uri address)
    {
        var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        if (type is "audio/x-mpegurl" or "audio/mpegurl" or "application/x-mpegurl" or "application/vnd.apple.mpegurl" or "audio/x-scpls")
        {
            return true;
        }
        // Some servers call any file text/plain or octet-stream: then the name says it.
        var path = address.AbsolutePath.ToLowerInvariant();
        return type is null or "text/plain" or "application/octet-stream" && (path.EndsWith(".m3u") || path.EndsWith(".m3u8") || path.EndsWith(".pls"));
    }

    private static async Task<string> ReadPlaylistAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > MaxPlaylistBytes)
        {
            throw new StreamException("the playlist is too long", permanent: true);
        }
        var buffer = new byte[MaxPlaylistBytes + 1];
        await using var body = await response.Content.ReadAsStreamAsync(token);
        var length = 0;
        int read;
        while (length < buffer.Length && (read = await body.ReadAsync(buffer.AsMemory(length), token)) > 0)
        {
            length += read;
        }
        if (length > MaxPlaylistBytes)
        {
            throw new StreamException("the playlist is too long", permanent: true);
        }
        return System.Text.Encoding.UTF8.GetString(buffer, 0, length);
    }

    /// <summary>The first entry of an M3U (a line that is not a comment) or PLS (FileN=) playlist, from where it was read.</summary>
    internal static Uri? FirstEntry(string text, Uri from)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith('['))
            {
                continue;
            }
            if (line.StartsWith("File", StringComparison.OrdinalIgnoreCase) && line.IndexOf('=') is > 4 and var equals)
            {
                line = line[(equals + 1)..].Trim();
            }
            else if (line.Contains('=') && !line.Contains("://", StringComparison.Ordinal))
            {
                continue; // PLS: Title1=, Length1=, NumberOfEntries=, Version=
            }
            return Uri.TryCreate(from, line, out var entry) ? entry : null;
        }
        return null;
    }

    /// <summary>An address as logs and messages show it: without its query, which may hold a key.</summary>
    public static string Shown(Uri address) => address.GetLeftPart(UriPartial.Path);
}
