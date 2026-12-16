using System.Collections.Concurrent;
using System.IO;
using System.Diagnostics;
using Microsoft.Win32;

namespace MakeSpace.Core;

/// <summary>Thrown when an item is deliberately not cleaned; the message says why.</summary>
public sealed class CleanupSkippedException(string reason) : Exception(reason);

/// <summary>
/// What a clean freed, and what is left behind.
/// <paramref name="Remaining"/> is the size the item would now measure, when the clean already
/// knows it - which saves walking the whole tree a second time just to refresh the UI.
/// Null means "not known, measure it".
/// </summary>
public readonly record struct CleanResult(long Freed, long? Remaining);

/// <summary>Measures and cleans <see cref="CleanupItem"/>s. UI-agnostic and thread-safe per call.</summary>
public sealed class CleanupEngine(ProtectedPaths protectedPaths, IProgress<string>? log = null)
{
    /// <summary>Temp-folder files newer than this are kept (so running installers aren't broken).</summary>
    public int MinAgeDays { get; set; } = 1;

    /// <summary>How many directories are worked on at once. See <see cref="ParallelWalker"/>.</summary>
    public int MaxParallelism { get; set; } = ParallelWalker.DefaultDop;

    private static readonly EnumerationOptions DirWalk = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private static readonly string[] UpdateServices = ["wuauserv", "bits", "dosvc"];

    // ===================================================================================== State

    /// <summary>Per-target counters, written from several walker threads at once.</summary>
    private sealed class TargetState(CleanupTarget target, DateTime cutoff)
    {
        public readonly CleanupTarget Target = target;
        public readonly DateTime Cutoff = cutoff;

        public long Freed;
        public long LeftBehind;   // bytes of files that were in use or denied
        public int SkippedCount;
        public long Measured;     // bytes seen, for a measure-only walk

        /// <summary>Subdirectories entered during the walk, so empty ones can be removed afterwards.</summary>
        public readonly ConcurrentBag<string> Directories = [];
    }

    // ===================================================================================== Measure

    /// <summary>Bytes the item would free, or null when it can't be known in advance.</summary>
    public long? Measure(CleanupItem item, CancellationToken ct = default) => item.Kind switch
    {
        ItemKind.RecycleBin => NativeMethods.GetRecycleBinSize(),
        ItemKind.ComponentStore or ItemKind.DiskCleanup => null,
        _ => MeasureFiles(item, ct),
    };

    /// <summary>
    /// Measures every item in one shared parallel walk. Much faster than measuring them one after
    /// another: the small items no longer wait behind the handful of large ones, and the workers
    /// stay busy until the very last directory is done.
    /// </summary>
    public Dictionary<CleanupItem, long?> MeasureAll(IEnumerable<CleanupItem> items, CancellationToken ct = default)
    {
        var list = items.ToList();
        var result = new Dictionary<CleanupItem, long?>(list.Count);
        var states = new Dictionary<CleanupItem, List<TargetState>>();
        var roots = new List<(string Dir, TargetState Ctx)>();

        foreach (var item in list)
        {
            if (item.Kind is ItemKind.RecycleBin)
            {
                result[item] = NativeMethods.GetRecycleBinSize();
                continue;
            }
            if (item.Kind is ItemKind.ComponentStore or ItemKind.DiskCleanup)
            {
                result[item] = null;
                continue;
            }

            var perItem = new List<TargetState>();
            foreach (var target in item.Targets)
                perItem.Add(AddRoots(target, roots, deleting: false));
            states[item] = perItem;
            result[item] = 0; // filled in after the walk
        }

        Walk(roots, (f, st) =>
        {
            if (f.LastWriteTime < st.Cutoff) Interlocked.Add(ref st.Measured, SafeLength(f));
        }, collectDirectories: false, ct);

        foreach (var (item, perItem) in states)
            result[item] = perItem.Sum(s => s.Measured);

        return result;
    }

    private long MeasureFiles(CleanupItem item, CancellationToken ct)
    {
        var roots = new List<(string, TargetState)>();
        var states = item.Targets.Select(t => AddRoots(t, roots, deleting: false)).ToList();

        Walk(roots, (f, st) =>
        {
            if (f.LastWriteTime < st.Cutoff) Interlocked.Add(ref st.Measured, SafeLength(f));
        }, collectDirectories: false, ct);

        return states.Sum(s => s.Measured);
    }

