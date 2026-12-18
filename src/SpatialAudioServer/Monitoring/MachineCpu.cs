// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Runtime.InteropServices;

namespace SpatialAudioServer.Monitoring;

/// <summary>
/// How busy the whole machine's processors are, everything running on it included: the server may be slow because of
/// something else. .NET has no call for it, so it is read from /proc/stat on Linux and GetSystemTimes on Windows.
/// </summary>
internal static partial class MachineCpu
{
    /// <summary>Time counted since the machine started, over all its processors, in some unit. Compare two readings.</summary>
    public readonly record struct Reading(double Busy, double Total)
    {
        /// <summary>The share of the time since <paramref name="before"/> that was busy, percent; null if no time has passed.</summary>
        public double? PercentSince(Reading before) =>
            Total - before.Total is > 0 and var total ? Math.Clamp(100 * (Busy - before.Busy) / total, 0, 100) : null;
    }

    /// <summary>Null where it cannot be read.</summary>
    public static Reading? Read()
    {
        try
        {
            return OperatingSystem.IsLinux() ? FromProcStat(File.ReadLines("/proc/stat").First())
                : OperatingSystem.IsWindows() ? FromWindows()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>"cpu  user nice system idle iowait irq softirq steal guest guest_nice": guest time is already in user time.</summary>
    internal static Reading FromProcStat(string line)
    {
        var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8)
            .Select(f => double.Parse(f, CultureInfo.InvariantCulture)).ToArray();
        if (fields.Length < 5)
        {
            throw new FormatException("Not a processor line.");
        }
        var total = fields.Sum();
        return new Reading(total - fields[3] - fields[4], total); // idle, and waiting for a disk
    }

    private static Reading? FromWindows() =>
        GetSystemTimes(out var idle, out var kernel, out var user)
            ? new Reading(kernel + user - idle, kernel + user) // kernel time includes the idle time
            : null;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out long idle, out long kernel, out long user);
}
