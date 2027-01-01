using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace SuzuEmojy.Windows.Controls;

public partial class GallerySearchBox : UserControl
{
    private readonly DispatcherTimer debounce = new();
    private bool separateActions;
    internal event Action? Submitted;

    public GallerySearchBox()
    {
        InitializeComponent();
        debounce.Tick += (_, _) => Submit();
        Input.TextChanged += (_, _) =>
        {
            if ((Input.Text.Length == 0) != (Hint.Visibility == Visibility.Visible)) UpdateActions();
            debounce.Stop();
            debounce.Start();
        };
        Input.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Submit();
            e.Handled = true;
        };
        SubmitAction.Click += (_, _) =>
        {
            if (separateActions) { Submit(); Input.Focus(); }
            else if (Input.Text.Length > 0) Input.Clear();
            else Input.Focus();
        };
        ClearAction.Click += (_, _) => { Input.Clear(); Submit(); Input.Focus(); };
        Unloaded += (_, _) => CancelPending();
    }

    internal void Configure(string hint, int delayMilliseconds, bool separateActions)
    {
        this.separateActions = separateActions;
        debounce.Interval = TimeSpan.FromMilliseconds(delayMilliseconds);
        Hint.Text = hint;
        AutomationProperties.SetName(Input, hint);
        AutomationProperties.SetName(ClearAction, UiLanguage.T("清除"));
        if (!separateActions)
        {
            Frame.BorderThickness = new Thickness(1, 1, 1, 0);
            Frame.SetResourceReference(Border.BorderBrushProperty, "Divider");
            Fields.ClipToBounds = true;
            Underline.Visibility = Visibility.Visible;
            Hint.Margin = new Thickness(11, 0, 0, 0);
            FontSize = 14;
            SubmitAction.Width = SubmitAction.Height = 30;
        }
        UpdateActions();
    }

    internal void CancelPending() => debounce.Stop();

    private void Submit()
    {
        CancelPending();
        Submitted?.Invoke();
    }

    private void UpdateActions()
    {
        bool empty = Input.Text.Length == 0;
        Hint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearAction.Visibility = separateActions && !empty ? Visibility.Visible : Visibility.Collapsed;
        if (!separateActions)
            SubmitAction.Content = FluentGlyph.Create(empty ? "search" : "close", 11, SubmitAction);
        AutomationProperties.SetName(SubmitAction, separateActions || empty ? Hint.Text : UiLanguage.T("清除"));
    }
}