    // ===================================================================================== Clean

    /// <summary>Cleans the item and reports what it freed (0 for DISM / Disk Cleanup, which report nothing).</summary>
    public async Task<CleanResult> CleanAsync(CleanupItem item, CancellationToken ct = default)
    {
        switch (item.Kind)
        {
            case ItemKind.Files:
                return DeleteTargets(item, ct);

            case ItemKind.WindowsUpdate:
                // Downloaded updates may still be needed to finish installing after the restart.
                if (IsRestartPending())
                    throw new CleanupSkippedException("Windows has updates waiting for a restart. Restart, then clean again.");
                foreach (var s in UpdateServices) await RunAsync("net.exe", $"stop {s} /y", ct, quiet: true);
                try { return DeleteTargets(item, ct); }
                finally
                {
                    foreach (var s in UpdateServices) await RunAsync("net.exe", $"start {s}", CancellationToken.None, quiet: true);
                }

            case ItemKind.DeliveryOptimization:
            {
                long before = MeasureFiles(item, ct);
                await RunAsync("powershell.exe",
                    "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Delete-DeliveryOptimizationCache -Force\"", ct);
                long after = MeasureFiles(item, ct);

                long remaining = after;
                if (after > 0) remaining = DeleteTargets(item, ct).Remaining ?? 0; // fallback for anything the cmdlet left

                long freed = Math.Max(0, before - remaining);
                Log($"  {item.Name}: {Format.Size(freed)}");
                return new CleanResult(freed, remaining);
            }

            case ItemKind.RecycleBin:
            {
                long size = NativeMethods.GetRecycleBinSize();
                NativeMethods.EmptyRecycleBin();
                Log($"  Recycle Bin emptied: {Format.Size(size)}");
                return new CleanResult(size, NativeMethods.GetRecycleBinSize());
            }

            case ItemKind.ComponentStore:
            {
                // StartComponentCleanup re-walks the whole store and takes 5–15 minutes even when there is
                // nothing to reclaim, which is the usual case because Windows runs it itself during automatic
                // maintenance. DISM's own analysis answers "is there anything to do?" in well under a minute,
                // so ask that first. /English keeps the report parseable on non-English Windows.
                Log("  DISM: checking whether the component store needs cleaning...");
                string report = await RunAsync("Dism.exe", "/English /Online /Cleanup-Image /AnalyzeComponentStore", ct);
                var analysis = ComponentStoreAnalysis.Parse(report);
                if (analysis.CleanupRecommended == false)
                {
                    string when = analysis.LastCleanup is { } d ? $" (last cleaned {d})" : "";
                    Log($"  DISM: component store is already clean{when}, nothing to remove.");
                    return new CleanResult(0, null);
                }

                string why = analysis.ReclaimablePackages is int n and > 0
                    ? $"{n} superseded package(s) to remove"
                    : analysis.CleanupRecommended is null ? "could not read DISM's analysis, cleaning anyway" : "cleanup recommended";
                Log($"  DISM: {why}. Running component cleanup (this can take a while)...");
                await RunAsync("Dism.exe", "/Online /Cleanup-Image /StartComponentCleanup /Quiet /NoRestart", ct);
                Log("  DISM: component cleanup finished.");
                return new CleanResult(0, null);
            }

            case ItemKind.DiskCleanup:
                await RunDiskCleanupAsync(ct);
                return new CleanResult(0, null);

            default:
                return new CleanResult(0, null);
        }
    }

    // ===================================================================================== Files

