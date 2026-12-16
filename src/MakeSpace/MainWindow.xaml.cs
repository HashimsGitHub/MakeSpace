using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using MakeSpace.Core;
using Microsoft.Win32;

namespace MakeSpace;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<CleanupItem> _items;
    private readonly ProtectedPaths _protected = new();
    private readonly IProgress<string> _log;
    private readonly StringBuilder _logText = new();
    private readonly DriveInfo _systemDrive;
    private CancellationTokenSource? _cts;
    private bool _busy;

    public MainWindow()
    {
        InitializeComponent();
        FitToScreen();

        _log = new Progress<string>(AppendLog); // created on the UI thread, so reports marshal back to it
        _systemDrive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");

        _items = new ObservableCollection<CleanupItem>(Catalog.Build());
        foreach (var item in _items)
            item.PropertyChanged += OnItemChanged;
        ((CollectionViewSource)Resources["ItemsView"]).Source = _items;

        ProtectedText.Text = "Never touched: " + string.Join("  •  ",
            _protected.UserFolders.Select(p => Path.GetFileName(p)).Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase));

        AppendLog($"MakeSpace {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)} — {DateTime.Now:g}");
        AppendLog("Protected folders (never touched):");
        foreach (var p in _protected.Paths) AppendLog("  " + p);

        RefreshDrive();
        Loaded += async (_, _) => await ScanAsync();
    }

    // ============================================================================ Scan

    private async Task ScanAsync()
    {
        if (_busy) return;
        SetBusy(true, "Scanning…");
        var engine = CreateEngine();
        var ct = _cts!.Token;
        AppendLog("");
        AppendLog("Scanning…");

        try
        {
            foreach (var item in _items) item.Status = "Scanning…";

            // One shared parallel walk for every item, rather than one item at a time.
            var sizes = await Task.Run(() => engine.MeasureAll(_items, ct), ct);
            foreach (var item in _items)
            {
                if (sizes.TryGetValue(item, out var size)) item.SizeBytes = size;
                item.Status = "";
            }

            long total = _items.Where(i => i.CanMeasure).Sum(i => i.SizeBytes ?? 0);
            AppendLog($"Scan complete: {Format.Size(total)} of junk found.");
            SetStatus($"Found {Format.Size(total)} of junk");
        }
        catch (OperationCanceledException)
        {
            foreach (var i in _items) if (i.Status == "Scanning…") i.Status = "";
            SetStatus("Scan cancelled");
        }
        finally
        {
            SetBusy(false);
        }
    }

    // ============================================================================ Clean

    private async Task CleanAsync()
    {
        if (_busy) return;
        var selected = _items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "Select at least one item to clean.", "MakeSpace",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        long estimate = selected.Sum(i => i.SizeBytes ?? 0);
        var confirm = MessageBox.Show(this,
            $"Clean {selected.Count} item(s), about {Format.Size(estimate)}?\n\n" +
            "Downloads, Documents, Desktop, Pictures, Music and Videos are never touched." +
            (selected.Any(i => i.Kind == ItemKind.RecycleBin) ? "\n\nThe Recycle Bin will be emptied permanently." : ""),
            "MakeSpace", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        // Apps that lock their cache files while running
        var running = selected
            .SelectMany(i => i.LockingProcesses)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => Process.GetProcessesByName(n).Length > 0)
            .ToList();
        if (running.Count > 0)
        {
            var answer = MessageBox.Show(this,
                $"These apps are open and lock their cache files:\n\n    {string.Join(", ", running)}\n\n" +
                "Yes = close them now. Save any open work first: browsers restore your tabs,\n" +
                "but unsaved work in other apps may be lost.\n" +
                "No = skip their caches this time",
                "Close open apps?", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
            if (answer == MessageBoxResult.Cancel) return;
            if (answer == MessageBoxResult.Yes)
            {
                await CloseProcessesAsync(running);
            }
            else
            {
                selected = selected
                    .Where(i => !i.LockingProcesses.Any(p => running.Contains(p, StringComparer.OrdinalIgnoreCase)))
                    .ToList();
            }
        }

        SetBusy(true, "Cleaning…");
        var engine = CreateEngine();
        var ct = _cts!.Token;
        long freeBefore = SafeFreeSpace();
        long freedTotal = 0;
        AppendLog("");
        AppendLog($"Cleaning {selected.Count} item(s)…");

        try
        {
            async Task<long> RunItemAsync(CleanupItem item)
            {
                ct.ThrowIfCancellationRequested();
                item.Status = "Cleaning…";
                AppendLog(item.Name);

                CleanResult result;
                try
                {
                    result = await Task.Run(() => engine.CleanAsync(item, ct), ct);
                }
                catch (CleanupSkippedException skip)
                {
                    item.Status = "Skipped: " + skip.Message;
                    AppendLog("  Skipped: " + skip.Message);
                    return 0;
                }

                // The clean usually already knows what it left behind, so only re-measure when it doesn't.
                item.SizeBytes = result.Remaining ?? await Task.Run(() => engine.Measure(item, ct), ct);
                item.Status = item.CanMeasure
                    ? (result.Freed > 0 ? $"Freed {Format.Size(result.Freed)}" : "Nothing to remove")
                    : "Done";
                return result.Freed;
            }

            // DISM spends its minutes waiting on the servicing stack, not the disk, so it runs alongside the
            // file deletes instead of adding to them. Disk Cleanup's "Update Cleanup" handler uses that same
            // servicing stack, so it is the one item that waits for DISM to finish first.
            var dism = selected.FirstOrDefault(i => i.Kind == ItemKind.ComponentStore);
            Task<long>? dismTask = dism is null ? null : RunItemAsync(dism);

            foreach (var item in selected.Where(i => i != dism))
            {
                if (item.Kind == ItemKind.DiskCleanup && dismTask is not null)
                {
                    SetStatus("Waiting for DISM before Disk Cleanup…");
                    freedTotal += await dismTask;
                    dismTask = null;
                }
                SetStatus($"Cleaning {item.Name}…");
                freedTotal += await RunItemAsync(item);
            }

            if (dismTask is not null)
            {
                SetStatus($"Waiting for {dism!.Name}…");
                freedTotal += await dismTask;
            }

            long freeAfter = SafeFreeSpace();
            long driveGain = Math.Max(0, freeAfter - freeBefore);
            RefreshDrive();

            string summary = $"Cleaned {Format.Size(Math.Max(freedTotal, driveGain))}. " +
                             $"Free space on {_systemDrive.Name.TrimEnd('\\')}: {Format.Size(freeBefore)} → {Format.Size(freeAfter)}";
            AppendLog("");
            AppendLog(summary);
            SetStatus($"Freed {Format.Size(Math.Max(freedTotal, driveGain))}");
            MessageBox.Show(this, summary, "MakeSpace", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            foreach (var i in selected) if (i.Status == "Cleaning…") i.Status = "Cancelled";
            AppendLog("Cancelled.");
            SetStatus("Cancelled");
            RefreshDrive();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task CloseProcessesAsync(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    // Ask nicely first (lets browsers save their session), then force.
                    if (p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow();
                }
                catch { /* ignore */ }
            }
        }

        await Task.Delay(2500);

        foreach (var name in names)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* ignore */ }
                finally { p.Dispose(); }
            }
        }

        await Task.Delay(1000);
        AppendLog("Closed: " + string.Join(", ", names));
    }

    // ============================================================================ UI helpers

    /// <summary>
    /// Shrinks the window to fit the screen's work area (screen minus taskbar), so the title bar
    /// with minimize / maximize / close is never pushed off-screen on small or scaled displays.
    /// </summary>
    private void FitToScreen()
    {
        var work = SystemParameters.WorkArea; // in device-independent pixels, so display scaling is accounted for
        const double margin = 24;
        Width = Math.Min(Width, work.Width - margin);
        Height = Math.Min(Height, work.Height - margin);
        MinWidth = Math.Min(MinWidth, Width);
        MinHeight = Math.Min(MinHeight, Height);

        // Belt and braces: after the window is placed, pull it back inside the work area if needed.
        Loaded += (_, _) =>
        {
            if (Top < work.Top) Top = work.Top;
            if (Left < work.Left) Left = work.Left;
        };
    }

    private CleanupEngine CreateEngine()
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        return new CleanupEngine(_protected, _log) { MinAgeDays = SelectedMinAge() };
    }

    private int SelectedMinAge() =>
        MinAgeCombo.SelectedItem is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out var d) ? d : 1;

    private void SetBusy(bool busy, string? status = null)
    {
        _busy = busy;
        ScanButton.IsEnabled = !busy;
        CleanButton.IsEnabled = !busy;
        OptionsPanel.IsEnabled = !busy;
        ItemsList.IsEnabled = !busy;
        BusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (status is not null) SetStatus(status);
    }

    private void SetStatus(string text) => StatusText.Text = text;

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CleanupItem.IsSelected) or nameof(CleanupItem.SizeBytes))
            Dispatcher.BeginInvoke(new Action(UpdateTotal));
    }

    private void UpdateTotal()
    {
        var selected = _items.Where(i => i.IsSelected).ToList();
        long total = selected.Sum(i => i.SizeBytes ?? 0);
        bool extra = selected.Any(i => !i.CanMeasure);
        TotalText.Text = Format.Size(total) + (extra ? " +" : "");
        TotalText.ToolTip = extra ? "Plus whatever DISM / Disk Cleanup can remove (not known in advance)." : null;
    }

    private void RefreshDrive()
    {
        try
        {
            long total = _systemDrive.TotalSize, free = _systemDrive.AvailableFreeSpace;
            string label = string.IsNullOrWhiteSpace(_systemDrive.VolumeLabel) ? "Local Disk" : _systemDrive.VolumeLabel;
            DriveTitle.Text = $"{label} ({_systemDrive.Name.TrimEnd('\\')})";
            DriveBar.Value = total > 0 ? 100.0 * (total - free) / total : 0;
            DriveText.Text = $"{Format.Size(free)} free of {Format.Size(total)}";
        }
        catch
        {
            DriveText.Text = "Drive information unavailable";
        }
    }

    private long SafeFreeSpace()
    {
        try { return _systemDrive.AvailableFreeSpace; } catch { return 0; }
    }

    private void AppendLog(string line)
    {
        _logText.AppendLine(line);
        LogBox.AppendText(line + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    // ============================================================================ Event handlers

    private async void Scan_Click(object sender, RoutedEventArgs e) => await ScanAsync();

    private async void Clean_Click(object sender, RoutedEventArgs e) => await CleanAsync();

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        SetStatus("Cancelling…");
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var i in _items) i.IsSelected = true;
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var i in _items) i.IsSelected = false;
    }

    private async void MinAge_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _busy) return; // fires once during InitializeComponent
        await ScanAsync();
    }

    private void SaveLog_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            FileName = $"makespace-{DateTime.Now:yyyyMMdd-HHmm}.log",
            Filter = "Log files (*.log)|*.log|Text files (*.txt)|*.txt",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        };
        if (dlg.ShowDialog(this) == true)
            File.WriteAllText(dlg.FileName, _logText.ToString());
    }
}
