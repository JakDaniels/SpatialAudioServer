// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Data.Sqlite;
using SpatialAudioServer.Storage;

namespace SpatialAudioServer.Monitoring;

/// <summary>A stretch of the history, as graphs take it: one entry per point in every list.</summary>
/// <param name="Step">Seconds each point covers.</param>
/// <param name="At">When each point starts, Unix seconds. Times the server was not running have no points.</param>
/// <param name="Metrics">By <see cref="LoadMetric.Key"/>.</param>
/// <param name="Starts">When the server started within it, Unix seconds.</param>
public sealed record LoadSeries(
    int Step, long From, long To, IReadOnlyList<long> At, IReadOnlyDictionary<string, LoadSeriesValues> Metrics, IReadOnlyList<long> Starts);

public sealed record LoadSeriesValues(IReadOnlyList<double?> Average, IReadOnlyList<double?> Highest);

/// <param name="At">When the point with it starts, Unix seconds.</param>
/// <param name="Step">Seconds that point covers.</param>
public sealed record LoadPeak(double Value, long At, int Step);

/// <summary>
/// The load over time, in the manner of RRDtool: the last day in steps of 10 s, a month in steps of 5 minutes and two years
/// in hours, so it never grows beyond a fixed size. Every step keeps the average and the highest value; with the average
/// alone, a one-minute spike would vanish from the longer graphs. Readings are kept in memory and written once a minute
/// (<see cref="Flush"/>), or when the history is read. A coarser step is always worked out again from the finer ones in
/// the database, so a restart in the middle of it loses nothing.
/// </summary>
public sealed class LoadHistory(Database database, TimeProvider time)
{
    /// <param name="Step">Seconds each row covers.</param>
    /// <param name="Rows">How many are kept.</param>
    public sealed record Level(int Step, int Rows);

    /// <summary>Finest first; each is made from the one before it.</summary>
    public static readonly IReadOnlyList<Level> Levels = [new(10, 8640), new(300, 8640), new(3600, 17520)];

    /// <summary>The stretches a graph can show: how long, and the step of its points (about 300 to 400 of them).</summary>
    private static readonly Dictionary<string, (int Span, int Step)> Ranges = new(StringComparer.Ordinal)
    {
        ["hour"] = (3600, 10),
        ["day"] = (86400, 300),
        ["week"] = (7 * 86400, 1800),
        ["month"] = (30 * 86400, 7200),
        ["year"] = (365 * 86400, 86400),
    };

    private static readonly string[] Columns = [.. LoadMetric.All.SelectMany(m => new[] { m.Column, m.Column + "_max" })];

    /// <summary>Unwritten readings kept while the database cannot be written: an hour's.</summary>
    private const int MaxPending = 360;

    private readonly Lock _lock = new();
    private readonly SortedDictionary<long, LoadSample> _pending = [];

    public static IEnumerable<string> RangeNames => Ranges.Keys;

    /// <summary>Adds the reading of the ten seconds that ended at <paramref name="at"/> (or a moment after).</summary>
    public void Add(DateTimeOffset at, LoadSample sample)
    {
        lock (_lock)
        {
            _pending[Start(at.ToUnixTimeSeconds(), Levels[0].Step) - Levels[0].Step] = sample;
            if (_pending.Count > MaxPending)
            {
                _pending.Remove(_pending.Keys.First());
            }
        }
    }

    /// <summary>Writes what was added since the last time, brings the coarser levels up to date and drops the oldest rows.</summary>
    public void Flush()
    {
        lock (_lock)
        {
            if (_pending.Count == 0)
            {
                return;
            }
            using var connection = database.Open();
            using var transaction = connection.BeginTransaction();
            Write(connection, transaction);
            var touched = _pending.Keys.ToList();
            for (var level = 1; level < Levels.Count; level++)
            {
                touched = [.. touched.Select(t => Start(t, Levels[level].Step)).Distinct()];
                foreach (var start in touched)
                {
                    RollUp(connection, transaction, Levels[level - 1].Step, Levels[level].Step, start);
                }
            }
            foreach (var level in Levels)
            {
                // By number, not by age: were the clock to jump years ahead, "older than a day" would be everything.
                Run(connection, transaction,
                    "DELETE FROM load_history WHERE step = $step AND at <= " +
                    "(SELECT at FROM load_history WHERE step = $step ORDER BY at DESC LIMIT 1 OFFSET $rows)",
                    ("$step", level.Step), ("$rows", level.Rows));
            }
            transaction.Commit();
            _pending.Clear();
        }
    }

