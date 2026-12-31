using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SuzuEmojy.Windows;
using SuzuEmojy.Windows.Controls;

internal static class ImportFrameworkTests
{
    internal static async Task Run(string output)
    {
        await Scheduler();
        await CommandEntry(output);
        await Progress();
        await MediaLifetime(output);
        Console.WriteLine("Import framework passed: worker-only commands, independent bounded preview lanes, cancellable queues, drain, coalesced progress with preserved batch finals, and source/page preview cancellation.");
    }

    private static async Task CommandEntry(string output)
    {
        int ui = Environment.CurrentManagedThreadId;
        using var provider = new SuzuEmojy.Windows.WeChat.WeChatStickerOperations(discover: _ =>
        {
            Require(Environment.CurrentManagedThreadId != ui, "LibraryCommands bypassed worker dispatch.");
            Thread.Sleep(120);
            return [];
        });
        var commands = new LibraryCommands(output, Path.Combine(output, "command-entry"), provider);
        int ticks = 0;
        var heartbeat = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(10) };
        heartbeat.Tick += (_, _) => ticks++;
        heartbeat.Start();
        try
        {
            var response = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Discover), false);
            Require(response.Result.Error is null && ticks >= 3, "Actual provider discovery blocked the UI.");
        }
        finally { heartbeat.Stop(); await commands.ReleaseWeChat(); }
    }

    private static async Task Scheduler()
    {
        var scheduler = new LibraryCommandScheduler();
        int ui = Environment.CurrentManagedThreadId, ticks = 0;
        var heartbeat = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(10) };
        heartbeat.Tick += (_, _) => ticks++;
        heartbeat.Start();
        try
        {
            // Cached HTTP/async providers can complete synchronously, so the
            // prefix before their first await must also be off the dispatcher.
            var blocked = scheduler.Run(CommandLane.Library, () =>
            {
                Require(Environment.CurrentManagedThreadId != ui, "Command ran on the UI thread.");
                Thread.Sleep(180);
                return Task.FromResult(7);
            }, CancellationToken.None);
            Require(await blocked == 7 && ticks >= 3, "UI heartbeat stopped during synchronous provider work.");
            var entered = NewCompletion<bool>(); var release = NewCompletion<bool>();
            var active = scheduler.Run(CommandLane.Library, async () => { entered.SetResult(true); await release.Task; return 1; }, CancellationToken.None);
            await entered.Task;
            using var cancelled = new CancellationTokenSource();
            bool queuedRan = false;
            var queued = scheduler.Run(CommandLane.Library, () => { queuedRan = true; return 2; }, cancelled.Token);
            cancelled.Cancel();
            try { await queued; throw new Exception("Queued command ignored cancellation."); }
            catch (OperationCanceledException) { }
            Require(!queuedRan, "Cancelled queued command executed.");
            foreach (var (tiles, detail) in new (LibraryCommand, LibraryCommand)[]
            {
                (new CacheCommand(CacheSource.Qq, CacheOperation.Previews), new CacheCommand(CacheSource.Qq, CacheOperation.Detail)),
                (new CacheCommand(CacheSource.WeChat, CacheOperation.Previews), new CacheCommand(CacheSource.WeChat, CacheOperation.Detail)),
                (new TelegramCommand(TelegramOperation.Previews), new TelegramCommand(TelegramOperation.Detail))
            })
            {
                var previews = LibraryCommandScheduler.Lane(tiles);
                Require(previews == CommandLane.Thumbnails &&
                    LibraryCommandScheduler.Lane(detail) == CommandLane.Inspector, "Provider bypassed shared lanes.");
                Require(await scheduler.Run(previews, () => 3, CancellationToken.None) == 3,
                    "Preview was blocked behind a library write.");
            }
            var thumbnailEntered = NewCompletion<bool>(); var releaseThumbnail = NewCompletion<bool>();
            var firstThumbnail = scheduler.Run(CommandLane.Thumbnails, async () =>
            {
                thumbnailEntered.SetResult(true); await releaseThumbnail.Task; return 1;
            }, CancellationToken.None);
            await thumbnailEntered.Task;
            bool secondThumbnailRan = false;
            var secondThumbnail = scheduler.Run(CommandLane.Thumbnails, () => { secondThumbnailRan = true; return 2; }, CancellationToken.None);
            await Task.Delay(40);
            Require(!secondThumbnailRan && await scheduler.Run(CommandLane.Inspector, () => 3, CancellationToken.None) == 3,
                "Thumbnail requests were unbounded or blocked the inspector lane.");
            bool disposed = false;
            var drain = scheduler.Drain(() => disposed = true);
            Require(!drain.IsCompleted && !disposed, "Provider released while commands remained active.");
            release.SetResult(true); await active;
            await Task.Delay(40);
            Require(!disposed, "Provider released while a preview remained active.");
            releaseThumbnail.SetResult(true); await firstThumbnail; await secondThumbnail; await drain;
            Require(disposed && await scheduler.Run(CommandLane.Library, () => 4, CancellationToken.None) == 4, "Scheduler leaked a lane.");
        }
        finally { heartbeat.Stop(); }
    }

    private static async Task Progress()
    {
        var scope = new OperationScope();
        var delivered = new List<LibraryProgress>();
        using (var operation = scope.Begin(LeavePolicy.CancelAndWait))
        {
            var progress = operation.Progress(delivered.Add);
            await Task.Run(() =>
            {
                for (int i = 0; i < 100000; i++) progress.Report(new("import", i, 100000, null));
                for (int row = 0; row < 24; row++)
                {
                    progress.Report(new("parsed", 0, 2, null, Row: row, Name: "pack-" + row));
                    progress.Report(new("download", 1, 2, null, Row: row));
                    progress.Report(new("done", 2, 2, "saved", Row: row));
                    progress.Report(new("download", 1, 2, "late", Row: row));
                }
                progress.Report(new("import", 100000, 100000, "finished"));
            });
            await Until(() => delivered.Any(p => p.Detail == "finished") && delivered.Count(p => p.Phase == "done") == 24);
            Require(delivered.Count < 150 && !delivered.Any(p => p.Detail == "late"), "Progress flooded the dispatcher or lost final rows.");
            Require(delivered.Where(p => p.Phase == "done").All(p => p.Name == "pack-" + p.Row), "Coalescing lost batch titles.");
            int count = delivered.Count;
            progress.Report(new("import", 1, 1, "after stop")); operation.StopReporting();
            await Task.Delay(80);
            Require(delivered.Count == count, "Stopped operation delivered late callbacks.");
        }
        using var read = scope.Begin(LeavePolicy.CancelOnLeave);
        var readProgress = read.Progress(delivered.Add);
        int before = delivered.Count;
        readProgress.Report(new("scan", 1, 1, "cancelled")); scope.RequestCancel();
        await Task.Delay(80);
        Require(delivered.Count == before, "Departed read updated the UI.");
    }

    private static async Task MediaLifetime(string output)
    {
        foreach (string prefix in new[] { "qq", "tg", "wx" })
        {
            int previewEntered = 0, previewCancelled = 0;
            var empty = new LibraryResult(0, 0, 0, null, null, null, null);
            var fixture = await LibrarySnapshot.ReadAsync(Path.Combine(output, "media-fixture"));
            var page = new ExternalStickerPage(prefix == "tg", new FluentMenuPalette(fixture),
                async (command, _, token, _) =>
                {
                    Require(prefix switch
                    {
                        "qq" => command is CacheCommand { Source: CacheSource.Qq },
                        "wx" => command is CacheCommand { Source: CacheSource.WeChat },
                        _ => command is TelegramCommand
                    }, "A media request was routed to the wrong provider.");
                    if (command is CacheCommand { Operation: CacheOperation.Discover })
                        return (empty with { Sources = [new("fixture", [new("all", "all")])], Destination = Path.GetTempPath() }, null);
                    if (command is CacheCommand { Operation: CacheOperation.Scan } or TelegramCommand { Operation: TelegramOperation.Parse })
                        return (empty with { Items = Enumerable.Range(0, 50).Select(i => new ExternalSticker("id_" + i, i, "fixture", Width: 80, Height: 80)).ToArray() }, null);
                    if (command is CacheCommand { Operation: CacheOperation.Previews } or TelegramCommand { Operation: TelegramOperation.Previews })
                    {
                        previewEntered++;
                        try { await Task.Delay(Timeout.Infinite, token); }
                        catch (OperationCanceledException) { previewCancelled++; throw; }
                    }
                    return (empty, null);
                }, (_, _) => { }, _ => null, [], null, wechat: prefix == "wx");
            var host = new Grid { Width = 860, Height = 590, Children = { page } };
            host.SetValue(FluentMotion.DisabledProperty, true);
            page.Measure(new Size(860, 590)); page.Arrange(new Rect(0, 0, 860, 590)); page.UpdateLayout();
            if (prefix == "tg")
            {
                var field = page.Options.Children.OfType<StackPanel>().SelectMany(panel => panel.Children.OfType<TextBox>()).First();
                field.Text = "https://t.me/addstickers/test";
                await page.Parse();
            }
            else { await page.Discover(null); await page.Scan(); }
            page.UpdateLayout();
            await Until(() => previewEntered == 1);
            if (prefix == "tg") await page.Parse(); else await page.Scan();
            await Until(() => previewCancelled == 1 && previewEntered == 2);
            page.SuspendMedia(true);
            await Until(() => previewCancelled == 2);
            page.SuspendMedia(false);
            await Until(() => previewEntered == 3);
            page.Leave();
            await Until(() => previewCancelled == 3);
        }
    }

    private static TaskCompletionSource<T> NewCompletion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task Until(Func<bool> ready)
    {
        var end = DateTime.UtcNow.AddSeconds(12);
        while (!ready()) { if (DateTime.UtcNow >= end) throw new TimeoutException("Import framework condition timed out."); await Task.Delay(10); }
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
