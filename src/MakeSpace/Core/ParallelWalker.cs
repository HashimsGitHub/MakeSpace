using System.Collections.Concurrent;
using System.IO;

namespace MakeSpace.Core;

/// <summary>
/// A work-stealing parallel directory walk.
///
/// Deleting (and measuring) junk is latency-bound, not CPU-bound: every file operation is a round
/// trip through the filesystem filter stack, where Defender and friends get a say. A single thread
/// therefore spends almost all its time blocked, which is why the serial walk felt so slow. Running
/// a bounded number of workers over a shared queue of directories keeps many of those round trips
/// in flight at once while using very little CPU.
///
/// Why these choices:
///  - dedicated threads at <see cref="ThreadPriority.BelowNormal"/>, not the thread pool: the pool
///    injects blocked threads only slowly, and below-normal means the UI and every other app on the
///    machine preempts the cleanup instead of competing with it;
///  - a bounded worker count, so we never flood the disk queue or the scheduler;
///  - a LIFO queue holding directories (not files), so the walk is depth-first and memory stays
///    proportional to the tree's width, not to the number of files found.
/// </summary>
internal static class ParallelWalker
{
    /// <summary>
    /// Worker count. Oversubscribed on purpose: the workers are nearly always blocked on I/O, so
    /// more of them means more outstanding operations without more CPU. Capped so a 32-core machine
    /// doesn't thrash the disk queue.
    /// </summary>
    public static readonly int DefaultDop = Math.Clamp(Environment.ProcessorCount * 2, 4, 16);

    /// <summary>Files: include hidden/system, never follow a junction or symlink out of the tree.</summary>
    private static readonly EnumerationOptions TopFiles = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    private static readonly EnumerationOptions TopDirs = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    /// <summary>
    /// Walks every root in parallel, calling <paramref name="onFile"/> for each matching file.
    /// </summary>
    /// <param name="roots">Starting directories, each with the caller's own context object.</param>
    /// <param name="filter">File-name filter to apply in every directory of that context.</param>
    /// <param name="isExcluded">Prunes a whole subtree (used for protected folders).</param>
    /// <param name="onFile">Called on a worker thread; must be thread-safe.</param>
    /// <param name="onDirectory">Called once per subdirectory entered; must be thread-safe.</param>
    public static void Walk<T>(
        IReadOnlyList<(string Dir, T Ctx)> roots,
        Func<T, string> filter,
        Func<string, bool> isExcluded,
        Action<FileInfo, T> onFile,
        Action<string, T>? onDirectory,
        CancellationToken ct,
        int dop = 0)
    {
        if (roots.Count == 0) return;
        if (dop <= 0) dop = DefaultDop;
        // Deliberately NOT scaled down for a small number of roots: the single biggest target is one
        // root (your Temp folder) holding a huge tree, and capping on the root count would throttle
        // exactly that case. An idle worker is blocked on the queue and costs nothing.

        // A LIFO queue keeps the walk depth-first, so pending work stays small.
        using var queue = new BlockingCollection<(string Dir, T Ctx)>(new ConcurrentStack<(string, T)>());

        // Directories handed out but not yet finished. The last one to finish closes the queue,
        // which is what lets the workers block on it rather than spin.
        long outstanding = roots.Count;
        foreach (var r in roots) queue.Add(r);

        void Worker()
        {
            try
            {
                foreach (var (dir, ctx) in queue.GetConsumingEnumerable(ct))
                {
                    try
                    {
                        var di = new DirectoryInfo(dir);

                        try
                        {
                            // FileInfo from an enumeration carries its length and attributes with it,
                            // so reading them below costs no extra syscall.
                            foreach (var f in di.EnumerateFiles(filter(ctx), TopFiles))
                            {
                                if (ct.IsCancellationRequested) break;
                                onFile(f, ctx);
                            }
                        }
                        catch { /* folder vanished or became inaccessible mid-walk */ }

                        try
                        {
                            foreach (var sub in di.EnumerateDirectories("*", TopDirs))
                            {
                                if (ct.IsCancellationRequested) break;
                                if (isExcluded(sub.FullName)) continue;
                                onDirectory?.Invoke(sub.FullName, ctx);
                                Interlocked.Increment(ref outstanding);
                                try { queue.Add((sub.FullName, ctx)); }
                                catch { Interlocked.Decrement(ref outstanding); }
                            }
                        }
                        catch { /* as above */ }
                    }
                    finally
                    {
                        if (Interlocked.Decrement(ref outstanding) == 0) queue.CompleteAdding();
                    }
                }
            }
            catch (OperationCanceledException) { /* the caller rethrows on its own thread */ }
            catch (InvalidOperationException) { /* queue completed while we were adding */ }
        }

        var threads = new Thread[dop];
        for (int i = 0; i < dop; i++)
        {
            threads[i] = new Thread(Worker, 256 * 1024)
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal, // never starve the UI or other apps
                Name = "MakeSpace walker " + i,
            };
            threads[i].Start();
        }
        foreach (var t in threads) t.Join();

        ct.ThrowIfCancellationRequested();
    }
}
