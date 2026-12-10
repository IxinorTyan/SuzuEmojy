using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SuzuEmojy.Windows.Desktop;

// Dispatcher-owned. One memory scan at a time, with the current drag ahead of
// background accounts that have not started yet. Does not limit account count.
internal sealed class WeChatPreparationQueue
{
    private sealed record Work(int Process, Func<Task> Run, TaskCompletionSource<bool> Done);
    private readonly List<Work> pending = new();
    private bool running;
    private int preferred;

    internal void Prefer(int process) => preferred = process;

    internal Task Enqueue(int process, Func<Task> run)
    {
        var existing = pending.FirstOrDefault(work => work.Process == process);
        if (existing is not null) return existing.Done.Task;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending.Add(new(process, run, done));
        if (!running) _ = Drain();
        return done.Task;
    }

    internal void Remove(int process)
    {
        foreach (var work in pending.Where(work => work.Process == process).ToArray())
        {
            pending.Remove(work);
            work.Done.TrySetCanceled();
        }
    }

    internal void Clear()
    {
        foreach (var work in pending) work.Done.TrySetCanceled();
        pending.Clear();
    }

    private async Task Drain()
    {
        running = true;
        try
        {
            while (pending.Count > 0)
            {
                var work = pending.FirstOrDefault(item => item.Process == preferred) ?? pending[0];
                pending.Remove(work);
                try { await work.Run(); work.Done.TrySetResult(true); }
                catch (OperationCanceledException) { work.Done.TrySetCanceled(); }
                catch (Exception error) { work.Done.TrySetException(error); }
            }
        }
        finally { running = false; }
    }
}
