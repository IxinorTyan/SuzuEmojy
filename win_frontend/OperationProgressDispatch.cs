using System;
using System.Collections.Generic;
using System.Threading;

namespace SuzuEmojy.Windows;

// One UI delivery at a time, at most 30 per second. Batch rows retain independent
// final states instead of posting one dispatcher callback for every file/byte.
internal sealed class OperationProgressDispatch(Action<LibraryProgress> update, Func<bool> accepts) : IProgress<LibraryProgress>, IDisposable
{
    private readonly SynchronizationContext context = SynchronizationContext.Current ?? new SynchronizationContext();
    private readonly object sync = new();
    private readonly Dictionary<int, LibraryProgress> pending = new();
    private readonly HashSet<int> finished = [];
    private Timer? timer;
    private bool scheduled, stopped;

    public void Report(LibraryProgress value)
    {
        lock (sync)
        {
            if (stopped) return;
            int key = value.Row ?? -1;
            if (value.Row is not null && finished.Contains(key)) return;
            if (pending.TryGetValue(key, out var previous) && value.Name is null)
                value = value with { Name = previous.Name };
            pending[key] = value;
            if (value.Row is not null && value.Phase is "done" or "failed" or "cancelled") finished.Add(key);
            if (scheduled) return;
            scheduled = true;
            timer ??= new Timer(_ => context.Post(_ => Deliver(), null), null, Timeout.Infinite, Timeout.Infinite);
            timer.Change(33, Timeout.Infinite);
        }
    }

    private void Deliver()
    {
        LibraryProgress[] values;
        lock (sync)
        {
            if (stopped) return;
            values = new LibraryProgress[pending.Count]; pending.Values.CopyTo(values, 0);
            pending.Clear(); scheduled = false;
        }
        foreach (var value in values) if (accepts()) update(value);
    }

    public void Dispose()
    {
        lock (sync)
        {
            stopped = true;
            pending.Clear(); finished.Clear();
            timer?.Dispose(); timer = null;
        }
    }
}
