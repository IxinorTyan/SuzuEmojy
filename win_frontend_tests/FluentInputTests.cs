using System;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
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
        await CheckQuickPanelExit();
        CheckSwitchMotion();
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

    private static void CheckLocalizedDialogs()
    {
        var window = new Window();
        var library = new LibrarySnapshot(new(), new()
        {
            ["white"] = new Palette("white", new Colors("#0078D4", "#FFFFFF"),
                new Colors("#0078D4", "#202020"))
        }, [], [], []);
        // Exercise the actual shared dialog controls under all restored languages.
        try
        {
            foreach (var (code, expected) in new[] { ("en", "OK"), ("ja", "OK"), ("zh_TW", "確定") })
            {
                UiLanguage.Initialize(code);
                var pasteHint = UiLanguage.T("可使用 Ctrl+V 粘贴。");
                Require(UiLanguage.T("已复制表情") != "已复制表情" &&
                    pasteHint != "可使用 Ctrl+V 粘贴。" && pasteHint.Contains("Ctrl+V"),
                    "The copy confirmation and its keyboard hint must use the selected language.");
                const string userCategory = "新建分类";
                var localized = FluentDialog.CreateTextInput(window, library,
                    UiLanguage.T("重命名"), UiLanguage.T("请输入新的分类名称："), userCategory, false,
                    out var field, out var ok);
                try
                {
                    Require(Equals(ok.Content, expected) &&
                        localized.Title == UiLanguage.T("重命名") &&
                        localized.Body.Children.OfType<TextBlock>().First().Text == UiLanguage.T("请输入新的分类名称："),
                        "The real category dialog must use the selected language.");
                    Require(field.Text == userCategory && FluentDialog.TextValue(field) == userCategory,
                        "User category names must not be translated.");
                    var message = UiLanguage.F("即将删除分类：'{0}'\n此操作不可逆。", userCategory);
                    Require(message.Contains(userCategory) && message != $"即将删除分类：'{userCategory}'\n此操作不可逆。",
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

    private static async Task CheckQuickPanelExit()
    {
        const int blockInput = 0x08000020;
        var surface = new Border { Background = System.Windows.Media.Brushes.White };
        var window = new Window
        {
            Content = surface, Width = 120, Height = 120, Left = -10000, Top = -10000,
            WindowStyle = WindowStyle.None, AllowsTransparency = true,
            ShowInTaskbar = false, ShowActivated = false, Background = System.Windows.Media.Brushes.Transparent
        };
        var exit = new QuickPanelExit(window, surface);
        try
        {
            var handle = new WindowInteropHelper(window).EnsureHandle();
            window.Show();
            int original = GetWindowLongW(handle, -20);
            // Exercise the actual animation path even on a reduced-motion CI runner.
            exit.Begin(animate: true);
            Require(exit.IsDismissing && window.IsVisible && !surface.IsHitTestVisible &&
                (GetWindowLongW(handle, -20) & blockInput) == blockInput,
                "The departing layered window must remain visible but not accept native or WPF input.");
            exit.Begin(animate: true); // Duplicate dismissal must not restart or corrupt the transition.
            await WaitHidden();
            Require(!exit.IsDismissing && surface.Opacity == 0 && surface.IsHitTestVisible &&
                (GetWindowLongW(handle, -20) & blockInput) == (original & blockInput),
                "Completing the fade must restore input without making the surface flash opaque as it hides.");

            FluentMotion.Fade(surface, 1, 0, false);
            window.Show();
            exit.Begin(animate: true);
            await Task.Delay(25);
            Require(exit.PrepareForWake(), "A new wake must restore input before showing.");
            Require(window.IsVisible && surface.IsHitTestVisible, "Reversing a fade must reuse the already visible window.");
            FluentMotion.Fade(surface, 1, 130, true);
            await Task.Delay(350);
            Require(window.IsVisible && !exit.IsDismissing && surface.Opacity == 1 &&
                (GetWindowLongW(handle, -20) & blockInput) == (original & blockInput),
                "A stale fade or watchdog must not hide a reopened panel.");

            exit.Begin(animate: false);
            Require(!window.IsVisible && !exit.IsDismissing && surface.IsHitTestVisible,
                "Reduced motion must retain the immediate hide path.");
        }
        finally { window.Close(); }

        async Task WaitHidden()
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (window.IsVisible && clock.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(15);
            Require(!window.IsVisible, "The fade or its watchdog must finish hiding the panel.");
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint window, int index);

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

    private static void CheckSwitchMotion()
    {
        var knob = new Border();
        knob.SetValue(FluentMotion.DisabledProperty, true);
        SwitchMotion.SetChecked(knob, true);
        Require(knob.RenderTransform is System.Windows.Media.TranslateTransform on && on.X == 19,
            "A checked switch must reach its final position without animation.");
        SwitchMotion.SetChecked(knob, false);
        Require(knob.RenderTransform is System.Windows.Media.TranslateTransform off && off.X == 0,
            "An unchecked switch must return to its initial position without animation.");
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
