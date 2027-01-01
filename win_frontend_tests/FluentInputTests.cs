using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Brushes = System.Windows.Media.Brushes;
using CompositionTarget = System.Windows.Media.CompositionTarget;
using TranslateTransform = System.Windows.Media.TranslateTransform;
using System.Windows.Threading;
using SuzuEmojy.Windows;
using SuzuEmojy.Windows.Controls;
using SuzuEmojy.Windows.Desktop;

internal static class FluentInputTests
{
    internal static async Task Run()
    {
        CheckKeyboard();
        var full = new[] { "A", "X", "B", "Y", "C" };
        var visible = new[] { "A", "B", "C" };
        Require(InsertionSlot.MoveInFullOrder(full, visible, 0, 2, true, StringComparer.Ordinal).SequenceEqual(new[] { "X", "B", "Y", "C", "A" }),
            "Moving forward in a category must insert after the target in the full order.");
        Require(InsertionSlot.MoveInFullOrder(full, visible, 2, 0, false, StringComparer.Ordinal).SequenceEqual(new[] { "C", "A", "X", "B", "Y" }),
            "Moving backward in a category must insert before the target in the full order.");
        Require(InsertionSlot.MoveInFullOrder(full, visible, 1, 1, false, StringComparer.Ordinal).SequenceEqual(full),
            "A no-op reorder must preserve the full order.");
        // The left and right halves bordering the same displayed gap can
        // produce different full orders when another category lies between.
        Rect Tile(int i) => new(i * 50, 0, 40, 40);
        var afterB = InsertionSlot.Near(new Point(85, 20), 0, 3, true, Tile)!.Value;
        var beforeC = InsertionSlot.Near(new Point(105, 20), 0, 3, true, Tile)!.Value;
        Require(afterB.Index == beforeC.Index && afterB.TargetIndex == 1 && afterB.InsertAfter &&
            beforeC.TargetIndex == 2 && !beforeC.InsertAfter, "A visible insertion gap must retain the actual target half.");
        Require(InsertionSlot.MoveInFullOrder(full, visible, 0, afterB.TargetIndex, afterB.InsertAfter, StringComparer.Ordinal)
            .SequenceEqual(new[] { "X", "B", "A", "Y", "C" }) &&
            InsertionSlot.MoveInFullOrder(full, visible, 0, beforeC.TargetIndex, beforeC.InsertAfter, StringComparer.Ordinal)
            .SequenceEqual(new[] { "X", "B", "Y", "A", "C" }), "The two halves must preserve distinct legacy full-order anchors.");
        CheckLocalizedDialogs();
        Require(UiLanguage.Load("en").Translate("语言 (Language)") == "Language" &&
            UiLanguage.Load("ja").Translate("语言 (Language)") == "言語 (Language)" &&
            UiLanguage.Load("zh_TW").Translate("语言 (Language)") == "語言 (Language)", "All legacy language codes must load embedded resources.");
        Require(UiLanguage.Load("invalid").Code == "zh" && UiLanguage.Load("en").Translate("unknown test key") == "unknown test key",
            "Unsupported languages and missing keys must fall back safely.");
        await CheckSharedFade();
        CheckGallerySearch();
        CheckQuickSearch();
        await CheckSharedSearch();
        await CheckPanelWindowLifecycle();
        await CheckSwitchMotion();
        await CheckNoticeLifetime();
        var content = new Canvas { Height = 2500 };
        var scroll = CreateScroll(content);
        Layout(scroll);

        Require(scroll.ScrollWheel(-120, 3, animate: true) && scroll.ScrollWheel(-120, 3, animate: true),
            "An overflowing viewport must consume wheel input.");
        At(0);
        scroll.AdvanceMotion(.05);
        Layout(scroll);
        Require(scroll.VerticalOffset is > 28 and < 36, "A wheel burst should ease in through a softer intermediate offset.");
        scroll.AdvanceMotion(.35);
        At(96);

        scroll.ScrollWheel(-120, 3, animate: true);
        scroll.AdvanceFrame(.2);
        Layout(scroll);
        Require(scroll.VerticalOffset is > 96 and < 111,
            "A late composition frame must advance smoothly rather than spending all of the missed motion at once.");
        scroll.AdvanceMotion(.4);
        At(144);
        scroll.ScrollToVerticalOffset(96);
        At(96);

        scroll.ScrollWheel(-120, 3, animate: true);
        scroll.AdvanceMotion(.016);
        Layout(scroll);
        double firstFrame = scroll.VerticalOffset;
        scroll.ScrollWheel(-120, 3, animate: true);
        scroll.AdvanceMotion(.016);
        Layout(scroll);
        double beforeReverse = scroll.VerticalOffset;
        Require(beforeReverse - firstFrame > 7, "A same-direction notch must retain the velocity already in flight.");
        scroll.ScrollWheel(60, 3, animate: true);
        scroll.AdvanceMotion(.35);
        At(beforeReverse - 24); // Reverse at the displayed offset; preserve half a wheel detent.

        scroll.ScrollWheel(-120, 3, animate: true);
        scroll.ScrollToVerticalOffset(1000);
        At(1000);
        scroll.AdvanceMotion(.15);
        At(1000);

        scroll.ScrollWheel(-120, 3, animate: true);
        scroll.AdvanceMotion(.05);
        Layout(scroll);
        double beforeAppend = scroll.VerticalOffset;
        content.Height += 200;
        Layout(scroll);
        Require(scroll.IsContinuousScrolling && Math.Abs(scroll.VerticalOffset - beforeAppend) < .01,
            "A virtualized extent update must not interrupt an active wheel gesture.");
        scroll.AdvanceMotion(.35);
        At(1048);

        scroll.ScrollWheel(-120, 300, animate: true);
        scroll.AdvanceMotion(.03);
        Layout(scroll);
        content.Height = 1475;
        Layout(scroll);
        scroll.AdvanceMotion(.4);
        At(1175);
        content.Height = 2500;
        Layout(scroll);
        scroll.ScrollToVerticalOffset(1000);
        At(1000);

        scroll.ScrollWheel(-30, 3, animate: false);
        At(1012);
        scroll.ScrollWheel(-120, -1, animate: false);
        At(1012 + scroll.ViewportHeight);
        scroll.ScrollWheel(-120, 0, animate: false);
        At(1012 + scroll.ViewportHeight);

        double end = scroll.VerticalOffset + 48;
        var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool systemAnimationEnabled = FluentMotion.Enabled(scroll);
        int intermediateFrames = 0;
        ScrollChangedEventHandler onScrolled = (_, e) =>
        {
            if (Math.Abs(e.VerticalOffset - end) < .01) reached.TrySetResult(true);
            else if (e.VerticalChange > 0) intermediateFrames++;
        };
        scroll.ScrollChanged += onScrolled;
        try
        {
            scroll.ScrollWheel(-120, 3, animate: true);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (systemAnimationEnabled)
                Require(intermediateFrames >= 3, $"Composition frames must advance the real scroll offset, not jump to the final offset (observed {intermediateFrames}).");
            else
                Require(intermediateFrames == 0, "Reduced-motion policy must jump directly to the final scroll offset.");
            Console.WriteLine($"Composition scroll: animations={systemAnimationEnabled}, intermediate frames={intermediateFrames}.");
        }
        finally
        {
            scroll.ScrollChanged -= onScrolled;
            scroll.CancelScrollMotion();
        }

        scroll.SetValue(FluentMotion.DisabledProperty, true);
        var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = Mouse.MouseWheelEvent };
        content.RaiseEvent(wheel);
        Require(wheel.Handled, "A routed wheel event from inside the viewport must reach FluentScrollViewer.");
        if (SystemParameters.WheelScrollLines != 0)
            At(end + (SystemParameters.WheelScrollLines < 0
                ? scroll.ViewportHeight : 16.0 * SystemParameters.WheelScrollLines));

