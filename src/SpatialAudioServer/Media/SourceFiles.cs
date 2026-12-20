// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using SpatialAudioServer.Configuration;

namespace SpatialAudioServer.Media;

/// <summary>
/// The files that audio sources may play: those directly in one folder, by name. A name that leads anywhere else
/// (a path, <c>..</c>, a link out of the folder) is answered as a file that is not there.
/// </summary>
internal static class SourceFiles
{
    public const int MaxUrlLength = 2000;
    private const string Scheme = "file:";

    /// <summary>The media folder: Media:Sources:Folder, else <c>media</c> beside the database.</summary>
    public static string Folder(SourceOptions options, StorageOptions storage, IHostEnvironment environment) =>
        Path.GetFullPath(string.IsNullOrWhiteSpace(options.Folder)
            ? Path.Combine(Path.GetDirectoryName(Path.Combine(environment.ContentRootPath, storage.DatabasePath)) ?? ".", "media")
            : Path.Combine(environment.ContentRootPath, options.Folder));

    /// <summary>What is wrong with how a source's url is written, or null.</summary>
    /// <param name="streams">Web streams may be played (Media:Sources:Streams).</param>
    public static string? UrlProblem(string url, bool streams)
    {
        url = url.Trim();
        if (url.Length > MaxUrlLength)
        {
            return $"must be at most {MaxUrlLength} characters";
        }
        if (url.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
        {
            return streams ? SourceStreams.UrlProblem(url) : "web streams are turned off on this server (Media:Sources:Streams): only files, file:NAME";
        }
        return NameOf(url) is null ? "must be file:NAME, the name (not a path) of a file in the server's media folder, or a web stream (http:// or https://)" : null;
    }

    /// <summary>The file's full path, or null if there is no such file or it may not be played: which, is not said.</summary>
    public static string? Find(string folder, string url)
    {
        if (NameOf(url) is not { } name)
        {
            return null;
        }
        try
        {
            var file = new FileInfo(Path.Combine(folder, name));
            if (file.LinkTarget is not null)
            {
                // A link only to another file directly in the folder.
                if (file.ResolveLinkTarget(returnFinalTarget: true) is not FileInfo target
                    || !Path.GetFullPath(target.DirectoryName ?? "").Equals(Path.GetFullPath(folder), StringComparison.Ordinal))
                {
                    return null;
                }
                file = target;
            }
            // Also not a device or a pipe: those have no length, and opening one could wait for ever.
            return file.Exists && file.Length > 0 && (file.Attributes & (FileAttributes.Directory | FileAttributes.Device)) == 0
                ? file.FullName
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The names of the files that can be played, for someone to choose from (at most <paramref name="most"/>).</summary>
    public static IReadOnlyList<string> List(string folder, int most = 1000)
    {
        try
        {
            return Directory.EnumerateFiles(folder).Select(Path.GetFileName).OfType<string>().Order(StringComparer.OrdinalIgnoreCase)
                .Where(name => Find(folder, Scheme + name) is { } path && CanRead(path)).Take(most).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool CanRead(string path)
    {
        try
        {
            return IsAudio(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the file begins as a kind that is played: WAV, Ogg (Vorbis, Opus), FLAC or MP3. GStreamer would open
    /// much else, playlists that lead to other files and addresses among it.
    /// </summary>
    public static bool IsAudio(string path)
    {
        Span<byte> head = stackalloc byte[12];
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length)
        {
            return false;
        }
        return head.StartsWith("OggS"u8)
            || head.StartsWith("fLaC"u8)
            || head.StartsWith("ID3"u8)
            || (head.StartsWith("RIFF"u8) && head[8..].SequenceEqual("WAVE"u8))
            || (head[0] == 0xFF && (head[1] & 0xE0) == 0xE0); // an MP3 frame
    }

    private static string? NameOf(string url)
    {
        if (!url.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var name = url[Scheme.Length..];
        return name.Length == 0 || name.StartsWith('.') || name.IndexOfAny(['/', '\\', ':']) >= 0 || name.Any(char.IsControl) ? null : name;
    }
}
