using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SuzuEmojy.Windows.Desktop;

namespace SuzuEmojy.Windows;

public partial class MainWindow
{
    private WeChatOleDropBridge? wechatOle;
    private WeChatNativeDragSource? wechatNative;
    internal string? StandardWeChatIdentity { get; set; }
    internal System.Action<string>? WeChatOleDiagnostics { get; set; }

    internal bool RouteWeChatDrop(Point screenPoint, bool drop, WeChatDropFile[]? files = null)
    {
        if (!OnGalleryPage || !CanQueueImport) return false;
        var local = PointFromScreen(screenPoint);
        if (InputHitTest(local) is not DependencyObject hit) return false;
        string? category = current?.Name;
        bool accepted = false;
        for (var node = hit; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is Button button && categoryButtons.Find(pair => ReferenceEquals(pair.Button, button)) is { Button: not null } pair)
            {
                if (pair.Category.Name is "全部表情" or "新建分类") return false;
                category = pair.Category.Name;
                accepted = true; break;
            }
            if (ReferenceEquals(node, Categories)) return false; // all/new are not classification targets
            if (ReferenceEquals(node, GalleryPage)) { accepted = true; break; }
        }
        if (!accepted) return false;
        if (!drop) return true;
        if (files is null) return false;
        _ = ImportWeChatFiles(files, category);
        return true;
    }

    internal System.Threading.Tasks.Task ImportWeChatFiles(WeChatDropFile[] files, string? category) =>
        imports.Enqueue(new(new("wx_drag", Category: category, WeChatFiles: files)));
}
