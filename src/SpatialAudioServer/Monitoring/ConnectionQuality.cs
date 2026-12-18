// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using SpatialAudioServer.Media;

namespace SpatialAudioServer.Monitoring;

public enum Quality
{
    Good,
    Poor,
    Bad,
}

/// <param name="LossPercent">Packets lost, the worse of the two directions; null before enough were counted.</param>
/// <param name="RoundTripMs">Null before the client has reported.</param>
/// <param name="BitsIn">Received since the previous reading.</param>
public sealed record QualityReading(
    Quality Quality, double? LossPercent, double? RoundTripMs, double BitsIn, double BitsOut, double BitsInPerSecond, double BitsOutPerSecond);

/// <summary>
/// One connection's quality over the last ten seconds, and its data rates since the previous reading, from webrtcbin's
/// counters. Not thread safe.
/// </summary>
public sealed class ConnectionQuality
{
    public const double PoorLossPercent = 3, BadLossPercent = 10, PoorRoundTripMs = 300, BadRoundTripMs = 600;

    public static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    /// <summary>Fewer packets than this say nothing: someone silent may send a few a second, and one lost would be "10%".</summary>
    public const int EnoughPackets = 50;

    private readonly Queue<(DateTimeOffset At, ConnectionStats Stats)> _readings = new();
    private (DateTimeOffset At, ConnectionStats Stats)? _last;

    public QualityReading Add(DateTimeOffset at, ConnectionStats stats)
    {
        if (_last is { } l && (at <= l.At || stats.PacketsReceived < l.Stats.PacketsReceived || stats.BytesSent < l.Stats.BytesSent))
        {
            _readings.Clear(); // the client connected again and the counters started over, or the clock was set back
            _last = null;
        }
        double bitsIn = 0, bitsOut = 0, seconds = 1;
        if (_last is { } previous)
        {
            seconds = (at - previous.At).TotalSeconds;
            bitsIn = Grown(stats.BytesReceived, previous.Stats.BytesReceived) * 8;
            bitsOut = Grown(stats.BytesSent, previous.Stats.BytesSent) * 8;
        }
        _last = (at, stats);
        _readings.Enqueue((at, stats));
        // Keep one reading from before the window, to compare with.
        while (_readings.Count > 2 && _readings.ElementAt(1).At <= at - Window)
        {
            _readings.Dequeue();
        }

        var first = _readings.Peek().Stats;
        var lost = Math.Max(0, (stats.PacketsLost ?? 0) - (first.PacketsLost ?? 0));
        var expected = Grown(stats.PacketsReceived, first.PacketsReceived) + lost;
        double? lossIn = expected >= EnoughPackets ? 100.0 * lost / expected : null;
        var sent = Grown(stats.PacketsSent, first.PacketsSent);
        // The client's own report, of the few seconds before it.
        double? lossOut = sent >= EnoughPackets && stats.RemoteFractionLost is { } fraction ? 100 * fraction : null;
        var loss = lossIn is null ? lossOut : lossOut is null ? lossIn : Math.Max(lossIn.Value, lossOut.Value);
        var roundTrip = stats.RoundTripSeconds * 1000;
        var quality = loss >= BadLossPercent || roundTrip >= BadRoundTripMs ? Quality.Bad
            : loss >= PoorLossPercent || roundTrip >= PoorRoundTripMs ? Quality.Poor
            : Quality.Good;
        return new QualityReading(quality, loss, roundTrip, bitsIn, bitsOut, bitsIn / seconds, bitsOut / seconds);
    }

    private static double Grown(ulong? now, ulong? before) => now is { } n && before is { } b && n > b ? n - b : 0;
}
