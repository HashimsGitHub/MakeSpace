using System.IO;
using System.Diagnostics;
using Microsoft.Win32;

namespace MakeSpace.Core;

/// <summary>Thrown when an item is deliberately not cleaned; the message says why.</summary>
public sealed class CleanupSkippedException(string reason) : Exception(reason);

/// <summary>Measures and cleans <see cref="CleanupItem"/>s. UI-agnostic and thread-safe per call.</summary>
public sealed class CleanupEngine(ProtectedPaths protectedPaths, IProgress<string>? log = null)
{
    /// <summary>Temp-folder files newer than this are kept (so running installers aren't broken).</summary>
    public int MinAgeDays { get; set; } = 1;

    // Include hidden/system files, but never follow junctions or symlinks out of a cache folder.
    private static readonly EnumerationOptions FileWalk = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    private static readonly EnumerationOptions DirWalk = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private static readonly string[] UpdateServices = ["wuauserv", "bits", "dosvc"];

    // ===================================================================================== Measure

    /// <summary>Bytes the item would free, or null when it can't be known in advance.</summary>
    public long? Measure(CleanupItem item, CancellationToken ct = default) => item.Kind switch
    {
        ItemKind.RecycleBin => NativeMethods.GetRecycleBinSize(),
        ItemKind.ComponentStore or ItemKind.DiskCleanup => null,
        _ => item.Targets.Sum(t => CollectFiles(t, ct, logSkips: false).Sum(f => SafeLength(f))),
    };

    // ===================================================================================== Clean

    /// <summary>Cleans the item and returns the bytes freed (0 for DISM / Disk Cleanup, which report nothing).</summary>
    public async Task<long> CleanAsync(CleanupItem item, CancellationToken ct = default)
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
                long before = Measure(item, ct) ?? 0;
                await RunAsync("powershell.exe",
                    "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Delete-DeliveryOptimizationCache -Force\"", ct);
                long after = Measure(item, ct) ?? 0;
                if (after > 0) DeleteTargets(item, ct); // fallback for anything the cmdlet left
                long freed = Math.Max(0, before - (Measure(item, ct) ?? 0));
                Log($"  {item.Name}: {Format.Size(freed)}");
                return freed;
            }

            case ItemKind.RecycleBin:
            {
                long size = NativeMethods.GetRecycleBinSize();
                NativeMethods.EmptyRecycleBin();
                Log($"  Recycle Bin emptied: {Format.Size(size)}");
                return size;
            }

            case ItemKind.ComponentStore:
                Log("  Running DISM component cleanup (this can take a while)...");
                await RunAsync("Dism.exe", "/Online /Cleanup-Image /StartComponentCleanup /Quiet /NoRestart", ct);
                Log("  DISM finished.");
                return 0;

            case ItemKind.DiskCleanup:
                await RunDiskCleanupAsync(ct);
                return 0;

            default:
                return 0;
        }
    }

    // ===================================================================================== Files

    private long DeleteTargets(CleanupItem item, CancellationToken ct)
    {
        long total = 0;
        foreach (var target in item.Targets)
        {
            ct.ThrowIfCancellationRequested();
            long freed = 0;
            int skipped = 0;

            foreach (var file in CollectFiles(target, ct, logSkips: true))
            {
                ct.ThrowIfCancellationRequested();
                long len = SafeLength(file);
                try
                {
                    if (file.IsReadOnly) file.IsReadOnly = false;
                    file.Delete();
                    freed += len;
                }
                catch
                {
                    skipped++; // in use or access denied - leave it
                }
            }

            foreach (var root in ExpandPattern(target.Path))
                if (!target.IsFile) RemoveEmptySubfolders(root);

            if (freed > 0 || skipped > 0)
                Log($"  {Format.Size(freed),10}  {target.Path}{(target.Filter == "*" ? "" : "\\" + target.Filter)}" +
                    (skipped > 0 ? $"  ({skipped} in-use files skipped)" : ""));
            total += freed;
        }
        return total;
    }

    private List<FileInfo> CollectFiles(CleanupTarget target, CancellationToken ct, bool logSkips)
    {
        var result = new List<FileInfo>();
        int age = target.FixedMinAgeDays > 0 ? target.FixedMinAgeDays : target.UseMinAge ? MinAgeDays : 0;
        DateTime cutoff = age > 0 ? DateTime.Now.AddDays(-age) : DateTime.MaxValue;

        foreach (var path in ExpandPattern(target.Path))
        {
            ct.ThrowIfCancellationRequested();
            if (protectedPaths.IsProtected(path))
            {
                if (logSkips) Log($"  SKIPPED (protected folder): {path}");
                continue;
            }

            try
            {
                if (target.IsFile)
                {
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.LastWriteTime < cutoff) result.Add(fi);
                    continue;
                }

                var dir = new DirectoryInfo(path);
                if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;

                foreach (var f in dir.EnumerateFiles(target.Filter, FileWalk))
                {
                    if (f.LastWriteTime < cutoff && !protectedPaths.IsProtected(f.FullName))
                        result.Add(f);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                // folder vanished or became inaccessible mid-scan - ignore
            }
        }
        return result;
    }

    private void RemoveEmptySubfolders(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            var dirs = new DirectoryInfo(root)
                .EnumerateDirectories("*", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                })
                .Select(d => d.FullName)
                .OrderByDescending(d => d.Length)
                .ToList();

            foreach (var d in dirs)
            {
                if (protectedPaths.IsProtected(d)) continue;
                try { Directory.Delete(d, recursive: false); } catch { /* not empty or in use */ }
            }
        }
        catch { /* ignore */ }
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

    private async Task RunAsync(string exe, string args, CancellationToken ct, bool quiet = false)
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
            if (p is null) return;
            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            var stderr = p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            string err = (await stderr).Trim();
            await stdout;
            if (!quiet && p.ExitCode != 0)
                Log($"  {exe} exited with code {p.ExitCode}{(err.Length > 0 ? ": " + err : "")}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (!quiet) Log($"  Could not run {exe}: {ex.Message}");
        }
    }

    private void Log(string message) => log?.Report(message);
}
