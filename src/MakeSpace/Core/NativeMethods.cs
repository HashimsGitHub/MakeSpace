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
}
