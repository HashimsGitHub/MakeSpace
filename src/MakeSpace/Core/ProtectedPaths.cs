using System.IO;
using Microsoft.Win32;

namespace MakeSpace.Core;

/// <summary>
/// Folders that are never touched, at any depth:
///  - your personal folders: Downloads (wherever it has been moved to), Desktop, Documents, Pictures, Music, Videos
///  - Outlook's attachment folder (SecureTemp / Content.Outlook): attachments opened from classic Outlook
///    live there, and if you edit one and press Save, your changes are saved only in that folder.
/// </summary>
public sealed class ProtectedPaths
{
    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    /// <summary>Every protected folder.</summary>
    public IReadOnlyList<string> Paths { get; }

    /// <summary>Your personal folders only (shown in the app header).</summary>
    public IReadOnlyList<string> UserFolders { get; }

    public ProtectedPaths()
    {
        var user = new List<string>();

        // Real Downloads location (handles Downloads moved to another drive or OneDrive)
        if (NativeMethods.TryGetKnownFolder(FolderIdDownloads, out var downloads)) user.Add(downloads);
        user.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));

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
            if (!string.IsNullOrWhiteSpace(p)) user.Add(p);
        }

        var all = new List<string>(user);
        all.AddRange(OutlookAttachmentFolders());

        UserFolders = Clean(user);
        Paths = Clean(all);
    }

    public bool IsProtected(string path)
    {
        var full = Normalize(path);
        foreach (var p in Paths)
        {
            if (full.Equals(p, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(p + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Classic Outlook's "SecureTemp" folder for opened attachments. The default is
    /// INetCache\Content.Outlook; a custom location can be set in the OutlookSecureTempFolder registry value.
    /// </summary>
    private static IEnumerable<string> OutlookAttachmentFolders()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.Combine(local, "Microsoft", "Windows", "INetCache", "Content.Outlook");
        yield return Path.Combine(local, "Microsoft", "Windows", "Temporary Internet Files", "Content.Outlook");

        foreach (var version in new[] { "16.0", "15.0", "14.0" })
        {
            foreach (var root in new[] { @"Software\Microsoft\Office", @"Software\Policies\Microsoft\Office" })
            {
                string? value = null;
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey($@"{root}\{version}\Outlook\Security");
                    value = key?.GetValue("OutlookSecureTempFolder") as string;
                }
                catch { /* ignore */ }
                if (!string.IsNullOrWhiteSpace(value))
                    yield return Environment.ExpandEnvironmentVariables(value);
            }
        }
    }

    private static List<string> Clean(IEnumerable<string> paths) => paths
        .Where(p => !string.IsNullOrWhiteSpace(p))
        .Select(Normalize)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    private static string Normalize(string path)
    {
        try { path = Path.GetFullPath(path); } catch { /* keep as is */ }
        return path.TrimEnd('\\', '/');
    }
}
