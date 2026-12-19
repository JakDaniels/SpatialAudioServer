// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using SpatialAudioServer.Api;

namespace SpatialAudioServer.Monitoring;

public enum ConnectionKind
{
    OpenSim,
    Browser,
    LoadTool,
    Other,
}

public enum ConnectionStatus
{
    /// <summary>It has not introduced itself, so a silence says nothing: only when it was last seen is known.</summary>
    Unknown,
    Connected,

    /// <summary>It introduced itself, and then went quiet without signing off.</summary>
    Lost,

    /// <summary>It signed off.</summary>
    Stopped,
}

/// <param name="X">The south-west corner, in metres.</param>
public sealed record ConnectionRegion(Guid Id, string Name, double X = 0, double Y = 0, double SizeX = 256, double SizeY = 256);

/// <summary>
/// What a program says about itself (<c>PUT /api/connections/{its own lasting id}</c>). Only a claim: what the server checked
/// is the API key.
/// </summary>
/// <param name="Type">"OpenSim", or what else it is.</param>
/// <param name="Versions">By the name of the part: "os-webrtc-sas", "OpenSim"…</param>
public sealed record ConnectionIntroduction(
    string Type, string Name, string? Grid = null, Dictionary<string, string>? Versions = null, List<ConnectionRegion>? Regions = null);

/// <param name="SecondsToNext">When to introduce itself again, so that this can change without changing the programs.</param>
public sealed record IntroductionResponse(double SecondsToNext);

/// <summary>A program that has used the control API, as it is stored.</summary>
/// <param name="ClientId">The lasting id it chose, if it says one.</param>
/// <param name="Program">From its User-Agent, without the version; empty when it sends none.</param>
/// <param name="Rooms">The rooms its requests were about, as it named them: an external id or a room id.</param>
public sealed record ConnectionRecord(
    Guid Id, string? ClientId, string KeyId, string KeyLabel, string Address, string Program, string? ProgramVersion,
    ConnectionStatus Status, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, ConnectionIntroduction? Introduction, IReadOnlyList<string> Rooms);

/// <summary>Requests refused for their API key, counted by address. The key itself is never kept.</summary>
/// <param name="KeyLabel">Of a revoked or expired key; null for an unknown one.</param>
public sealed record RefusedKey(
    string Address, KeyRefusal Reason, string? KeyLabel, DateTimeOffset FirstAt, DateTimeOffset LastAt, long Requests);

/// <param name="People">Those the program brought there (for the line about browsers: those with one).</param>
public sealed record ConnectionRoom(Guid Id, string Name, int People);

public sealed record RegionView(Guid Id, string Name, double? X, double? Y, double? SizeX, double? SizeY, Guid? Room);

/// <param name="Introduced">Name, grid and versions come from the program itself.</param>
/// <param name="People">Those it brought who are in a room now.</param>
public sealed record ConnectionView(
    Guid Id, ConnectionKind Kind, bool Introduced, ConnectionStatus Status, string Name, string? Grid, IReadOnlyDictionary<string, string> Versions,
    string KeyLabel, string Address, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, int People,
    IReadOnlyList<RegionView> Regions, IReadOnlyList<ConnectionRoom> Rooms);

/// <param name="JoinsInWeek">Times someone joined with a browser in the last 7 days.</param>
public sealed record BrowserView(int Now, int JoinsInWeek, IReadOnlyList<ConnectionRoom> Rooms);

public sealed record ConnectionsResponse(IReadOnlyList<ConnectionView> Connections, BrowserView Browsers, IReadOnlyList<RefusedKey> Refused);

/// <summary>What a User-Agent header says.</summary>
public static class UserAgents
{
    public const string Module = "os-webrtc-sas", LoadTool = "SpatialAudioServer.LoadTest";
    private const int MaxLength = 60;

    // Browsers name each other: Edge says Chrome and Safari too, Chrome says Safari. The first that fits is right.
    private static readonly (string Token, string Name)[] Browsers =
        [("Edg/", "Edge"), ("OPR/", "Opera"), ("Firefox/", "Firefox"), ("Chrome/", "Chrome"), ("Version/", "Safari")];

    public static bool IsBrowser(string userAgent) => userAgent.StartsWith("Mozilla/", StringComparison.Ordinal);

    /// <summary>The program and its version: "curl/8.5.0" is curl and 8.5.0. Empty without a User-Agent.</summary>
    public static (string Program, string? Version) Parse(string userAgent)
    {
        if (IsBrowser(userAgent))
        {
            foreach (var (token, name) in Browsers)
            {
                if (userAgent.IndexOf(token, StringComparison.Ordinal) is >= 0 and var at)
                {
                    return (name, First(userAgent[(at + token.Length)..]));
                }
            }
            return ("Web browser", null);
        }
        var product = First(userAgent);
        var slash = product.IndexOf('/');
        return slash < 0 ? (product, null) : (product[..slash], product[(slash + 1)..]);
    }

    private static string First(string text)
    {
        var end = text.IndexOf(' ');
        return text[..Math.Min(end < 0 ? text.Length : end, MaxLength)];
    }
}
