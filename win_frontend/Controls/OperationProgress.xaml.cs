using System;
using System.Windows;
using System.Windows.Controls;

namespace SuzuEmojy.Windows.Controls;

public partial class OperationProgress : UserControl
{
    private Action? cancel;
    private Button cancelAction;
    private bool compact;

    public OperationProgress()
    {
        InitializeComponent();
        cancelAction = CancelButton;
        CancelButton.Content = UiLanguage.T("取消");
        CancelButton.Click += (_, _) => cancel?.Invoke();
    }

    // Inline progress can keep its status and cancel button at their existing
    // positions. The same component still owns the button state and bar.
    internal void UseCompactLayout(Button externalCancel)
    {
        compact = true;
        cancelAction = externalCancel;
        cancelAction.IsEnabled = false;
        cancelAction.Click += (_, _) => cancel?.Invoke();
        Frame.Background = null;
        Frame.BorderThickness = Frame.Padding = new Thickness(0);
        Frame.MinWidth = 0;
        Heading.Visibility = Detail.Visibility = Visibility.Collapsed;
        Bar.Height = 3;
        Bar.ClearValue(System.Windows.Controls.ProgressBar.BackgroundProperty);
        Bar.ClearValue(System.Windows.Automation.AutomationProperties.LabeledByProperty);
    }

    internal void Begin(string title, string detail, Action? cancel = null, int waiting = 0)
    {
        this.cancel = cancel;
        Heading.Text = title;
        Detail.Text = detail;
        Bar.Value = 0;
        Bar.IsIndeterminate = !compact;
        cancelAction.IsEnabled = cancel is not null;
        CancelButton.Visibility = !compact && cancel is not null ? Visibility.Visible : Visibility.Collapsed;
        IsHitTestVisible = !compact && cancel is not null;
        SetWaiting(waiting);
        Visibility = Visibility.Visible;
    }

    internal void SetWaiting(int count)
    {
        Waiting.Text = count > 0 ? UiLanguage.F("等待中的任务：{0}", count) : "";
        Actions.Visibility = !compact && (count > 0 || cancel is not null) ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void ShowCancelling()
    {
        cancelAction.IsEnabled = false;
        Detail.Text = UiLanguage.T("正在取消…");
    }

    internal void Report(LibraryProgress update)
    {
        if (Visibility != Visibility.Visible) return;
        Bar.IsIndeterminate = !compact && update.Total <= 0;
        if (update.Total > 0)
        {
            Bar.Maximum = update.Total;
            Bar.Value = RuntimePrimitives.Clamp(update.Current, 0, update.Total);
        }
        else if (compact) Bar.Value = 0;
        Detail.Text = update.Detail ?? (update.Phase == "import" ? UiLanguage.F("正在处理: {0} / {1}", update.Current, update.Total) : Detail.Text);
    }

    internal void Dismiss()
    {
        cancel = null;
        cancelAction.IsEnabled = false;
        IsHitTestVisible = false;
        Visibility = Visibility.Collapsed;
    }
}
