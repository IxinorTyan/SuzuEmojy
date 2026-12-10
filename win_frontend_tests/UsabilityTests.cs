using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SuzuEmojy.Windows;
using SuzuEmojy.Windows.Controls;

internal static class UsabilityTests
{
    internal static async Task Run(string repo, string output)
    {
        string root = Directory.CreateDirectory(Path.Combine(output, "usability-" + Guid.NewGuid().ToString("N"))).FullName;
        string fixture = Path.Combine(root, "fixture"); NativeGalleryFixture.Create(fixture, 180, dark: false);
        var categories = Enumerable.Range(0, 50).ToDictionary(i => "Folder" + i.ToString("D2"), _ => Array.Empty<string>());
        File.WriteAllText(Path.Combine(fixture, "data", "categories.json"), JsonSerializer.Serialize(categories));
        var library = await LibrarySnapshot.ReadAsync(Path.Combine(fixture, "data"));
        await ImportProgress(repo, root, library);
        await Reordering(repo, root, library);
        await MenuEdges(repo, root);
        Console.WriteLine("Usability passed: shared single/batch/source import progress, waiting, cancellation and terminal feedback; stationary edge scrolling, virtualized gallery drop persistence, category scrolling, direction/center/leave/reset/hidden-window cleanup; single/multiple menu edge moves with optimistic display and persisted ordering.");
    }