    /// <summary>
    /// Deletes every matching file under the item's targets.
    ///
    /// The walk and the deletes happen together on the same parallel pass, so the tree is read once
    /// instead of three times (it used to be collected into a list, deleted from, and then walked
    /// again to tidy up empty folders). Nothing is buffered, so memory stays flat however many
    /// millions of files a Temp folder has collected.
    /// </summary>
    private CleanResult DeleteTargets(CleanupItem item, CancellationToken ct)
    {
        var roots = new List<(string, TargetState)>();
        var states = item.Targets.Select(t => AddRoots(t, roots, deleting: true)).ToList();

        Walk(roots, (f, st) =>
        {
            if (f.LastWriteTime >= st.Cutoff) return;

            long len = SafeLength(f);
            if (NativeMethods.TryDeleteFile(f.FullName))
            {
                Interlocked.Add(ref st.Freed, len);
            }
            else
            {
                Interlocked.Add(ref st.LeftBehind, len); // in use or access denied - leave it
                Interlocked.Increment(ref st.SkippedCount);
            }
        }, collectDirectories: true, ct);

        RemoveEmptyDirectories(states, ct);

        long total = 0, remaining = 0;
        foreach (var st in states)
        {
            if (st.Freed > 0 || st.SkippedCount > 0)
                Log($"  {Format.Size(st.Freed),10}  {st.Target.Path}{(st.Target.Filter == "*" ? "" : "\\" + st.Target.Filter)}" +
                    (st.SkippedCount > 0 ? $"  ({st.SkippedCount} in-use files skipped)" : ""));
            total += st.Freed;
            remaining += st.LeftBehind;
        }
        return new CleanResult(total, remaining);
    }

    /// <summary>
    /// Expands a target's path pattern into walk roots, handling single-file targets on the spot
    /// and dropping protected folders before any worker ever sees them.
    /// </summary>
    private TargetState AddRoots(CleanupTarget target, List<(string, TargetState)> roots, bool deleting)
    {
        int age = target.FixedMinAgeDays > 0 ? target.FixedMinAgeDays : target.UseMinAge ? MinAgeDays : 0;
        var state = new TargetState(target, age > 0 ? DateTime.Now.AddDays(-age) : DateTime.MaxValue);

        foreach (var path in ExpandPattern(target.Path))
        {
            if (protectedPaths.IsProtected(path))
            {
                if (deleting) Log($"  SKIPPED (protected folder): {path}");
                continue;
            }

            if (target.IsFile)
            {
                // A single named file: no walk needed.
                try
                {
                    var fi = new FileInfo(path);
                    if (!fi.Exists || fi.LastWriteTime >= state.Cutoff) continue;
                    long len = SafeLength(fi);
                    if (!deleting) state.Measured += len;
                    else if (NativeMethods.TryDeleteFile(fi.FullName)) state.Freed += len;
                    else { state.LeftBehind += len; state.SkippedCount++; }
                }
                catch { /* vanished between the check and the delete */ }
                continue;
            }

            try
            {
                var dir = new DirectoryInfo(path);
                if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                roots.Add((dir.FullName, state));
            }
            catch { /* folder vanished or became inaccessible */ }
        }

        return state;
    }

    private void Walk(
        List<(string Dir, TargetState Ctx)> roots,
        Action<FileInfo, TargetState> onFile,
        bool collectDirectories,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (roots.Count == 0) return;

        ParallelWalker.Walk(
            roots,
            st => st.Target.Filter,
            protectedPaths.IsProtected,
            onFile,
            collectDirectories ? (dir, st) => st.Directories.Add(dir) : null,
            ct,
            MaxParallelism);
    }

    /// <summary>
    /// Removes the folders left empty by the delete. They were recorded during the walk, so this
    /// costs no extra enumeration at all - it used to re-read the whole tree.
    /// Deepest level first, because a folder can only go once its children have.
    /// </summary>
    private void RemoveEmptyDirectories(IEnumerable<TargetState> states, CancellationToken ct)
    {
        var all = states
            .Where(s => !s.Target.IsFile)
            .SelectMany(s => s.Directories)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .GroupBy(Depth)
            .OrderByDescending(g => g.Key);

        var options = new ParallelOptions { MaxDegreeOfParallelism = MaxParallelism, CancellationToken = ct };
        foreach (var level in all)
        {
            // Every folder at the same depth is independent, so a level can go in parallel;
            // the levels themselves have to stay in order.
            Parallel.ForEach(level, options, d => NativeMethods.TryRemoveEmptyDirectory(d));
        }
    }

    private static int Depth(string path)
    {
        int n = 0;
        foreach (char c in path)
            if (c is '\\' or '/') n++;
        return n;
    }

    /// <summary>Expands '*' in any path segment, e.g. <c>C:\Users\me\AppData\Local\Packages\*\TempState</c>.</summary>
    public static IEnumerable<string> ExpandPattern(string pattern)
    {
        if (!pattern.Contains('*')) return [pattern];

        var parts = pattern.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<string> current = [parts[0] + "\\"];
        for (int i = 1; i < parts.Length; i++)
        {
            string seg = parts[i];
            current = seg.Contains('*')
                ? current.SelectMany(dir => SafeSubdirs(dir, seg)).ToList()
                : current.Select(dir => Path.Combine(dir, seg)).ToList();
        }
        return current;
    }

