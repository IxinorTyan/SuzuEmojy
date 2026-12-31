using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SuzuEmojy.Windows;

internal abstract record ImportRequest(string Action, string? Category, int FileCount, bool ContainsFolder = false)
    : LibraryCommand(Action, Category: Category)
{
    internal bool IsBatch => ContainsFolder || FileCount > 1;
}

internal sealed record ImageImport(string[] Sources, string? Category = null, string? WeChatResourceId = null,
    bool ContainsFolder = false) : ImportRequest("import", Category, Sources.Length, ContainsFolder);
internal sealed record LinkImport(string Url, string? Category = null) : ImportRequest("import_link", Category, 0);
internal sealed record WeChatDropImport(WeChatDropFile[] Files, string? Category = null)
    : ImportRequest("wx_drag", Category, Files.Length);

// Owned by the dispatcher. Each caller can retain its source (including a temporary
// clipboard bitmap) until its own request, rather than the entire queue, settles.
internal sealed class ImportQueue(Func<ImportRequest, Task> run, Action<int> waitingChanged)
{
    private readonly Queue<(ImportRequest Request, TaskCompletionSource<bool> Completion)> pending = new();
    internal bool IsRunning { get; private set; }
    internal int WaitingCount => pending.Count;

    internal Task Enqueue(ImportRequest request)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending.Enqueue((request, completion));
        if (IsRunning) waitingChanged(WaitingCount);
        else _ = Drain();
        return completion.Task;
    }

    private async Task Drain()
    {
        IsRunning = true;
        try
        {
            while (pending.Count > 0)
            {
                var entry = pending.Dequeue();
                try
                {
                    waitingChanged(WaitingCount);
                    await run(entry.Request);
                    entry.Completion.TrySetResult(true);
                }
                catch (Exception error) { entry.Completion.TrySetException(error); }
            }
        }
        finally { IsRunning = false; }
    }
}
