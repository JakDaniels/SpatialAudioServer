// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

namespace SpatialAudioServer.Monitoring;

/// <summary>What the load history records, in the order of a <see cref="LoadSample"/>'s values.</summary>
/// <param name="Key">Its name in the API.</param>
/// <param name="Column">Its average's column in <c>load_history</c>; the highest value is in <c>{Column}_max</c>.</param>
public sealed record LoadMetric(string Key, string Column)
{
    public static readonly IReadOnlyList<LoadMetric> All =
    [
        new("cpu", "cpu"),
        new("machineCpu", "machine_cpu"),
        new("memory", "memory"),
        new("people", "people"),
        new("talking", "talking"),
        new("rooms", "rooms"),
        new("netIn", "net_in"),
        new("netOut", "net_out"),
        new("poor", "poor"),
    ];
}

/// <summary>One reading. A value is null when it could not be measured.</summary>
/// <param name="Cpu">The server's share of the whole machine's processors, percent.</param>
/// <param name="MachineCpu">Everything's share of them, percent.</param>
/// <param name="Memory">The server's working set, bytes.</param>
/// <param name="Rooms">Rooms with someone in them.</param>
/// <param name="NetIn">Voice from the clients, bits per second (the audio itself, without network overhead).</param>
/// <param name="Poor">Share of the people connected whose connection is poor, bad or failed, percent (null: nobody is).</param>
public sealed record LoadSample(
    double? Cpu, double? MachineCpu, double? Memory, double? People, double? Talking, double? Rooms,
    double? NetIn, double? NetOut, double? Poor)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public double?[] Values => [Cpu, MachineCpu, Memory, People, Talking, Rooms, NetIn, NetOut, Poor];
}
