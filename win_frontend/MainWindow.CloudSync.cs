using System;
using System.Threading;
using System.Threading.Tasks;

namespace SuzuEmojy.Windows;

public partial class MainWindow
{
    private void OpenCloudSync()
    {
        if (offscreen || LibraryBusy || commands is not { } runner) return;
        new CloudSyncDialog(this, library, runner.CloudCredentials, Sync).Show();

        async Task<string> Sync(Func<ICloudStore> connect, IProgress<string> progress, CancellationToken token)
        {
            try { return await runner.SynchronizeCloud(connect, progress, token); }
            finally
            {
                var snapshot = await runner.ReadForLanSync();
                AcceptSnapshot(snapshot, current?.Name, updateSettings: false, preserveSelection: true);
            }
        }
    }
}
