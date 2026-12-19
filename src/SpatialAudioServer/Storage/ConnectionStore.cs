// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Serialization;
using SpatialAudioServer.Api;
using SpatialAudioServer.Monitoring;
using static SpatialAudioServer.Storage.StoreHelpers;

namespace SpatialAudioServer.Storage;

/// <summary>The programs that have used the control API, and the keys refused, as last written by <see cref="Connections"/>.</summary>
public sealed class ConnectionStore(Database database, ILogger<ConnectionStore> log)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public IReadOnlyList<ConnectionRecord> All()
    {
        using var connection = database.Open();
        using var command = connection.Command("SELECT id, data FROM connections");
        using var reader = command.ExecuteReader();
        var all = new List<ConnectionRecord>();
        while (reader.Read())
        {
            try
            {
                all.Add(JsonSerializer.Deserialize<ConnectionRecord>(reader.GetString(1), Json)!);
            }
            catch (JsonException ex)
            {
                log.LogWarning(ex, "Connection {Id} in the database cannot be read; left out", reader.GetString(0));
            }
        }
        return all;
    }

    public IReadOnlyList<RefusedKey> Refused()
    {
        using var connection = database.Open();
        using var command = connection.Command("SELECT address, reason, label, first_at, last_at, requests FROM refused_keys");
        using var reader = command.ExecuteReader();
        var all = new List<RefusedKey>();
        while (reader.Read())
        {
            all.Add(new RefusedKey(reader.GetString(0), Enum.Parse<KeyRefusal>(reader.GetString(1)),
                reader.GetString(2) is { Length: > 0 } label ? label : null, FromDb(reader.GetString(3)), FromDb(reader.GetString(4)), reader.GetInt64(5)));
        }
        return all;
    }

    /// <summary>All in one transaction, so that the database is busy for one moment only.</summary>
    public void Save(IReadOnlyList<ConnectionRecord> changed, IReadOnlyList<Guid> gone, IReadOnlyList<RefusedKey> refused, IReadOnlyList<RefusedKey> refusedGone)
    {
        if (changed.Count + gone.Count + refused.Count + refusedGone.Count == 0)
        {
            return;
        }
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        void Run(string sql, params (string, object?)[] values)
        {
            using var command = connection.Command(sql, values);
            command.Transaction = transaction;
            command.ExecuteNonQuery();
        }
        foreach (var record in changed)
        {
            Run("INSERT INTO connections (id, last_seen, data) VALUES ($id, $seen, $data) " +
                "ON CONFLICT (id) DO UPDATE SET last_seen = excluded.last_seen, data = excluded.data",
                ("$id", record.Id.ToString()), ("$seen", ToDb(record.LastSeen)), ("$data", JsonSerializer.Serialize(record, Json)));
        }
        foreach (var id in gone)
        {
            Run("DELETE FROM connections WHERE id = $id", ("$id", id.ToString()));
        }
        foreach (var key in refusedGone)
        {
            Run("DELETE FROM refused_keys WHERE address = $address AND reason = $reason AND label = $label",
                ("$address", key.Address), ("$reason", key.Reason.ToString()), ("$label", key.KeyLabel ?? ""));
        }
        foreach (var key in refused)
        {
            Run("INSERT INTO refused_keys (address, reason, label, first_at, last_at, requests) VALUES ($address, $reason, $label, $first, $last, $requests) " +
                "ON CONFLICT (address, reason, label) DO UPDATE SET last_at = excluded.last_at, requests = excluded.requests",
                ("$address", key.Address), ("$reason", key.Reason.ToString()), ("$label", key.KeyLabel ?? ""),
                ("$first", ToDb(key.FirstAt)), ("$last", ToDb(key.LastAt)), ("$requests", key.Requests));
        }
        transaction.Commit();
    }
}
