using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MakeSpace.Core;

/// <summary>How an item is measured and cleaned.</summary>
public enum ItemKind
{
    /// <summary>Delete files inside one or more folders.</summary>
    Files,
    /// <summary>Windows Update download cache (services are stopped first).</summary>
    WindowsUpdate,
    /// <summary>Delivery Optimization cache (cleared via the built-in cmdlet).</summary>
    DeliveryOptimization,
    /// <summary>Recycle Bin on every drive.</summary>
    RecycleBin,
    /// <summary>DISM /StartComponentCleanup.</summary>
    ComponentStore,
    /// <summary>Windows Disk Cleanup (cleanmgr) with the Downloads option forced off.</summary>
    DiskCleanup,
}

/// <summary>
/// A folder (or single file) to clean. <see cref="Path"/> may contain '*' in any segment,
/// e.g. <c>...\Packages\*\TempState</c>.
/// </summary>
/// <param name="Path">Folder or file path.</param>
/// <param name="Filter">File-name filter inside the folder.</param>
/// <param name="UseMinAge">Apply the user's "older than N days" setting (temp folders).</param>
/// <param name="FixedMinAgeDays">Always keep files newer than this many days.</param>
/// <param name="IsFile">Path is a single file rather than a folder.</param>
public sealed record CleanupTarget(
    string Path,
    string Filter = "*",
    bool UseMinAge = false,
    int FixedMinAgeDays = 0,
    bool IsFile = false);

public sealed class CleanupItem : INotifyPropertyChanged
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Group { get; init; }
    public string Description { get; init; } = "";
    public ItemKind Kind { get; init; } = ItemKind.Files;
    public IReadOnlyList<CleanupTarget> Targets { get; init; } = [];

    /// <summary>Process names (without .exe) that lock these files while running.</summary>
    public IReadOnlyList<string> LockingProcesses { get; init; } = [];

    /// <summary>False for actions whose savings can't be known in advance (DISM, Disk Cleanup).</summary>
    public bool CanMeasure => Kind is not (ItemKind.ComponentStore or ItemKind.DiskCleanup);

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    private long? _sizeBytes;
    /// <summary>Bytes that would be freed (null = not scanned yet / not measurable).</summary>
    public long? SizeBytes
    {
        get => _sizeBytes;
        set
        {
            if (Set(ref _sizeBytes, value)) OnPropertyChanged(nameof(SizeText));
        }
    }

    public string SizeText => SizeBytes is { } b ? Format.Size(b) : (CanMeasure ? "" : "varies");

    private string _status = "";
    public string Status
    {
        get => _status;
        set => Set(ref _status, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged(string? name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class Format
{
    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):N2} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):N1} MB",
        >= 1L << 10 => $"{bytes / 1024.0:N0} KB",
        0 => "0 KB",
        _ => $"{bytes} bytes",
    };
}
