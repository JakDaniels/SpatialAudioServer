// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SpatialAudioServer.Hosting;

/// <summary>
/// A thread that gives way to the rest of the server (the audio above all) when the processors are busy, and does one
/// piece of work at a time. Not the lowest priority there is: the work may hold a lock on the database for a moment, so
/// it must still get somewhere on a machine that is flat out.
/// <para>On Linux a new thread takes the priority of the one that starts it, for good. Handing a result over may make .NET
/// start a thread, and that one may come to start a room's audio threads. So a second thread, of normal priority, hands the
/// results over; for the same reason the work itself must not start threads or tasks.</para>
/// </summary>
public sealed partial class LowPriorityThread : IDisposable
{
    /// <summary>Linux: about a tenth of the processor time an ordinary thread gets when both want it.</summary>
    public const int Nice = 10;

    private readonly BlockingCollection<Action> _work = [];
    private readonly BlockingCollection<Action> _results = [];

    public LowPriorityThread(string name)
    {
        new Thread(Run) { IsBackground = true, Name = name }.Start();
        new Thread(HandOver) { IsBackground = true, Name = name + " results" }.Start();
    }

    /// <summary>
    /// Does <paramref name="work"/> on this thread, after what is already waiting. Cancelled while it waits, it is never
    /// started; once started it has to watch the token itself.
    /// </summary>
    public Task<T> RunAsync<T>(Func<T> work, CancellationToken cancel = default)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Add(() =>
        {
            if (cancel.IsCancellationRequested)
            {
                _results.Add(() => done.SetCanceled(cancel));
                return;
            }
            try
            {
                var result = work();
                _results.Add(() => done.SetResult(result));
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                _results.Add(() => done.SetCanceled(cancel));
            }
            catch (Exception ex)
            {
                _results.Add(() => done.SetException(ex));
            }
        }, CancellationToken.None);
        return done.Task.WaitAsync(cancel);
    }

    /// <summary>Finishes what is waiting, and stops.</summary>
    public void Dispose() => _work.CompleteAdding();

    private void Run()
    {
        if (OperatingSystem.IsLinux())
        {
            // .NET ignores Thread.Priority on Linux. There, "process" 0 is the calling thread alone.
            _ = SetPriority(0, 0, Nice);
        }
        else
        {
            Thread.CurrentThread.Priority = ThreadPriority.Lowest;
        }
        foreach (var work in _work.GetConsumingEnumerable())
        {
            work();
        }
        _results.CompleteAdding();
    }

    private void HandOver()
    {
        foreach (var result in _results.GetConsumingEnumerable())
        {
            result();
        }
    }

    [LibraryImport("libc", EntryPoint = "setpriority")]
    private static partial int SetPriority(int which, uint who, int priority);
}

/// <summary>
/// Where the admin pages' work is done, so that it never competes with the audio on equal terms. Searches of the event log
/// have their own thread: they may take seconds, and one at a time is enough; the dashboard does not wait for them.
/// </summary>
public sealed class AdminWork : IDisposable
{
    public LowPriorityThread Searches { get; } = new("admin searches");

    public LowPriorityThread Monitoring { get; } = new("load monitoring");

    public void Dispose()
    {
        Searches.Dispose();
        Monitoring.Dispose();
    }
}
