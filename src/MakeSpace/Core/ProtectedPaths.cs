using System.IO;
namespace MakeSpace.Core;

/// <summary>
/// Folders that are never touched, at any depth: Downloads (wherever it has been moved to),
/// Desktop, Documents, Pictures, Music and Videos.
/// </summary>
public sealed class ProtectedPaths
{
    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    public IReadOnlyList<string> Paths { get; }

    public ProtectedPaths()
    {
        var list = new List<string>();

        // Real Downloads location (handles Downloads moved to another drive or OneDrive)
        if (NativeMethods.TryGetKnownFolder(FolderIdDownloads, out var downloads)) list.Add(downloads);
        list.Add(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));

        foreach (var f in new[]
                 {
                     Environment.SpecialFolder.Desktop,
                     Environment.SpecialFolder.MyDocuments,
                     Environment.SpecialFolder.MyPictures,
                     Environment.SpecialFolder.MyMusic,
                     Environment.SpecialFolder.MyVideos,
                 })
        {
            var p = Environment.GetFolderPath(f);
            if (!string.IsNullOrWhiteSpace(p)) list.Add(p);
        }

        Paths = list
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool IsProtected(string path)
    {
        var full = Normalize(path);
        foreach (var p in Paths)
        {
            if (full.Equals(p, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(p + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string Normalize(string path)
    {
        try { path = System.IO.Path.GetFullPath(path); } catch { /* keep as is */ }
        return path.TrimEnd('\\', '/');
    }
}
