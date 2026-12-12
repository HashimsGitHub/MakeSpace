using System.Runtime.InteropServices;

namespace MakeSpace.Core;

internal static class NativeMethods
{
    // ---- Known folders --------------------------------------------------------------------

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    public static bool TryGetKnownFolder(Guid id, out string path)
    {
        path = "";
        try
        {
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var ptr) != 0) return false;
            try { path = Marshal.PtrToStringUni(ptr) ?? ""; }
            finally { Marshal.FreeCoTaskMem(ptr); }
            return path.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    // ---- Recycle Bin ----------------------------------------------------------------------
    // The app is built for 64-bit Windows only (x64 / ARM64), where this struct uses natural 8-byte packing.

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
    private static extern int SHQueryRecycleBin(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHEmptyRecycleBinW")]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    private const uint SHERB_NOCONFIRMATION = 0x1;
    private const uint SHERB_NOPROGRESSUI = 0x2;
    private const uint SHERB_NOSOUND = 0x4;

    public static long GetRecycleBinSize()
    {
        try
        {
            var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            return SHQueryRecycleBin(null, ref info) == 0 ? info.i64Size : 0;
        }
        catch
        {
            return 0;
        }
    }

    public static void EmptyRecycleBin()
    {
        try { SHEmptyRecycleBin(IntPtr.Zero, null, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND); }
        catch { /* an already-empty bin returns an error code; nothing to do */ }
    }

    // ---- Fast file deletion ---------------------------------------------------------------
    // File.Delete / Directory.Delete throw on every file that is locked or access-denied, and a
    // cache folder can hold thousands of those. Throwing and unwinding an exception costs far more
    // than the delete itself, so the hot path calls Win32 directly and reads a bool instead.

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int FileAttributeNormal = 0x80;

    [DllImport("kernel32.dll", EntryPoint = "DeleteFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteFileW(string lpFileName);

    [DllImport("kernel32.dll", EntryPoint = "RemoveDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveDirectoryW(string lpPathName);

    [DllImport("kernel32.dll", EntryPoint = "SetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileAttributesW(string lpFileName, int dwFileAttributes);

    /// <summary>
    /// Win32 refuses a path at or over MAX_PATH unless it is prefixed, and the prefix also turns off
    /// path normalisation - which is safe here because every path comes from a directory enumeration
    /// and is already full and normalised.
    /// </summary>
    private static string Extended(string path) =>
        path.Length < 260 || path.StartsWith(@"\\", StringComparison.Ordinal) ? path : @"\\?\" + path;

    /// <summary>Deletes a file. Returns false when it is in use or access is denied.</summary>
    public static bool TryDeleteFile(string path)
    {
        string p = Extended(path);
        if (DeleteFileW(p)) return true;

        int err = Marshal.GetLastWin32Error();
        if (err is ErrorFileNotFound or ErrorPathNotFound) return true; // someone beat us to it

        // Read-only, hidden or system files need their attributes cleared first. Only worth a
        // syscall on the files that actually failed, rather than on every file up front.
        if (err == ErrorAccessDenied && SetFileAttributesW(p, FileAttributeNormal) && DeleteFileW(p))
            return true;

        return false;
    }

    /// <summary>Deletes a directory only if it is empty. Returns false otherwise.</summary>
    public static bool TryRemoveEmptyDirectory(string path)
    {
        string p = Extended(path);
        if (RemoveDirectoryW(p)) return true;

        int err = Marshal.GetLastWin32Error();
        if (err is ErrorFileNotFound or ErrorPathNotFound) return true;
        if (err == ErrorAccessDenied && SetFileAttributesW(p, FileAttributeNormal) && RemoveDirectoryW(p))
            return true;

        return false;
    }
}
