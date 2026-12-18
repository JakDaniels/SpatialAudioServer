// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Options;
using SpatialAudioServer.Configuration;
using SpatialAudioServer.Storage;

namespace SpatialAudioServer.Hosting;

/// <summary>
/// Deletes events older than Storage:KeepEventsFor, once a day: a little at a time, so that nothing else waits long for
/// the database.
/// </summary>
internal sealed class EventLogTrimmer(
    ActivityLog activity, AdminWork work, IOptions<StorageOptions> options, TimeProvider time, ILogger<EventLogTrimmer> log) : BackgroundService
{
    private const int Batch = 1000;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var keep = options.Value.KeepEventsFor;
        if (keep <= TimeSpan.Zero)
        {
            return; // for ever
        }
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), time, stoppingToken); // the start-up is busy enough
            while (true)
            {
                try
                {
                    var before = time.GetUtcNow() - keep;
                    int deleted, total = 0;
                    while ((deleted = await work.Monitoring.RunAsync(() => activity.DeleteEvents(before, Batch), stoppingToken)) > 0)
                    {
                        total += deleted;
                        await Task.Delay(TimeSpan.FromMilliseconds(200), time, stoppingToken);
                    }
                    if (total > 0)
                    {
                        log.LogInformation("Deleted {Count} events from before {Before:d} (Storage:KeepEventsFor)", total, before);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Deleting old events failed");
                }
                await Task.Delay(TimeSpan.FromDays(1), time, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }
}
