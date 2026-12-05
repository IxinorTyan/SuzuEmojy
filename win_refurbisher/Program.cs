using System;
using System.IO;
using System.Threading;
using SuzuEmojy.Windows;

internal static class Program
{
    // No UI loop: WIC codecs and COM cleanup run in the multithreaded apartment.
    [MTAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        bool backup = args.Length == 3 && args[2] == "--read-only-backup";
        if (args.Length != 2 && !backup)
        {
            Console.Error.WriteLine("用法：SuzuEmojy.LibraryRefurbisher.exe <旧图库 data 目录> <尚不存在的新目录> [--read-only-backup]");
            return 2;
        }
        var source = Path.GetFullPath(args[0]);
        var destination = args[1];

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        try
        {
            var validated = LibraryRefurbish.ValidatePaths(source, destination);
            source = validated.Source;
            destination = validated.Target;
            CheckPendingEdit(source);
            cancellation.Token.ThrowIfCancellationRequested();
            // The explicit backup option is for a disconnected, immutable copy.
            // A live library must always participate in the shared lock.
            using var lease = backup ? LibraryRootLease.AcquireBackupRead(source) : LibraryRootLease.AcquireForRead(source);
            if (lease is null)
                Console.Error.WriteLine("正在读取无锁的只读备份；请确保其他程序不会修改源目录。");
            else
                Console.Error.WriteLine("源图库可能保留空的协调锁文件；原图片和索引不作修改。");
            CheckPendingEdit(source);
            var result = LibraryRefurbish.Run(source, destination, cancellation.Token,
                (count, total) => Console.WriteLine($"已处理 {count}/{total}"));
            Console.WriteLine($"图库副本：{Path.GetFullPath(destination)}");
            Console.WriteLine($"共 {result.Images} 张，清洗 {result.Recleaned} 张（缩小 {result.Resized} 张），" +
                $"原样保留动图 {result.PreservedAnimations} 张，未清洗 {result.UnchangedBecauseUnreadable.Length} 张。");
            Console.WriteLine($"精确重复 {result.ExactDuplicateGroups.Length} 组，未合并。详见 refurbish-report.json。");
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("已取消。原图片和索引未修改，未发布新图库；源目录可能保留协调锁文件。");
            return 130;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void CheckPendingEdit(string source)
    {
        // A pending edit must be recovered by the desktop app.
        var journal = Path.Combine(RuntimePrimitives.ExistingPath(source), ".index-edit-journal.json");
        RuntimePrimitives.EnsureNotReparse(journal);
        bool pending;
        try { File.GetAttributes(journal); pending = true; }
        catch (FileNotFoundException) { pending = false; }
        if (pending)
            throw new IOException("请先启动桌面程序恢复未完成的图库编辑，再退出并运行独立翻新工具。");
    }
}
