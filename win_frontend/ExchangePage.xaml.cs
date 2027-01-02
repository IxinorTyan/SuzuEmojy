using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SuzuEmojy.Windows.Controls;

namespace SuzuEmojy.Windows;

public partial class ExchangePage : UserControl
{
    private readonly List<SettingCard> cards = new();
    private readonly Button exportSelectedButton;
    private readonly Button exportSeparatelyButton;
    private const string Folder = "M1,5 V3 H6 L8,5 H15 V13 H1 Z";
    private const string Import = "M1,8 V15 H15 V8 M8,1 V11 M5,8 L8,11 11,8";
    private const string Export = "M1,8 V15 H15 V8 M8,11 V1 M5,4 L8,1 11,4";
    private const string Split = "M2,2 H7 V14 H2 Z M9,2 H14 V14 H9 Z";
    private const string Picture = "M1,2 H15 V14 H1 Z M1,12 L5,8 8,11 11,6 15,11";

    internal ExchangePage(Action package, Action exportAll, Action exportSelected, Action exportSeparately, Action split,
        Action lanSync, Action cloudSync, Action pictures, Action folder, Action qq, Action telegram, bool hasCategories, Action? wechat = null)
    {
        InitializeComponent();
        Add(Packages, UiLanguage.T("导入资源包"), UiLanguage.T("导入外部表情包文件（.zip），自动识别分组并去重"), Import, UiLanguage.T("导入..."), package);
        Add(Packages, UiLanguage.T("导出全部资源包"), UiLanguage.T("将本地表情库的所有分组及表情完整导出为一个资源包"), Export, UiLanguage.T("导出全部"), exportAll);
        exportSelectedButton = Add(Packages, UiLanguage.T("导出指定分组"), UiLanguage.T("将所选分组合并为一个资源包"), Export, UiLanguage.T("挑选导出..."),
            exportSelected, hasCategories);
        exportSeparatelyButton = Add(Packages, UiLanguage.T("按分组分别导出"), UiLanguage.T("每个所选分组生成一个独立资源包"), Export,
            UiLanguage.T("挑选导出..."), exportSeparately, hasCategories);
        Add(Packages, UiLanguage.T("资源包切割分卷"), UiLanguage.T("将已导出的资源包按完整图片分卷，每卷不超过 100 MB；逐卷导入后自动合并分组"),
            Split, UiLanguage.T("选择资源包..."), split);
        Add(Packages, UiLanguage.T("局域网同步"), "", "M2,5 H14 M10,1 L14,5 10,9 M14,11 H2 M6,7 L2,11 6,15", UiLanguage.T("连接手机..."), lanSync);
        Add(Packages, UiLanguage.T("云端同步"), "", "M4,13 A3,3 0 0 1 3.4,7 A4.6,4.6 0 0 1 12.5,6 A3.5,3.5 0 0 1 12,13 Z", UiLanguage.T("云图库..."), cloudSync);
        Add(LocalFiles, UiLanguage.T("导入图片"), "", Picture, UiLanguage.T("导入..."), pictures);
        Add(LocalFiles, UiLanguage.T("导入目录"), "", Folder, UiLanguage.T("导入..."), folder);
        Add(ExternalSources, UiLanguage.T("扫描 QQ 聊天表情"), UiLanguage.T("扫描本地 QQ 缓存目录，提取接收到的表情与个人表情"), Picture, UiLanguage.T("扫描..."), qq);
        if (wechat is not null)
            Add(ExternalSources, UiLanguage.T("扫描微信聊天表情"), UiLanguage.T("扫描本地微信缓存，提取聊天、个人与商店表情"), Picture, UiLanguage.T("扫描..."), wechat);
        Add(ExternalSources, UiLanguage.T("下载 TG 贴纸"), UiLanguage.T("从 Telegram 贴纸包链接下载贴纸"), Import, UiLanguage.T("下载..."), telegram);
        SizeChanged += (_, e) =>
        {
            foreach (var card in cards) card.SetCompact(e.NewSize.Width < 480);
        };
    }

    internal void SetCanExportSelected(bool enabled) => exportSelectedButton.IsEnabled = exportSeparatelyButton.IsEnabled = enabled;

    private Button Add(StackPanel group, string title, string detail, string glyph, string label, Action action, bool enabled = true)
    {
        var button = new Button { Style = (Style)FindResource("FluentPushButton"), Content = label,
            MinWidth = 110, IsEnabled = enabled };
        button.Click += (_, _) => action();
        var card = new SettingCard(title, detail, glyph, button);
        card.Cursor = enabled ? Cursors.Hand : Cursors.Arrow;
        button.IsEnabledChanged += (_, _) => card.Cursor = button.IsEnabled ? Cursors.Hand : Cursors.Arrow;
        card.MouseLeftButtonUp += (_, e) => { if (!e.Handled && button.IsEnabled) action(); };
        cards.Add(card);
        group.Children.Add(card);
        return button;
    }
}
