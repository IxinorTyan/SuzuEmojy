using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SuzuEmojy.Windows.Controls;
using SuzuEmojy.Windows.Desktop;

namespace SuzuEmojy.Windows;

public partial class MainWindow
{
    private void ShowExchange()
    {
        if (!OnGalleryPage || LibraryBusy || commands is null) return;
        var page = new ExchangePage(ImportPackage, () => ExportZip(null), ExportSelected, ExportSeparately, SplitPackage,
            OpenLanSync, PickImportFiles, PickImportFolder, () => OpenSource(false), () => OpenSource(true), library.Categories.Length > 0, () => OpenSource(false, wechat: true));
        OpenPage(new(UiLanguage.T("导入导出"), page, Resume: () => page.SetCanExportSelected(library.Categories.Length > 0),
            Work: galleryWork, Tool: new(UiLanguage.T("前往资源站"), "external-link",
                () => { if (!offscreen) DesktopLinks.Open(DesktopLinks.ResourceSite, error =>
                    ReportIssue(UiLanguage.T("前往资源站"), error, MessageBoxImage.Warning, inline: false)); })), exchangeButton);

        void OpenSource(bool telegram, bool wechat = false)
        {
            if (LibraryBusy || Pages.Page is not ExchangePage) return;
            string outputKey = telegram ? "tg_save_path" : wechat ? "wechat_save_path" : "qq_save_path";
            string sourceKey = wechat ? "wechat_data_path" : "qq_data_path";
            var source = new ExternalStickerPage(telegram, MenuPalette, commands,
                (snapshot, category) => AcceptSnapshot(snapshot, category, updateSettings: false),
                ChooseFolder, library.Categories, current?.Name,
                askCategory: () => offscreen ? null : FluentDialog.AskText(this, library, UiLanguage.T("新建分类夹"), UiLanguage.T("请输入分类夹名称：")),
                openBatch: OpenBatch,
                packagePrompts: offscreen ? null : new(
                    title => FluentDialog.AskText(this, library, UiLanguage.T("导出为资源包"),
                        UiLanguage.T("请输入资源包 ID（同时作为分类夹名称和 ZIP 文件名）："), title),
                    path => FluentDialog.Confirm(this, library, UiLanguage.T("覆盖资源包"), UiLanguage.T("文件已存在，是否覆盖？\n") + path),
                    (ok, detail) => FluentDialog.ShowMessage(this, library, ok ? UiLanguage.T("资源包导出完成") : UiLanguage.T("资源包导出失败"),
                        detail, ok ? MessageBoxImage.None : MessageBoxImage.Error)),
                folders: new(library.String(sourceKey, ""), library.String(outputKey, ""),
                    path => SaveFolder(sourceKey, path), path => SaveFolder(outputKey, path)),
                details: offscreen ? null : new(
                    help => FluentDialog.ShowMessage(this, library, UiLanguage.T("使用帮助"), help),
                    (log, clear) => FluentDialog.ShowDetails(this, library, UiLanguage.T("操作日志"), log, clear)), wechat: wechat);
            var route = new PageRoute(telegram ? UiLanguage.T("下载 TG 贴纸") : UiLanguage.T(wechat ? "扫描微信聊天表情" : "扫描 QQ 聊天表情"), source,
                Suspend: () => source.SuspendMedia(true), Resume: () => source.SuspendMedia(false),
                Leave: source.Leave, HandleBack: source.TryGoBack, Work: source.PageWork);
            if (Pages.Push(route) && !telegram && !offscreen) _ = source.DiscoverInitial();
        }

        void OpenBatch(LibraryCommand request)
        {
            if (LibraryBusy || Pages.Page is not ExternalStickerPage) return;
            var batch = new TelegramBatchPage(request, commands.Run, ChooseFolder,
                snapshot => AcceptSnapshot(snapshot, null, updateSettings: false),
                detail => { if (!offscreen) FluentDialog.ShowDetails(this, library, UiLanguage.T("结果 / 详情"), detail); },
                library.String("tg_batch_save_path", ""), path => SaveFolder("tg_batch_save_path", path));
            Pages.Push(new(UiLanguage.T("批量打包 Telegram 贴纸"), batch, Work: batch.PageWork));
        }

        void SaveFolder(string key, string path)
        {
            if (!string.Equals(library.String(key, ""), path, StringComparison.OrdinalIgnoreCase))
                SaveSettings(new() { [key] = path });
        }
    }