    /// <summary>A stretch up to now ("hour", "day", "week", "month" or "year"), or null for any other name.</summary>
    public LoadSeries? Read(string range)
    {
        if (!Ranges.TryGetValue(range, out var wanted))
        {
            return null;
        }
        Flush();
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var from = Start(now - wanted.Span, wanted.Step);
        // The finest level that goes back far enough.
        var level = Levels.First(l => (long)l.Step * l.Rows >= wanted.Span && wanted.Step % l.Step == 0 && l.Step * 30 >= wanted.Step || l == Levels[^1]);
        using var connection = database.Open();
        using var command = connection.Command(
            $"SELECT at / $points * $points AS point, {Combine()} FROM load_history " +
            "WHERE step = $step AND at >= $from AND at <= $now GROUP BY point ORDER BY point",
            ("$points", wanted.Step), ("$step", level.Step), ("$from", from), ("$now", now));
        var at = new List<long>();
        var average = LoadMetric.All.Select(_ => new List<double?>()).ToList();
        var highest = LoadMetric.All.Select(_ => new List<double?>()).ToList();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                at.Add(reader.GetInt64(0));
                for (var i = 0; i < LoadMetric.All.Count; i++)
                {
                    average[i].Add(Number(reader, 1 + 2 * i));
                    highest[i].Add(Number(reader, 2 + 2 * i));
                }
            }
        }
        return new LoadSeries(wanted.Step, from, now, at,
            LoadMetric.All.Select((m, i) => (m.Key, Values: new LoadSeriesValues(average[i], highest[i]))).ToDictionary(v => v.Key, v => v.Values),
            Starts(connection, from));
    }

    /// <summary>The highest value of each metric since <paramref name="since"/>, and when (the first time it was reached).</summary>
    public IReadOnlyDictionary<string, LoadPeak> Highest(DateTimeOffset since)
    {
        Flush();
        var now = time.GetUtcNow();
        var level = Levels.FirstOrDefault(l => (now - since).TotalSeconds <= (long)l.Step * l.Rows) ?? Levels[^1];
        var peaks = new Dictionary<string, LoadPeak>();
        using var connection = database.Open();
        foreach (var metric in LoadMetric.All)
        {
            using var command = connection.Command(
                $"SELECT {metric.Column}_max, at FROM load_history WHERE step = $step AND at >= $from AND at <= $now " +
                $"AND {metric.Column}_max IS NOT NULL ORDER BY {metric.Column}_max DESC, at LIMIT 1",
                ("$step", level.Step), ("$from", Start(since.ToUnixTimeSeconds(), level.Step)), ("$now", now.ToUnixTimeSeconds()));
            using var reader = command.ExecuteReader();
            if (reader.Read())
            {
                peaks[metric.Key] = new LoadPeak(Round(reader.GetDouble(0)), reader.GetInt64(1), level.Step);
            }
        }
        return peaks;
    }

    private void Write(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT OR REPLACE INTO load_history (step, at, samples, {string.Join(", ", Columns)}) " +
            $"VALUES ({Levels[0].Step}, $at, 1, {string.Join(", ", Columns.Select(c => "$" + c))})";
        foreach (var (start, sample) in _pending)
        {
            var values = sample.Values;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$at", start);
            for (var i = 0; i < values.Length; i++)
            {
                command.Parameters.AddWithValue("$" + LoadMetric.All[i].Column, (object?)values[i] ?? DBNull.Value);
                command.Parameters.AddWithValue("$" + LoadMetric.All[i].Column + "_max", (object?)values[i] ?? DBNull.Value);
            }
            command.ExecuteNonQuery();
        }
    }

    private static void RollUp(SqliteConnection connection, SqliteTransaction transaction, int finer, int step, long start) =>
        Run(connection, transaction,
            $"INSERT OR REPLACE INTO load_history (step, at, samples, {string.Join(", ", Columns)}) " +
            $"SELECT $step, $start, SUM(samples), {Combine()} FROM load_history " +
            "WHERE step = $finer AND at >= $start AND at < $start + $step HAVING COUNT(*) > 0",
            ("$finer", finer), ("$step", step), ("$start", start));

    /// <summary>Several rows as one: the average of the averages by how much time each stands for, and the highest highest.</summary>
    private static string Combine() => string.Join(", ", LoadMetric.All.Select(m =>
        $"SUM({m.Column} * samples) / SUM(CASE WHEN {m.Column} IS NOT NULL THEN samples END), MAX({m.Column}_max)"));

    private static void Run(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string, object?)[] parameters)
    {
        using var command = connection.Command(sql, parameters);
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    private static List<long> Starts(SqliteConnection connection, long from)
    {
        using var command = connection.Command("SELECT at FROM events WHERE kind = 'server.started' AND +at >= $from ORDER BY id",
            ("$from", StoreHelpers.ToDb(DateTimeOffset.FromUnixTimeSeconds(from))));
        using var reader = command.ExecuteReader();
        var starts = new List<long>();
        while (reader.Read())
        {
            starts.Add(StoreHelpers.FromDb(reader.GetString(0)).ToUnixTimeSeconds());
        }
        return starts;
    }

    private static long Start(long seconds, int step) => seconds / step * step;

    private static double? Number(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : Round(reader.GetDouble(column));

    /// <summary>Two decimals are plenty for a graph, and keep the reply small.</summary>
    private static double Round(double value) => Math.Round(value, 2);
}