    private static async Task MenuEdges(string repo, string root)
    {
        string fixture = Path.Combine(root, "menus"); NativeGalleryFixture.Create(fixture, 18, dark: false);
        string data = Path.Combine(fixture, "data");
        var window = new MainWindow(await LibrarySnapshot.ReadAsync(data), true, new LibraryCommands(repo, data));
        window.Show();
        try
        {
            await Pump(window);
            var item = window.Gallery.Items[5];
            await Move([item], "移到最前");
            Require(window.Gallery.Items[0].Path == item.Path, "Single-image menu move did not reach the front.");
            await Move([item], "移到最后");
            Require(window.Gallery.Items.Last().Path == item.Path, "Single-image menu move did not reach the back.");
            var selected = window.Gallery.Items.Skip(2).Take(2).ToArray();
            typeof(MainWindow).GetMethod("SetSelection", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [true]);
            var picked = Field<HashSet<Sticker>>(window, "selected");
            foreach (var photo in selected.Reverse()) picked.Add(photo);
            await Move(selected, "移到最前");
            Require(window.Gallery.Items.Take(2).Select(photo => photo.Path).SequenceEqual(selected.Select(photo => photo.Path)),
                "Multiple-menu front move did not preserve the library's selected-image order.");
            await Move(selected, "移到最后");
            Require(window.Gallery.Items.Skip(window.Gallery.Items.Count - 2).Select(photo => photo.Path).SequenceEqual(selected.Select(photo => photo.Path)),
                "Multiple-menu back move did not preserve selected-image order.");
            Require(picked.Count == 2 && window.GalleryNotice.Visibility == Visibility.Collapsed && window.BusyProgress.Visibility == Visibility.Collapsed,
                "Edge-menu ordering lost selection or announced a quiet ordering write.");
            typeof(MainWindow).GetMethod("SetSelection", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [false]);
            window.Categories.Children.OfType<Button>().Single(button => Equals(button.ToolTip, "收藏"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Pump(window);
            Require(window.Gallery.Items.Count == 6, "Edge-menu fixture did not enter a filtered category.");
            var filtered = window.Gallery.Items[2];
            await Move([filtered], "移到最前");
            await Move([filtered], "移到最后");

            async Task Move(Sticker[] photos, string label)
            {
                var menu = window.Gallery.ContextMenuFor!(photos[0])!;
                var rows = menu.Items.OfType<MenuItem>().ToArray();
                Require(rows.Count(row => Equals(row.Header, "移到最前")) == 1 && rows.Count(row => Equals(row.Header, "移到最后")) == 1,
                    "Single and multiple image menus must both expose each edge command exactly once.");
                var before = window.Gallery.Items.Select(photo => photo.Path).ToArray();
                var set = new HashSet<string>(photos.Select(photo => photo.Path), LibraryImagePaths.Comparer);
                string[] expected = label == "移到最前" ? before.Where(set.Contains).Concat(before.Where(path => !set.Contains(path))).ToArray()
                    : before.Where(path => !set.Contains(path)).Concat(before.Where(set.Contains)).ToArray();
                string[] full = (await LibrarySnapshot.ReadAsync(data)).Images.Select(photo => photo.Path).ToArray();
                string[] stored = label == "移到最前" ? full.Where(set.Contains).Concat(full.Where(path => !set.Contains(path))).ToArray()
                    : full.Where(path => !set.Contains(path)).Concat(full.Where(set.Contains)).ToArray();
                var changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Changed(LibrarySnapshot _) => changed.TrySetResult(true);
                window.LibraryChanged += Changed;
                try
                {
                    rows.Single(row => Equals(row.Header, label)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Require(window.Gallery.Items.Select(photo => photo.Path).SequenceEqual(expected) && window.Root.IsEnabled &&
                        window.ActivityProgress.Visibility == Visibility.Collapsed,
                        "Menu edge moves must use the shared optimistic reorder, not an independent import/write presentation.");
                    await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Require((await LibrarySnapshot.ReadAsync(data)).Images.Select(photo => photo.Path).SequenceEqual(stored),
                        "Menu edge order differed between shared preview and persistent storage.");
                }
                finally { window.LibraryChanged -= Changed; }
            }
        }
        finally { window.Close(); }
    }

    private static async Task ImportProgress(string repo, string root, LibrarySnapshot fixture)
    {
        var commands = new LibraryCommands(repo, Path.Combine(root, "imports"));
        var window = new MainWindow(await LibrarySnapshot.ReadAsync(Path.Combine(root, "imports")), true, commands);
        window.Show(); window.UpdateLayout();
        var scheduler = Field<LibraryCommandScheduler>(commands, "scheduler");
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var blocker = scheduler.Run(CommandLane.Library, () => { entered.TrySetResult(true); release.Wait(); return 0; }, CancellationToken.None);
        Task all = Task.CompletedTask;
        try
        {
            await entered.Task;
            string source = fixture.Images.First(item => !item.Animated).Path;
            string other = fixture.Images.Where(item => !item.Animated).Skip(1).First().Path;
            window.GalleryNotice.Show("previous", "previous result");
            var first = window.ImportFiles([source], null);
            var progress = window.ActivityProgress;
            Require(!first.IsCompleted && progress.Visibility == Visibility.Visible && progress.Heading.Text == "正在导入" &&
                progress.Bar.IsIndeterminate && progress.CancelButton.IsEnabled && window.GalleryNotice.Visibility == Visibility.Collapsed &&
                window.Root.IsEnabled && window.BusyProgress.Visibility == Visibility.Collapsed,
                "Single import must immediately show non-modal progress, not a stale success notice.");
            await Task.Delay(120);
            Require(progress.Visibility == Visibility.Visible && !first.IsCompleted, "Progress disappeared while the single import was waiting.");
            Save(window.Root, Path.Combine(root, "single-import-progress.png"));
            var second = window.ImportWeChatFiles([new("native.png", Bytes: File.ReadAllBytes(other))], null);
            var third = window.ImportClipboardData(new DataObject(DataFormats.FileDrop, new[] { source }),
                () => throw new InvalidOperationException("File-drop clipboard must not decode a bitmap."));
            all = Task.WhenAll(first, second, third);
            Require(progress.Waiting.Text.Contains("2"), "Mixed-source waiting imports were not counted by shared progress.");
            progress.CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(progress.Detail.Text == "正在取消…" && !progress.CancelButton.IsEnabled && window.HasPendingWrite,
                "Cancellation must remain visible until the active worker settles.");
            release.Set(); await blocker; await all.WaitAsync(TimeSpan.FromSeconds(15));
            Require(!window.HasPendingWrite && progress.Visibility == Visibility.Collapsed &&
                window.GalleryNotice.Visibility == Visibility.Visible && window.GalleryNotice.Heading.Text == "导入完成" &&
                window.Gallery.Items.Count == 2, "Cancelled work or a subsequent queued import lost progress ownership or result feedback.");
        }
        finally { release.Set(); await blocker; await all; window.Close(); }
    }

    private static async Task Reordering(string repo, string root, LibrarySnapshot fixture)
    {
        string data = Path.Combine(root, "fixture", "data");
        var window = new MainWindow(fixture, true, new LibraryCommands(repo, data));
        window.Width = 860; window.Height = 640; window.Show();
        try
        {
            await Pump(window);
            var gallery = window.Gallery;
            var cue = Field<InsertionCue>(gallery, "insertionCue");
            var scroll = window.GalleryScroll;
            scroll.ScrollToVerticalOffset(280); await Pump(window);
            string original = gallery.Items[0].Path;
            var payload = new DataObject(VirtualGallery.InternalDragFormat, original);
            int initiallyVisibleLast = window.Cards.Children.OfType<Button>()
                .Where(button => Canvas.GetTop(button) <= scroll.VerticalOffset + scroll.ViewportHeight)
                .Select(button => gallery.Items.Select(item => item.Name).ToList().IndexOf(System.Windows.Automation.AutomationProperties.GetName(button))).Max();
            Point bottom = new(Math.Min(60, scroll.ViewportWidth / 2), scroll.ViewportHeight - 2);
            double before = scroll.VerticalOffset;
            var hover = Raise(scroll, DragDrop.DragOverEvent, bottom, payload, DragDropEffects.Copy);
            Require(hover.Effects == DragDropEffects.Copy && cue.IsAutoScrolling, "Gallery edge hover did not start shared reorder scrolling.");
            await Task.Delay(650); await Pump(window);
            Require(scroll.VerticalOffset > before + 230 && cue.IsAutoScrolling && gallery.ActiveCards < 70,
                "A stationary drag must continue scrolling while retaining bounded virtualization.");
            Require(window.GalleryInsertionLayer.Children.OfType<Border>().Single().Visibility == Visibility.Visible,
                "Scrolling must recompute the insertion cue under the stationary pointer.");
            var insertion = window.GalleryInsertionLayer.Children.OfType<Border>().Single();
            Require(new Rect(Canvas.GetLeft(insertion), Canvas.GetTop(insertion), insertion.Width, insertion.Height)
                .IntersectsWith(new Rect(window.GalleryInsertionLayer.RenderSize)), "Recomputed insertion mark lies outside the viewport.");
            Save(window.Root, Path.Combine(root, "gallery-edge-scroll.png"));
            var changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Changed(LibrarySnapshot _) => changed.TrySetResult(true);
            window.LibraryChanged += Changed;
            try
            {
                Raise(scroll, DragDrop.DropEvent, bottom, payload, DragDropEffects.Copy);
                Require(!cue.IsAutoScrolling, "Drop left the reorder timer running.");
                await changed.Task.WaitAsync(TimeSpan.FromSeconds(10)); await Pump(window);
            }
            finally { window.LibraryChanged -= Changed; }
            var persisted = await LibrarySnapshot.ReadAsync(data);
            Require(gallery.Items.Select(item => item.Path).ToList().IndexOf(original) > initiallyVisibleLast &&
                persisted.Images.Select(item => item.Path).SequenceEqual(gallery.Items.Select(item => item.Path)),
                "Edge-scrolled drop used the old viewport target or failed to persist its full order.");

            var sidebar = window.SidebarScroll;
            var folders = Field<InsertionCue>(window, "sidebarInsertion");
            var folder = new DataObject("SuzuEmojy.Windows.Category", fixture.Categories[0].Name);
            sidebar.ScrollToVerticalOffset(300); await Pump(window);
            Point lower = new(sidebar.ViewportWidth / 2, sidebar.ViewportHeight - 2);
            before = sidebar.VerticalOffset;
            Raise(sidebar, DragDrop.DragOverEvent, lower, folder, DragDropEffects.Move);
            Require(folders.IsAutoScrolling, "Category reorder did not use shared edge scrolling.");
            await Task.Delay(180); await Pump(window);
            Require(sidebar.VerticalOffset > before + 60 && window.SidebarInsertionLayer.Children.OfType<Border>().Single().Visibility == Visibility.Visible,
                "Category edge scrolling must advance and keep its insertion cue visible.");
            Point upper = new(sidebar.ViewportWidth / 2, 2);
            before = sidebar.VerticalOffset;
            Raise(sidebar, DragDrop.DragOverEvent, upper, folder, DragDropEffects.Move);
            await Task.Delay(180); await Pump(window);
            Require(sidebar.VerticalOffset < before - 60, "Reversing the pointer edge did not reverse category scrolling.");
            Raise(sidebar, DragDrop.DragOverEvent, new Point(lower.X, sidebar.ViewportHeight / 2), folder, DragDropEffects.Move);
            Require(!folders.IsAutoScrolling, "Moving back to the center did not stop scrolling.");
            Raise(sidebar, DragDrop.DragOverEvent, lower, folder, DragDropEffects.Move);
            Raise(sidebar, DragDrop.DragLeaveEvent, lower, folder, DragDropEffects.Move);
            await Pump(window); before = sidebar.VerticalOffset; await Task.Delay(80); await Pump(window);
            Require(!folders.IsAutoScrolling && Math.Abs(sidebar.VerticalOffset - before) < 1, "Leaving the reorder area did not stop the timer.");
            Raise(sidebar, DragDrop.DragOverEvent, lower, folder, DragDropEffects.Move);
            folders.Reset();
            Require(!folders.IsAutoScrolling, "Drag cancellation/reset left a scroll timer attached.");
            Raise(sidebar, DragDrop.DragOverEvent, lower, new DataObject(DataFormats.FileDrop, new[] { original }), DragDropEffects.Copy);
            Require(!folders.IsAutoScrolling, "An external image drop started category reorder scrolling.");
            Raise(sidebar, DragDrop.DragOverEvent, lower, folder, DragDropEffects.Move);
            window.Hide(); await Pump(window);
            Require(!folders.IsAutoScrolling && !cue.IsAutoScrolling, "A hidden window retained reorder scrolling.");
            Require(ReorderAutoScroll.Speed(new Point(-1, 2), 100, 200) == 0 &&
                ReorderAutoScroll.Speed(new Point(50, 202), 100, 200) == 0 &&
                ReorderAutoScroll.Speed(new Point(50, 199), 100, 200) > ReorderAutoScroll.Speed(new Point(50, 170), 100, 200),
                "Edge scrolling must stay inside the viewport and accelerate toward its edge.");
        }
        finally { window.Close(); }
    }

    private static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(owner)!;
    private static DragEventArgs Raise(UIElement area, RoutedEvent routed, Point point, IDataObject data, DragDropEffects effects)
    {
        var constructor = typeof(DragEventArgs).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(IDataObject), typeof(DragDropKeyStates), typeof(DragDropEffects), typeof(DependencyObject), typeof(Point)], null)!;
        var args = (DragEventArgs)constructor.Invoke([data, DragDropKeyStates.LeftMouseButton, effects, area, point]);
        args.RoutedEvent = routed; area.RaiseEvent(args); return args;
    }
    private static async Task Pump(Window window)
    {
        window.UpdateLayout();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }
    private static void Save(FrameworkElement view, string path)
    {
        var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path); encoder.Save(output);
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
