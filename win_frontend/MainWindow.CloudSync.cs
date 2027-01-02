using System;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SuzuEmojy.Windows.Controls;

namespace SuzuEmojy.Windows;

public partial class MainWindow
{
    private CloudSyncDialog? cloud;
    private Button cloudButton = null!;
    private bool cloudClosed;
    internal bool CloudRunning => cloud?.Running == true;
    internal void CancelCloud() => cloud?.Cancel();

    private void SetupCloudSync()
    {
        cloudButton = AddTool("cloud", UiLanguage.T("云端同步"), () => ShowCloud(true));
        var menu = new FluentMenu(MenuPalette) { PlacementTarget = cloudButton };
        menu.AddItem(UiLanguage.T("同步设置"), OpenCloudSync);
        cloudButton.ContextMenu = menu;
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMinutes(1) };
        var credentials = commands!.CloudCredentials;
        timer.Tick += (_, _) =>
        {
            if (HasPendingWrite || !IsEnabled || !credentials.Exists || !NetworkInterface.GetIsNetworkAvailable()) return;
            Cloud().RunIfDue();
        };
        timer.Start();
        Closed += (_, _) =>
        {
            cloudClosed = true;
            timer.Stop();
            cloud?.Stop();
        };
    }

    private CloudSyncDialog Cloud() => cloud ??= new CloudSyncDialog(this, library, commands!.CloudCredentials,
        Synchronize, (icon, message) =>
        {
            if (!Equals(cloudButton.Tag, icon))
            {
                cloudButton.Tag = icon;
                cloudButton.Content = FluentGlyph.Create(icon, 16, cloudButton);
                cloudButton.SetResourceReference(ForegroundProperty, icon == "cloud-error" ? "NoticeWarning" :
                    icon == "cloud-busy" ? "Accent" : "Ink");
            }
            cloudButton.ToolTip = message;
        });

    private void OpenCloudSync() => ShowCloud(false);

    private void ShowCloud(bool quick)
    {
        if (offscreen || commands == null || (LibraryBusy && cloud?.Running != true)) return;
        Cloud().Show(quick, library);
    }

    private async Task<CloudResult> Synchronize(Func<ICloudStore> connect, CloudAction action,
        IProgress<CloudProgress> progress, CancellationToken token)
    {
        var runner = commands!;
        bool applied = false;
        try { return await runner.SynchronizeCloud(connect, action, progress, token, () => applied = true); }
        finally
        {
            if (applied && !cloudClosed)
            {
                var snapshot = await runner.ReadForLanSync();
                if (!cloudClosed) AcceptSnapshot(snapshot, current?.Name, updateSettings: false, preserveSelection: true);
            }
        }
    }
}