    private void PickImportFiles()
    {
        if (!CanQueueImport) return;
        var picker = new OpenFileDialog
        {
            Title = UiLanguage.T("导入图片"), Multiselect = true,
            Filter = ImportFormats.PickerFilter,
        };
        if (picker.ShowDialog(this) == true) _ = ImportFiles(picker.FileNames, current?.Name);
    }

    private void PickImportFolder()
    {
        if (!CanQueueImport) return;
        if (ChooseFolder(UiLanguage.T("导入目录")) is { } folder) _ = ImportFiles([folder], current?.Name);
    }

    private void ImportPackage()
    {
        if (LibraryBusy) return;
        if (PickZip(UiLanguage.T("导入资源包")) is { } file)
            Run(new("import_zip", Value: file), UiLanguage.T("导入资源包"), completed: ShowPackageImportResult,
                activity: (UiLanguage.T("导入资源包"), UiLanguage.T("正在解压资源…")));
    }

    private void ExportSelected()
    {
        if (LibraryBusy) return;
        if (FluentDialog.ChooseCategories(this, library, UiLanguage.T("导出指定分类夹"), library.Categories, multiple: true) is { } chosen)
            ExportZip(chosen);
    }

    private void ExportSeparately()
    {
        if (LibraryBusy) return;
        var title = UiLanguage.T("按分类夹分别导出");
        if (FluentDialog.ChooseCategories(this, library, title, library.Categories, multiple: true) is not { } chosen ||
            ChooseFolder(UiLanguage.T("选择资源包保存目录")) is not { } folder) return;
        Run(new("export_category_zips", Destination: folder, Categories: chosen), title, reload: false,
            completed: result => FluentDialog.ShowMessage(this, library, UiLanguage.T("导出完成"),
                UiLanguage.F("已导出 {0} 个资源包", result.Count) + Environment.NewLine + result.Destination),
            activity: (title, UiLanguage.T("正在打包表情…")));
    }

    private void SplitPackage()
    {
        if (LibraryBusy) return;
        if (PickZip(UiLanguage.T("资源包切割分卷")) is { } source && ChooseFolder(UiLanguage.T("选择分卷保存目录")) is { } folder)
            Run(new("split_zip", Value: source, Destination: folder), UiLanguage.T("资源包切割分卷"), reload: false,
                completed: result => FluentDialog.ShowMessage(this, library, UiLanguage.T("分卷完成"), result.Destination ?? folder),
                activity: (UiLanguage.T("正在切割资源包"), UiLanguage.T("正在校验资源包")));
    }

    private string? PickZip(string title)
    {
        var picker = new OpenFileDialog { Title = title, Filter = "ZIP (*.zip)|*.zip", CheckFileExists = true };
        return picker.ShowDialog(this) == true ? picker.FileName : null;
    }

    private void ExportZip(string[]? categories)
    {
        if (LibraryBusy) return;
        var picker = new SaveFileDialog { Title = UiLanguage.T("导出资源包"), Filter = "ZIP (*.zip)|*.zip", DefaultExt = ".zip",
            AddExtension = true, OverwritePrompt = true };
        if (picker.ShowDialog(this) == true)
            Run(new("export_zip", Value: picker.FileName, Categories: categories), UiLanguage.T("导出资源包"), reload: false,
                completed: result => FluentDialog.ShowMessage(this, library, UiLanguage.T("导出完成"), result.Destination ?? picker.FileName),
                activity: (UiLanguage.T("导出资源包"), UiLanguage.T("正在打包表情…")));
    }

}