        scroll.ScrollWheel(-120, 1000, animate: false);
        At(scroll.ScrollableHeight);
        scroll.ScrollWheel(120, 1000, animate: false);
        At(0);
        CheckMiddleMotion(scroll, At);
        content.Height = 50;
        Layout(scroll);
        Require(!scroll.ScrollWheel(-120, 3, animate: true), "A viewport that fits must not consume the wheel.");

        await CheckMasonry();

        void At(double expected)
        {
            Layout(scroll);
            Require(Math.Abs(scroll.VerticalOffset - Math.Min(expected, scroll.ScrollableHeight)) < .01,
                $"Expected wheel offset {expected}, got {scroll.VerticalOffset}.");
        }
    }

    private static void CheckMiddleMotion(FluentScrollViewer scroll, Action<double> at)
    {
        scroll.BeginMiddleDrag();
        scroll.MoveMiddleDrag(12.5);
        scroll.MoveMiddleDrag(7.75);
        Require(scroll.IsContinuousScrolling, "A held middle button must claim the shared motion state.");
        at(0);
        scroll.AdvanceFrame(.016);
        at(20.25);
        scroll.MoveMiddleDrag(4.5);
        scroll.EndMiddleDrag();
        at(24.75);
        scroll.AdvanceFrame(.016);
        at(24.75);
        Require(!scroll.IsContinuousScrolling, "Releasing a drag must not leave an inertial tail.");

        scroll.BeginMiddleAuto();
        double top = scroll.VerticalOffset;
        scroll.AdvanceFrame(.008, 240);
        Layout(scroll);
        double first = scroll.VerticalOffset;
        Require(first > top && first - top < 1, "Autoscroll must ease into fractional-pixel motion at a high refresh rate.");
        scroll.AdvanceFrame(.008, 240);
        Layout(scroll);
        double second = scroll.VerticalOffset;
        Require(second - first > first - top, "Autoscroll speed should build up across frames.");
        scroll.AdvanceFrame(.2, 240);
        Layout(scroll);
        double late = scroll.VerticalOffset;
        Require(late > second && late - second < 8,
            "Autoscroll must use the same late-frame cap as the wheel.");
        scroll.AdvanceFrame(.016, 0);
        at(late);
        scroll.AdvanceFrame(.016, -240);
        Layout(scroll);
        Require(scroll.VerticalOffset < late, "Moving to the opposite side of the anchor must not drift in the old direction.");

        scroll.ScrollWheel(-120, 3, animate: true);
        double wheelStart = scroll.VerticalOffset;
        scroll.AdvanceMotion(.4);
        at(wheelStart + 48);
        scroll.BeginMiddleAuto();
        scroll.AdvanceFrame(.02, 100, animate: false);
        at(wheelStart + 50);
        scroll.StopMiddleScroll();
        scroll.AdvanceFrame(.025, 400);
        at(wheelStart + 50);
        Require(!scroll.IsContinuousScrolling, "Stopping the gesture must discard pending autoscroll.");
    }

    private static LibrarySnapshot EmptyLibrary() => new(new(), new()
    {
        ["white"] = new Palette("white", new Colors("#0078D4", "#FFFFFF"),
            new Colors("#0078D4", "#202020"))
    }, [], [], []);

    private static void CheckLocalizedDialogs()
    {
        var window = new Window();
        var library = EmptyLibrary();
        // Exercise the actual shared dialog controls under all restored languages.
        try
        {
            foreach (var (code, expected) in new[] { ("en", "OK"), ("ja", "OK"), ("zh_TW", "確定") })
            {
                UiLanguage.Initialize(code);
                Require(new[] { "新建分组", "删除分组", "导出指定分组", "按分组分别导出", "导入目录" }
                    .All(label => UiLanguage.T(label) != label),
                    "The renamed category and directory labels must use the selected language.");
                var pasteHint = UiLanguage.T("可使用 Ctrl+V 粘贴。");
                Require(UiLanguage.T("已复制表情") != "已复制表情" &&
                    pasteHint != "可使用 Ctrl+V 粘贴。" && pasteHint.Contains("Ctrl+V"),
                    "The copy confirmation and its keyboard hint must use the selected language.");
                const string userCategory = "新建分类";
                var localized = FluentDialog.CreateTextInput(window, library,
                    UiLanguage.T("重命名"), UiLanguage.T("请输入新的分组名称："), userCategory, false,
                    out var field, out var ok);
                try
                {
                    Require(Equals(ok.Content, expected) &&
                        localized.Title == UiLanguage.T("重命名") &&
                        localized.Body.Children.OfType<TextBlock>().First().Text == UiLanguage.T("请输入新的分组名称："),
                        "The real category dialog must use the selected language.");
                    Require(field.Text == userCategory && FluentDialog.TextValue(field) == userCategory,
                        "User category names must not be translated.");
                    var message = UiLanguage.F("即将删除分组：'{0}'\n此操作不可逆。", userCategory);
                    Require(message.Contains(userCategory) && message != $"即将删除分组：'{userCategory}'\n此操作不可逆。",
                        "Formatted confirmation must translate its template, not the category name.");
                    var summary = UiLanguage.F("成功导入 {0} 张，跳过 {1} 张，失败 {2} 张。", 12, 34, 56);
                    Require(summary.Contains("12") && summary.Contains("34") && summary.Contains("56"),
                        "Import summaries must preserve all substituted counts.");
                }
                finally { localized.Close(); }
            }
        }
        finally { UiLanguage.Initialize("zh"); window.Close(); }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint window, int index);

    private static void CheckGallerySearch()
    {
        var first = new Sticker("1", "Cat.png", "", ["pets"], false);
        var other = new Sticker("2", "dog.gif", "小狗", ["pets"], true);
        var last = new Sticker("3", "3.png", "cat 猫🐱", [], false);
        var scope = new GalleryScope([first, other, last], null, false, false, false, false);
        var search = new GallerySearch();
        Require(search.Find(scope, " ca ").SequenceEqual([first, last]) &&
            search.Find(scope, "cat 猫🐱").SequenceEqual([last]) &&
            search.Find(scope, "cat 猫🐱!").Length == 0 &&
            search.Find(scope, "cat").SequenceEqual([first, last]),
            "Extending and shortening a search must preserve filename and keyword matches in library order.");
        Require(search.Find(scope with { Category = "pets" }, "cat").SequenceEqual([first]) &&
            search.Find(scope with { Unclassified = true }, "cat").SequenceEqual([last]) &&
            search.Find(scope with { NoTags = true }, "cat").SequenceEqual([first]) &&
            search.Find(scope with { Animated = true }, "cat").Length == 0 &&
            search.Find(scope with { Animated = true, Still = true }, "cat").SequenceEqual([first, last]),
            "Changing filters must reconsider images outside the previous results.");
        var edited = other with { Keywords = "cat dog" };
        Require(search.Find(scope, "cat").Length == 2 &&
            search.Find(scope with { Images = [last, edited, first] }, "cat d").SequenceEqual([edited]),
            "A new image snapshot must invalidate the old matches even when the query grows.");
    }

    private static void CheckQuickSearch()
    {
        var images = Enumerable.Range(0, 62).Select(i => new Sticker(i.ToString(), $"cat{i}.png",
            i == 0 || i == 60 ? "catnip" : i < 30 ? "cat" : i == 61 ? "cats!" : "cats", [], false)).ToArray();
        var library = EmptyLibrary() with { Images = images };
        var results = new QuickPanelResults(library);
        Require(results.Find(" CAT ").SequenceEqual(images.Take(30)) &&
            results.Find("CATs").SequenceEqual(images.Skip(30).Take(30)) &&
            results.Find("CATs!").SequenceEqual([images[61]]),
            "Narrowing a full quick search must scan past the previous 30th match in library order.");
        Require(results.Find("CAT").SequenceEqual(images.Take(30)) &&
            results.Find("CATn").SequenceEqual([images[0], images[60]]) &&
            results.Find("CATnip!").Length == 0,
            "Backspacing must restart the search and a narrower query must combine old and later matches.");

        var added = images[1] with { Keywords = "catnip!" };
        results.Refresh(library with { Images = [added, images[0]] });
        Require(results.Find("CATnip!").SequenceEqual([added]), "An empty result must expire on library refresh.");
        results.Record(images[0]);
        Require(results.Find("  ").SequenceEqual([images[0]]), "Clearing a query must show the latest sends.");
    }

    private static async Task CheckSharedSearch()
    {
        var search = new GallerySearchBox();
        search.Configure("搜索关键词...", 40, separateActions: true);
        int submissions = 0;
        search.Submitted += () => submissions++;
        search.Input.Text = "a";
        search.Input.Text = "ab";
        Require(search.Hint.Visibility == Visibility.Collapsed && search.ClearAction.Visibility == Visibility.Visible &&
            System.Windows.Automation.AutomationProperties.GetName(search.Input) == "搜索关键词...",
            "The shared search input must update its hint, clear button and accessible name.");
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (submissions == 0 && deadline.ElapsedMilliseconds < 1500) await Task.Delay(10);
        Require(submissions == 1, "Typing a burst should submit only once after the delay.");
        search.ClearAction.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(submissions == 2 && search.Input.Text.Length == 0 && search.Hint.Visibility == Visibility.Visible,
            "The quick clear action must submit the empty query immediately.");
        search.Input.Text = "another";
        search.SubmitAction.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(submissions == 3, "The search action must flush the pending query immediately.");
        search.Input.Text = "dismissed";
        search.CancelPending();
        await Task.Delay(100);
        Require(submissions == 3, "An immediate submit or dismissal must stop the scheduled search.");

        var main = new GallerySearchBox();
        main.Configure("搜索表情关键词...", 40, separateActions: false);
        main.Submitted += () => submissions++;
        main.Input.Text = "name";
        var clearIcon = main.SubmitAction.Content;
        main.Input.Text += ".png";
        Require(ReferenceEquals(clearIcon, main.SubmitAction.Content), "Typing must retain the existing clear icon.");
        main.SubmitAction.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(main.Input.Text.Length == 0 && main.ClearAction.Visibility == Visibility.Collapsed && submissions == 3,
            "The main action must retain its original combined, debounced clear behavior.");
        main.CancelPending();

        var library = EmptyLibrary() with { Images = [new Sticker("1", "cat.png", "", [], false)] };
        var window = new MainWindow(library, offscreen: true);
        try
        {
            window.SearchBox.Configure("搜索", 40, separateActions: false);
            int delayed = 0;
            window.SearchBox.Submitted += () => delayed++;
            window.Search.Text = "dog";
            window.AcceptSnapshot(library, null, updateSettings: false, preserveSelection: true);
            Require(window.Gallery.Items.Count == 0, "Refreshing must apply the current query immediately.");
            await Task.Delay(100);
            Require(delayed == 0, "An already applied query must not reset the viewport with a second submission.");
        }
        finally { window.Close(); }
    }

    private static async Task CheckSharedFade()
    {
        var surface = new Border { Background = Brushes.White, Opacity = 0 };
        var offset = new TranslateTransform(1, 0);
        surface.RenderTransform = offset;
        var window = new Window { Content = surface, Width = 120, Height = 120,
            Left = -10000, Top = -10000, ShowInTaskbar = false, ShowActivated = false };
        var first = new List<(double Opacity, double X)>();
        int stale = 0, completed = 0;
        int duration = FluentMotion.SurfaceDuration(surface);
        bool reversed = false, continuous = false;
        void Sample(object? sender, EventArgs e)
        {
            if (reversed) return;
            double current = surface.Opacity;
            first.Add((current, offset.X));
            // Reverse on a rendered intermediate frame, before a delayed timer can miss the fade.
            if (current is < .4 or >= 1 || first.Count(frame => frame.Opacity is > 0 and < .9) < 2) return;
            reversed = true;
            FluentMotion.Fade(surface, 0, duration, true, () => completed++);
            continuous = surface.Opacity == current;
        }
        Require(duration == 100, "A window with no animation preference must default to 100 ms.");
        try
        {
            window.Show();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            CompositionTarget.Rendering += Sample;
            FluentMotion.Fade(surface, 1, duration, true, () => stale++);
            FluentMotion.Slide(offset, default, duration, true);
            Require(surface.Opacity == 0 && offset.X == 1,
                "Neither the fade nor the slide may expose the destination before its first frame.");
            await Until(() => completed == 1 || stale != 0);
            Require(reversed && continuous, "A reversed fade must start at the sampled opacity.");
            Require(first.Count(frame => frame.Opacity is > 0 and < .9) >= 2 &&
                first.Zip(first.Skip(1), (a, b) => a.Opacity <= b.Opacity).All(value => value) &&
                first.All(frame => Math.Abs(frame.Opacity + frame.X - 1) < .001),
                "Intermediate frames must progress monotonically, with the slide and fade using the same curve.");
            Require(stale == 0 && surface.Opacity == 0 && !surface.HasAnimatedProperties,
                "Only the last animation may commit the final frame, and its clock must be released.");

            FluentMotion.Fade(surface, 1, duration, true, () => stale++);
            FluentMotion.Fade(surface, 1, 0, true);
            Require(surface.Opacity == 1 && !surface.HasAnimatedProperties,
                "A zero-duration fade must immediately commit its destination without leaving a clock.");
            await Task.Delay(duration + 30);
            Require(stale == 0, "A snapped fade must not call its old completion later.");
        }
        finally
        {
            CompositionTarget.Rendering -= Sample;
            window.Close();
        }

        static async Task Until(Func<bool> ready)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!ready())
            {
                Require(clock.Elapsed < TimeSpan.FromSeconds(2), "The shared animation did not advance.");
                await Task.Delay(8);
            }
        }
    }

    private static async Task CheckPanelWindowLifecycle()
    {
        const int blockInput = 0x08000020;
        var surface = new Border { Background = System.Windows.Media.Brushes.White };
        var window = new Window { Content = surface, Width = 160, Height = 120, Left = -10000, Top = -10000,
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = System.Windows.Media.Brushes.Transparent,
            ShowInTaskbar = false, ShowActivated = false };
        var pending = new TaskCompletionSource<bool>();
        Task content = pending.Task;
        var motion = new PanelWindowLifecycle(window, surface, () => content);
        nint handle = new WindowInteropHelper(window).EnsureHandle();
        int original = GetWindowLongW(handle, -20);
        int hides = 0;
        double opacityAtHide = -1;
        window.IsVisibleChanged += (_, _) =>
        {
            if (window.IsVisible) return;
            hides++;
            opacityAtHide = surface.Opacity;
        };
        try
        {
            var abandoned = motion.Show();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Require(window.IsVisible && surface.Opacity == 0 && !abandoned.IsCompleted,
                "An unready window must not expose a placeholder.");
            motion.Dismiss();
            Require(!window.IsVisible && hides == 1, "Dismissal before the first frame must hide without waiting for a decode.");
            pending.SetResult(true);
            await abandoned;
            Require(!window.IsVisible && surface.Opacity == 0, "A stale content completion must not reveal a dismissed window.");

            var firstShow = motion.Show();
            if (FluentMotion.Enabled(surface))
            {
                Require(window.IsVisible && surface.Opacity == 0 && (GetWindowLongW(handle, -20) & 0x80000) != 0,
                    "The main panel must start on a transparent layered surface, not flash an opaque background.");
                await firstShow;
                await WaitForOpacity(1);
                window.WindowState = WindowState.Minimized;
                double alphaAtRestore = -1;
                void RecordRestore(object? sender, EventArgs e)
                {
                    if (window.WindowState == WindowState.Normal) alphaAtRestore = surface.Opacity;
                }
                window.StateChanged += RecordRestore;
                var restoration = motion.Show(place: () => Require(window.WindowState == WindowState.Normal && surface.Opacity == 0,
                    "The placement pass must see a restored but still transparent panel."));
                window.StateChanged -= RecordRestore;
                Require(alphaAtRestore == 0, "A native restore must begin before the old opaque frame can be revealed.");
                await Until(() => restoration.IsCompleted);
                await restoration;
                await WaitForOpacity(1);

                motion.Dismiss();
                Require(window.IsVisible && motion.IsDismissing && !surface.IsHitTestVisible &&
                    (GetWindowLongW(handle, -20) & blockInput) == blockInput,
                    "Normal dismissal must keep the window visible but block native and WPF input.");
                motion.Dismiss();
                await WaitForOpacity(0, exiting: true);
                Require(opacityAtHide == 0 && (GetWindowLongW(handle, -20) & blockInput) == (original & blockInput),
                    $"A completed exit must hide the transparent frame and release its input styles (opacity {opacityAtHide}, style {GetWindowLongW(handle, -20):x}, original {original:x}).");

                await motion.Show();
                await WaitForOpacity(1);
                motion.Dismiss();
                await Until(() => surface.Opacity is > 0 and < 1);
                var sampled = surface.Opacity;
                var beforeReversal = hides;
                await motion.Show();
                Require(surface.Opacity == sampled && surface.IsHitTestVisible,
                    "Reversing a fade must start at the current opacity and restore input synchronously.");
                await Task.Delay(300);
                Require(window.IsVisible && !motion.IsDismissing && surface.Opacity == 1 && hides == beforeReversal,
                    "Neither the stale exit clock nor its watchdog may hide a reopened window.");

                motion.ParkForPaste();
                Require(window.IsVisible && !surface.IsHitTestVisible,
                    $"Paste park must start on the existing surface (loaded {surface.IsLoaded}, style {GetWindowLongW(handle, -20):x}, opacity {surface.Opacity}).");
                await WaitForOpacity(0, exiting: true);
                Require(opacityAtHide == 0, "A temporary paste park must fade before physically hiding.");
                motion.ResumeAfterPaste();
                Require(window.IsVisible && !window.IsActive && surface.Opacity == 0,
                    "A paste park must resume on a transparent frame without activating the window.");
                await WaitForOpacity(1);
            }

            surface.SetValue(FluentMotion.DisabledProperty, true);
            motion.Dismiss();
            Require(window.IsVisible && surface.Opacity == 0 && !surface.HasAnimatedProperties,
                "Reduced motion must submit a transparent frame before hiding, without an animation clock.");
            await Until(() => !window.IsVisible);
            var reduced = motion.Show();
            Require(window.IsVisible && surface.Opacity == 0, "Reduced motion must still prepare a transparent first frame.");
            await reduced;
            Require(surface.Opacity == 1 && !surface.HasAnimatedProperties, "Reduced motion must show the ready frame without a fade.");
            motion.HideImmediately();
            motion.ResumeAfterPaste();
            Require(!window.IsVisible && surface.Opacity == 0,
                "An abandoned wake must not be reopened by a later paste completion.");
        }
        finally { window.Close(); }

        async Task WaitForOpacity(double destination, bool exiting = false)
        {
            bool intermediate = false;
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(2))
            {
                double alpha = surface.Opacity;
                if (window.IsVisible && alpha is > 0 and < 1) intermediate = true;
                if (exiting ? !window.IsVisible : alpha == destination) break;
                await Task.Delay(8);
            }
            Require(intermediate && (exiting ? !window.IsVisible : surface.Opacity == destination),
                $"The panel must have an intermediate opacity frame before settling or hiding (exiting {exiting}, seen {intermediate}, visible {window.IsVisible}, opacity {surface.Opacity}).");
        }

        static async Task Until(Func<bool> ready)
        {
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            while (!ready())
            {
                Require(deadline.Elapsed < TimeSpan.FromSeconds(2), "Timed out waiting for the transition.");
                await Task.Delay(8);
            }
        }
    }


    private static async Task CheckNoticeLifetime()
    {
        var notice = new InlineNotice();
        notice.SetValue(FluentMotion.DisabledProperty, true);
        notice.Show("图库维护未完成", "请保留旧图库备份。", warning: true, persistent: true);
        notice.ShowCopyConfirmation("已复制表情", "可使用 Ctrl+V 粘贴。");
        Require(System.Windows.Automation.AutomationProperties.GetName(notice).Contains("请保留旧图库备份"),
            "Copy confirmation must not replace recovery advice.");
        notice.Dismiss();
        notice.ShowCopyConfirmation("已复制表情", "可使用 Ctrl+V 粘贴。");
        Require(System.Windows.Automation.AutomationProperties.GetName(notice).Contains("已复制表情"),
            "Copy confirmation must resume after the warning is dismissed.");
        await Task.Delay(1300);
        notice.ShowCopyConfirmation("已复制表情", "可使用 Ctrl+V 粘贴。");
        await Task.Delay(2900);
        Require(notice.Visibility == Visibility.Visible,
            "A later copy must restart the four-second dwell instead of using the first copy's deadline.");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (notice.Visibility == Visibility.Visible && clock.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(30);
        Require(notice.Visibility == Visibility.Collapsed, "The repeated confirmation must dismiss on its new deadline.");
        notice.Dismiss();

        var animated = new InlineNotice { MaxWidth = 280 };
        var owner = new Window { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000,
            Width = 320, Height = 180, Content = animated };
        try
        {
            owner.Show();
            await owner.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            if (!FluentMotion.VisibleMotion(owner)) return;
            animated.ShowCopyConfirmation("已复制表情", "可使用 Ctrl+V 粘贴。");
            var card = (Border)animated.FindName("NoticeCard");
            var slide = (System.Windows.Media.TranslateTransform)card.RenderTransform;
            await CheckMovingRightOffset("The first copy confirmation must enter from the right.");
            var entrance = System.Diagnostics.Stopwatch.StartNew();
            while (slide.X > 1 && entrance.Elapsed < TimeSpan.FromSeconds(2)) await Task.Delay(15);
            Require(slide.X <= 1, "The original slide-in must reach its destination.");
            animated.ShowCopyConfirmation("已复制表情", "可使用 Ctrl+V 粘贴。");
            Require(ReferenceEquals(card.RenderTransform, slide), "The copy must reuse the original slide transform.");
            await CheckMovingRightOffset("Repeating a copy must replay the right-slide entrance, not an opacity-only pulse.");

            async Task CheckMovingRightOffset(string message)
            {
                Require(slide.HasAnimatedProperties, message);
                var frames = System.Diagnostics.Stopwatch.StartNew();
                while (slide.X <= 1 && frames.Elapsed < TimeSpan.FromMilliseconds(235)) await Task.Delay(10);
                Require(slide.X > 1, message);
            }
        }
        finally { owner.Close(); }
    }

    private static async Task CheckSwitchMotion()
    {
        var fields = (ResourceDictionary)Application.LoadComponent(new Uri("/SuzuEmojy.Windows;component/Controls/FluentFields.xaml", UriKind.Relative));
        var style = (Style)fields["FluentSwitch"];
        var toggle = new CheckBox { Style = style };
        var initiallyOn = new CheckBox { Style = style, IsChecked = true };
        var panel = new StackPanel { Children = { toggle, initiallyOn } };
        var owner = new Window { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000,
            Width = 220, Height = 140, Content = panel };
        try
        {
            owner.Show();
            await owner.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            var knob = (FrameworkElement)toggle.Template.FindName("Knob", toggle);
            var rail = (Border)toggle.Template.FindName("Rail", toggle);
            var state = (TextBlock)toggle.Template.FindName("State", toggle);
            var initialKnob = (FrameworkElement)initiallyOn.Template.FindName("Knob", initiallyOn);
            var initialRail = (Border)initiallyOn.Template.FindName("Rail", initiallyOn);
            double left = Position(knob, rail), right = rail.ActualWidth - left - knob.ActualWidth;
            Require(right > left && Near(Position(initialKnob, initialRail), right),
                "An initially checked switch must be on the right on first layout.");

            bool animated = FluentMotion.VisibleMotion(toggle);
            toggle.IsChecked = true;
            owner.UpdateLayout();
            Require(state.Text == "On" && Near(System.Windows.Media.VisualTreeHelper.GetOffset(knob).X, right),
                "The checked template must place the knob on the right even independently of the animation clock.");
            if (animated)
            {
                Require(knob.RenderTransform is System.Windows.Media.TranslateTransform slide && slide.HasAnimatedProperties &&
                    Near(Position(knob, rail), left), "A toggle should glide from its visible position without a first-frame jump.");
                await CheckIntermediate(right);
                toggle.IsChecked = false;
                await CheckIntermediate(left);
                toggle.IsChecked = true;
                toggle.IsChecked = false;
                toggle.IsChecked = true;
                await UntilRight();
            }

            toggle.IsChecked = false;
            owner.SetValue(FluentMotion.DisabledProperty, true);
            owner.UpdateLayout();
            Require(state.Text == "Off" && Near(Position(knob, rail), left),
                "Turning off motion during a reversal must snap to the latest state.");
            owner.SetValue(FluentMotion.DisabledProperty, false);
            toggle.IsChecked = true;
            panel.Visibility = Visibility.Collapsed;
            panel.Visibility = Visibility.Visible;
            owner.UpdateLayout();
            Require(state.Text == "On" && Near(Position(knob, rail), right),
                "Hiding and showing the switch mid-slide must not leave an On knob on the left.");

            async Task UntilRight()
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (!Near(Position(knob, rail), right) && clock.Elapsed < TimeSpan.FromSeconds(2)) await Task.Delay(15);
                Require(state.Text == "On" && Near(Position(knob, rail), right),
                    "Rapid toggle reversals must settle at the final checked position.");
            }

            async Task CheckIntermediate(double destination)
            {
                bool moved = false;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (!Near(Position(knob, rail), destination) && clock.Elapsed < TimeSpan.FromSeconds(2))
                {
                    double x = Position(knob, rail);
                    moved |= x > left + 1 && x < right - 1;
                    await Task.Delay(5);
                }
                Require(moved && Near(Position(knob, rail), destination),
                    "A normal toggle must render an intermediate position and reach the correct edge.");
            }
        }
        finally { owner.Close(); }

        static double Position(FrameworkElement knob, Border rail) => knob.TranslatePoint(default, rail).X;
        static bool Near(double actual, double expected) => Math.Abs(actual - expected) < 1;
    }

    private static void CheckKeyboard()
    {
        FluentKeyboard.Install();
        var field = new TextBox();
        var window = new Window { Content = field };
        try
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(window).EnsureHandle());
            Key seen = Key.None;
            field.KeyDown += (_, e) => seen = e.SystemKey;
            Require(Route(Key.LeftAlt, Keyboard.KeyDownEvent, system: true) && seen == Key.LeftAlt,
                "The focused control must see Alt before the window consumes WPF's keyboard cue.");
            Require(Route(Key.RightAlt, Keyboard.KeyDownEvent, system: true) &&
                Route(Key.LeftAlt, Keyboard.KeyUpEvent, system: true) && Route(Key.RightAlt, Keyboard.KeyUpEvent, system: true),
                "Both Alt keys, including an unpaired release after activation, must not invoke WPF menu mode.");
            Require(!Route(Key.D2, Keyboard.KeyDownEvent, system: true) && !Route(Key.F4, Keyboard.KeyDownEvent, system: true) &&
                !Route(Key.Tab, Keyboard.KeyDownEvent, system: false), "Alt chords and Tab must not be consumed by the window policy.");

            bool Route(Key key, RoutedEvent routed, bool system)
            {
                var e = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = routed };
                if (system) typeof(KeyEventArgs).GetMethod("MarkSystem", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(e, null);
                field.RaiseEvent(e);
                return e.Handled;
            }
        }
        finally { window.Close(); }
    }

    private static async Task CheckMasonry()
    {
        var surface = new Canvas();
        var scroll = CreateScroll(surface);
        var fields = (ResourceDictionary)Application.LoadComponent(new Uri("/SuzuEmojy.Windows;component/Controls/FluentFields.xaml", UriKind.Relative));
        scroll.Resources.MergedDictionaries.Add(fields);
        var masonry = new VirtualMasonry<int>(scroll, surface, index => .6 + index % 3 * .7,
            index => new StickerResultTile(new ExternalSticker(index.ToString(), index, ""), selected: false));
        int changes = 0;
        masonry.ViewportChanged += _ => changes++;
        masonry.Attach();
        try
        {
            var items = Enumerable.Range(0, 1200).ToArray();
            masonry.SetItems(items);
            await Render();
            Require(masonry.Realized.Count is > 0 and < 35 && changes > 0, "Masonry must realize only the viewport and its buffer.");
            Require(masonry.Realized.Values.Cast<StickerResultTile>().All(tile => ReferenceEquals(tile.Toggle.Style, fields["FluentCheckBox"])),
                "Realized stickers must share the page's checkbox style and keep their original appearance.");
            int initialChanges = changes;
            var first = masonry.Realized[0];
            scroll.ScrollWheel(-1, 3, animate: false);
            await Render();
            Require(ReferenceEquals(first, masonry.Realized[0]) && changes == initialChanges,
                "Subpixel scroll must not rebuild cards or wake the loader for the same items.");

            scroll.ScrollWheel(-120, 60, animate: true);
            scroll.AdvanceMotion(.075);
            scroll.CancelScrollMotion();
            await Render();
            Require(!masonry.Realized.ContainsKey(0) && masonry.Realized.Count is > 0 and < 35 && changes > initialChanges,
                $"A smooth scroll frame must realize the new viewport without retaining distant cards " +
                $"(offset {scroll.VerticalOffset}, {masonry.Realized.Count} cards, {changes} viewport updates).");
            scroll.ScrollWheel(-120, 60, animate: true);
            var continued = scroll.VerticalOffset;
            masonry.SetItems(items.Take(900).ToArray(), resetScroll: false);
            Layout(scroll);
            Require(scroll.IsContinuousScrolling && scroll.VerticalOffset >= continued,
                "An in-place masonry update must not restart the scroll gesture.");
            await Render();
            Require(scroll.VerticalOffset >= continued,
                "Rendering the updated masonry must not reset its scroll offset.");
            masonry.SetItems(items);
            await Render();
            scroll.AdvanceMotion(.15);
            Require(scroll.VerticalOffset == 0 && masonry.Realized.ContainsKey(0), "Reload must cancel pending scrolling and reset the viewport.");
        }
        finally { scroll.CancelScrollMotion(); masonry.Dispose(); }

        var grouped = new VirtualMasonry<int>(scroll, surface, index => index % 2 == 1 ? .5 : 1.5,
            _ => new Border(), index => index % 100 == 0);
        grouped.Attach();
        try
        {
            grouped.SetItems(Enumerable.Range(0, 1200).ToArray());
            await Render();
            Require(grouped.Realized[0].Width == scroll.ViewportWidth && grouped.Realized[1].Height < grouped.Realized[2].Height &&
                Canvas.GetTop(grouped.Realized[1]) == Canvas.GetTop(grouped.Realized[2]),
                "Group labels must span the full width, and image cards must follow different aspect ratios.");
            Require(grouped.Reveal(101) is { } firstInGroup && grouped.Realized.TryGetValue(100, out var heading) &&
                Canvas.GetTop(firstInGroup) == Canvas.GetTop(heading) + heading.Height && !grouped.Realized.ContainsKey(0),
                "Revealing a distant card must realize its group without retaining the preceding viewport.");
        }
        finally { grouped.Dispose(); }

        async Task Render()
        {
            Layout(scroll);
            await scroll.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Layout(scroll);
        }
    }

    private static FluentScrollViewer CreateScroll(Canvas content)
    {
        var resources = (ResourceDictionary)Application.LoadComponent(new Uri("/SuzuEmojy.Windows;component/Controls/FluentScroll.xaml", UriKind.Relative));
        return new FluentScrollViewer
        {
            Template = (ControlTemplate)resources["FluentScrollTemplate"], Content = content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
    }

    private static void Layout(FrameworkElement view)
    {
        view.Measure(new Size(500, 300));
        view.Arrange(new Rect(0, 0, 500, 300));
        view.UpdateLayout();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