    private static IEnumerable<string> SafeSubdirs(string dir, string pattern)
    {
        try
        {
            return Directory.Exists(dir) ? Directory.GetDirectories(dir, pattern, DirWalk) : [];
        }
        catch
        {
            return [];
        }
    }

    private static long SafeLength(FileInfo f)
    {
        try { return f.Length; } catch { return 0; }
    }

    // ===================================================================================== Disk Cleanup

    /// <summary>
    /// Disk Cleanup handlers that only remove data Windows can recreate. Everything else stays OFF, including:
    /// Downloads, Recycle Bin, "User file versions" (File History backups), "Device Driver Packages"
    /// (removes driver rollback), "Language Pack", "Temporary Sync Files" (Offline Files),
    /// "Internet Cache Files" (contains Outlook's opened attachments), and Windows upgrade rollback files.
    /// An allow-list means a handler added by a future Windows update is never run by surprise.
    /// </summary>
    private static readonly string[] SafeDiskCleanupHandlers =
    [
        "Active Setup Temp Folders",
        "BranchCache",
        "D3D Shader Cache",
        "Delivery Optimization Files",
        "Diagnostic Data Viewer database files",
        "Downloaded Program Files",
        "Feedback Hub Archive log files",
        "Old ChkDsk Files",
        "RetailDemo Offline Content",
        "Setup Log Files",
        "System error memory dump files",
        "System error minidump files",
        "Temporary Files",
        "Temporary Setup Files",
        "Thumbnail Cache",
        "Update Cleanup",
        "Upgrade Discarded Files",
        "Windows Error Reporting Files",
    ];

    private async Task RunDiskCleanupAsync(CancellationToken ct)
    {
        const string root = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches";
        const string flag = "StateFlags0099";

        using var key = Registry.LocalMachine.OpenSubKey(root, writable: false);
        if (key is null) throw new CleanupSkippedException("Disk Cleanup is not available on this PC.");
        string[] handlers = key.GetSubKeyNames();

        void SetFlags(bool enable)
        {
            foreach (var h in handlers)
            {
                try
                {
                    using var hk = Registry.LocalMachine.OpenSubKey($@"{root}\{h}", writable: true);
                    if (hk is null) continue;
                    if (enable)
                        hk.SetValue(flag, SafeDiskCleanupHandlers.Contains(h, StringComparer.OrdinalIgnoreCase) ? 2 : 0, RegistryValueKind.DWord);
                    else
                        hk.DeleteValue(flag, throwOnMissingValue: false);
                }
                catch { /* some handlers are protected */ }
            }
        }

        try
        {
            SetFlags(true);
            Log("  Running Windows Disk Cleanup (safe options only)...");
            await RunAsync("cleanmgr.exe", "/sagerun:99", ct);
            Log("  Disk Cleanup finished.");
        }
        finally
        {
            SetFlags(false); // leave the normal Disk Cleanup UI untouched
        }
    }

    /// <summary>True when Windows is waiting for a restart to finish installing updates.</summary>
    public static bool IsRestartPending()
    {
        string[] keys =
        [
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending",
        ];
        foreach (var k in keys)
        {
            try
            {
                using var rk = Registry.LocalMachine.OpenSubKey(k);
                if (rk is not null) return true;
            }
            catch { /* ignore */ }
        }
        return false;
    }

    // ===================================================================================== Helpers

    /// <summary>Runs a system tool to completion and returns what it wrote to stdout (empty if it could not run).</summary>
    private async Task<string> RunAsync(string exe, string args, CancellationToken ct, bool quiet = false)
    {
        string path = Path.Combine(Environment.SystemDirectory, exe);
        if (exe.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase))
            path = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

        var psi = new ProcessStartInfo(path, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return "";
            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            var stderr = p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            string err = (await stderr).Trim();
            string output = await stdout;
            if (!quiet && p.ExitCode != 0)
                Log($"  {exe} exited with code {p.ExitCode}{(err.Length > 0 ? ": " + err : "")}");
            return output;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (!quiet) Log($"  Could not run {exe}: {ex.Message}");
            return "";
        }
    }

    private void Log(string message) => log?.Report(message);
}
