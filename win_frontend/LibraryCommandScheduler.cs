using System;
using System.Threading;
using System.Threading.Tasks;

namespace SuzuEmojy.Windows;

internal enum CommandLane { Library, Thumbnails, Inspector, Animation, ImportIndex }

// Every command starts on a worker, even when an async provider completes its
// first await synchronously. Preview traffic never queues ahead of library writes.
internal sealed class LibraryCommandScheduler
{
    private readonly SemaphoreSlim[] lanes = [new(1), new(1), new(1), new(1), new(1)];

    internal static CommandLane Lane(LibraryCommand command) => command switch
    {
        ImportIndexWarmup => CommandLane.ImportIndex,
        { Action: "qq_previews" or "tg_previews" or "wx_previews" } => CommandLane.Thumbnails,
        { Action: "qq_detail" or "tg_detail" or "wx_detail" } => CommandLane.Inspector,
        { Action: "preview_animation" } => CommandLane.Animation,
        _ => CommandLane.Library
    };

    internal Task<T> Run<T>(CommandLane lane, Func<Task<T>> execute, CancellationToken token) => Task.Run(async () =>
    {
        var gate = lanes[(int)lane];
        await gate.WaitAsync(token).ConfigureAwait(false);
        try { return await execute().ConfigureAwait(false); }
        finally { gate.Release(); }
    }, token);

    internal Task<T> Run<T>(CommandLane lane, Func<T> execute, CancellationToken token) =>
        Run(lane, () => Task.FromResult(execute()), token);

    internal async Task Drain(Action release)
    {
        int acquired = 0;
        try
        {
            foreach (var gate in lanes) { await gate.WaitAsync().ConfigureAwait(false); acquired++; }
            await Task.Run(release).ConfigureAwait(false);
        }
        finally { for (int i = acquired - 1; i >= 0; i--) lanes[i].Release(); }
    }
}
