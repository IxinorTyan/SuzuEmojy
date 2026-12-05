using System;
using System.IO;

namespace SuzuEmojy.Windows;

// An exclusive OS file handle arbitrates the same physical data directory
// across Windows login sessions. Never unlink the lock file: another process
// may already be opening that path. Process termination releases the handle.
internal static class LibraryRootLease
{
    // A read-only source can participate in the same file lock without write
    // permission if the lock already exists. Never treat sharing violations
    // as permission failures or bypass an active writer.
    internal static FileStream AcquireForRead(string data)
    {
        var root = RuntimePrimitives.ExistingPath(Path.GetFullPath(data));
        var path = Path.Combine(root, ".suzu-library.lock");
        RuntimePrimitives.EnsureNotReparse(path);
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException)
        {
            // On a writable library establish the lock before taking the snapshot.
            return Acquire(root);
        }
        catch (IOException error)
        {
            throw new IOException("无法共享读取图库，请关闭正在使用同一图库的其他实例后重试。", error);
        }
    }

    // Explicitly selected offline backup mode: the caller guarantees the source
    // is immutable for the duration. A pre-existing lock is never bypassed.
    internal static FileStream? AcquireBackupRead(string data)
    {
        var root = RuntimePrimitives.ExistingPath(Path.GetFullPath(data));
        var path = Path.Combine(root, ".suzu-library.lock");
        RuntimePrimitives.EnsureNotReparse(path);
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException)
        {
            try { return Acquire(root); }
            catch (Exception error) when (error is UnauthorizedAccessException || IsWriteProtected(error))
            {
                // Legacy read-only backups may have no lock file. Recheck
                // without File.Exists, which can hide an access-denied error.
                try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
                catch (FileNotFoundException) { return null; }
            }
        }
    }

    private static bool IsWriteProtected(Exception error) =>
        error is IOException io && ((io.HResult & 0xffff) == 19 ||
            io.InnerException is IOException inner && (inner.HResult & 0xffff) == 19);

    internal static FileStream Acquire(string data)
    {
        var root = RuntimePrimitives.ExistingPath(Directory.CreateDirectory(data).FullName);
        var path = Path.Combine(root, ".suzu-library.lock");
        RuntimePrimitives.EnsureNotReparse(path);
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error)
        {
            throw new IOException("无法独占图库目录，请关闭正在使用同一图库的其他实例后重试。", error);
        }
    }
}
