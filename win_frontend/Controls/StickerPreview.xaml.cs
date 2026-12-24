using System;
using System.IO;
using System.Windows.Controls;
using System.Windows.Media;

namespace SuzuEmojy.Windows.Controls;

public partial class StickerPreview : UserControl
{
    private const int FrameInset = 16;
    internal double PictureSide => Picture.Height;

    internal StickerPreview() => InitializeComponent();

    internal void Configure(int size, System.Windows.ResourceDictionary palette)
    {
        Width = Math.Max(size, 220);
        Picture.MaxWidth = Picture.Height = size - FrameInset;
        // Popups render in a separate window; copy only the brushes this view uses.
        foreach (string key in new[] { "PreviewSurface", "PreviewEdge", "Ink", "Hint", "Divider" })
            Resources[key] = palette[key];
    }

    internal void ShowSticker(Sticker item, ImageSource source, ImageDetails details = default)
    {
        var format = Path.GetExtension(item.Path).TrimStart('.').ToUpperInvariant();
        FormatAndSize.Text = $"{format}   ·   {details.Width} × {details.Height}";
        FileSize.Text = details.Bytes switch
        {
            < 1024 => $"{details.Bytes} B",
            < 1024 * 1024 => $"{details.Bytes / 1024d:0.#} KB",
            _ => $"{details.Bytes / (1024d * 1024):0.##} MB"
        };
        CategoryLabel.Text = UiLanguage.T("分类夹");
        KeywordLabel.Text = UiLanguage.T("关键词");
        Categories.Text = item.Categories.Length == 0 ? UiLanguage.T("无") : string.Join("、", item.Categories);
        Keywords.Text = string.IsNullOrWhiteSpace(item.Keywords) ? UiLanguage.T("无") : item.Keywords;
        Picture.Source = source;
        Scroller.ScrollToTop();
    }
}
