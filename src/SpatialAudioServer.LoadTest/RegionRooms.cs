// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Net.Http.Json;
using System.Text.Json;
using SpatialAudioServer.Rooms;

namespace SpatialAudioServer.LoadTest;

/// <summary>
/// Ground on a parcel grid, as the OpenSim module publishes it (os-webrtc-sas SasParcelMaps): <c>bitmap</c> (base64; cell
/// (x, y) is bit <c>k % 8</c>, least significant first, of byte <c>k / 8</c>, where <c>k = y * width + x</c>), <c>width</c>
/// and <c>height</c> in cells and <c>cell</c> metres, from the region's south-west corner.
/// </summary>
public sealed record CellMap(byte[] Bits, int Width, int Height, double Cell)
{
    public static CellMap? From(JsonElement map)
    {
        if (map.ValueKind != JsonValueKind.Object || !map.TryGetProperty("bitmap", out var bitmap) || bitmap.GetString() is not { } text
            || !map.TryGetProperty("width", out var w) || !map.TryGetProperty("height", out var h) || !map.TryGetProperty("cell", out var c))
        {
            return null;
        }
        try
        {
            return new CellMap(Convert.FromBase64String(text), w.GetInt32(), h.GetInt32(), c.GetDouble());
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Whether the cell holding region-local (x, y) is set.</summary>
    public bool Contains(double x, double y)
    {
        var cx = (int)Math.Floor(x / Cell);
        var cy = (int)Math.Floor(y / Cell);
        if (cx < 0 || cy < 0 || cx >= Width || cy >= Height)
        {
            return false;
        }
        var k = cy * Width + cx;
        return k / 8 < Bits.Length && (Bits[k / 8] & (1 << (k % 8))) != 0;
    }
}

/// <summary>A room bots can be put in: its id and name.</summary>
public sealed record BotRoom(Guid Id, string Name);

/// <summary>
/// A region's voice rooms, for putting each bot in the room a viewer standing where it does would be in (as the OpenSim
/// module does for avatars): the room of the parcel under it when that parcel has its own voice channel, else the
/// region's; none where voice is off. From the maps the module publishes in the rooms' metadata.
/// </summary>
public sealed class RegionRooms(BotRoom region, RoomRegion corner, CellMap? voiceOff, IReadOnlyList<(BotRoom Room, CellMap Map)> parcels)
{
    public BotRoom Region { get; } = region;

    public IReadOnlyList<(BotRoom Room, CellMap Map)> Parcels { get; } = parcels;

    public bool HasVoiceOff => voiceOff is not null;

    /// <summary>Every room of the region (the region's first).</summary>
    public IEnumerable<BotRoom> All => [Region, .. Parcels.Select(p => p.Room)];

    /// <summary>The room for a bot at <paramref name="position"/> (global metres), or null where voice is off.</summary>
    public BotRoom? RoomAt(Vec3 position)
    {
        double x = position.X - corner.X, y = position.Y - corner.Y;
        if (voiceOff?.Contains(x, y) == true)
        {
            return null;
        }
        foreach (var (room, map) in Parcels)
        {
            if (map.Contains(x, y))
            {
                return room;
            }
        }
        return Region;
    }

    /// <summary>
    /// The region's rooms when <paramref name="info"/> (GET /api/rooms/{id}) is an OpenSim region's room
    /// (<c>region:&lt;uuid&gt;</c>) with its corner in the metadata; otherwise null (bots stay in that room).
    /// </summary>
    public static async Task<RegionRooms?> LoadAsync(HttpClient http, Guid roomId, JsonElement info, JsonSerializerOptions json)
    {
        if (!info.TryGetProperty("externalId", out var ext) || ext.GetString() is not { } externalId
            || !externalId.StartsWith("region:", StringComparison.Ordinal) || RoomRegion.From(info) is not { } corner)
        {
            return null;
        }
        var regionId = externalId["region:".Length..];
        var metadata = info.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object ? m : default;
        var voiceOff = metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("voiceOff", out var off) ? CellMap.From(off) : null;
        var rooms = await http.GetFromJsonAsync<JsonElement>("api/rooms", json);
        var parcels = new List<(BotRoom, CellMap)>();
        foreach (var room in rooms.EnumerateArray())
        {
            if (room.TryGetProperty("externalId", out var e) && e.GetString() is { } id
                && id.StartsWith($"parcel:{regionId}:", StringComparison.OrdinalIgnoreCase)
                && room.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object
                && meta.TryGetProperty("parcel", out var parcel) && CellMap.From(parcel) is { } map)
            {
                parcels.Add((new BotRoom(room.GetProperty("id").GetGuid(), room.GetProperty("name").GetString() ?? id), map));
            }
        }
        return new RegionRooms(new BotRoom(roomId, info.GetProperty("name").GetString() ?? externalId), corner, voiceOff, parcels);
    }
}
