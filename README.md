# MakeSpace

A lightweight Windows 11 Tool to remove junk files and frees up far more space as compared to any other tool out there - kudos to Claude.

It removes temporary files and caches that Windows and your apps rebuild on their own, and it **never touches your Downloads folder**.

![Windows 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4) ![.NET 10](https://img.shields.io/badge/.NET-10-512BD4) ![x64 | ARM64](https://img.shields.io/badge/arch-x64%20%7C%20ARM64-555)
<img width="1350" height="944" alt="image" src="https://github.com/user-attachments/assets/41747847-22aa-42eb-b486-0da0d11caf02" />

## Features

- **Scan first, then clean.** Shows how much each item will free before anything is deleted.
- **Pick what to clean** with checkboxes, grouped into Temporary files, Windows, Browsers and Apps.
- **Fast.** Scanning and cleaning work on many folders at once instead of one file at a time, so a
  big Temp folder or browser cache clears in a fraction of the time. The work runs at below-normal
  priority and streams rather than buffering, so the window stays responsive and the rest of your
  PC keeps running normally while it works.
- **Windows 11 look.** Follows your light or dark mode and accent colour.
- **Safe by design.**
  - Downloads, Desktop, Documents, Pictures, Music and Videos are protected at every level. Downloads is found even if you moved it to another drive or OneDrive.
  - Outlook's opened-attachments folder (`Content.Outlook`) is protected, because edits saved to an attachment opened from classic Outlook exist only there.
  - Browser history, cookies, saved passwords and logins are kept. Only the caches are removed.
  - Junctions and symbolic links are never followed out of a cache folder.
  - Temp files newer than 1 day are kept by default, so installers that are running don't break.
  - Files that are in use are skipped, not forced.
  - Windows Update downloads are skipped while updates are waiting for a restart.
  - DISM component cleanup runs alongside the file deletes rather than after them, and is skipped
    entirely when DISM's own analysis reports nothing to reclaim (the usual case, because Windows
    runs this cleanup itself during automatic maintenance).
  - The optional Disk Cleanup step runs only an allow-list of safe options. It never runs Downloads, Recycle Bin, File History versions, driver packages or Windows rollback files.
  - `C:\Windows\Installer` and Windows rollback files (`Windows.old`) are left alone.
- **Asks before closing open apps** whose caches are locked, such as browsers, Teams and Discord.
- **Log of every action**, which you can save to a file.

## What it cleans

| Group | Items |
|---|---|
| Temporary files | Your Temp folder, `C:\Windows\Temp`, Microsoft Store app temp folders |
| Windows | Windows Update downloads, Delivery Optimization cache, error reports, crash dumps, thumbnail and icon cache, legacy internet cache, Defender scan history (>30 days), old log archives, Recycle Bin*, DISM component cleanup, Disk Cleanup* |
| Browsers | Chrome, Edge, Brave, Vivaldi, Opera, Firefox (cache only) |
| Apps | Teams, Discord, Slack, VS Code, Spotify, Zoom and OneDrive logs, GPU shader caches (DirectX, NVIDIA, AMD, Intel), npm, pip, Yarn and NuGet caches |

\* Off by default. Tick them yourself if you want them.

## Download

Get the latest `.exe` from the **[Releases](../../releases)** page:

- `MakeSpace-win-x64.exe` for most laptops and desktops (Intel / AMD)
- `MakeSpace-win-arm64.exe` for Snapdragon / ARM laptops

It's a single portable file, so there's nothing to install. Windows asks for administrator rights when it starts, because cleaning system folders needs them.

> **SmartScreen warning:** the app isn't code-signed, so Windows may show "Windows protected your PC" the first time. Click **More info → Run anyway**, or build it yourself from source.

## Build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
git clone https://github.com/HashimsGitHub/MakeSpace.git
cd MakeSpace

# run it
dotnet run --project src/MakeSpace

# or build a single portable .exe
dotnet publish src/MakeSpace -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```

You can also open `MakeSpace.slnx` in Visual Studio 2022 (17.14+) or 2026.

### Automatic builds and releases

GitHub Actions (`.github/workflows/build.yml`) builds x64 and ARM64 executables on every push. To publish a release with the `.exe` files attached, push a version tag:

```powershell
git tag v1.0.0
git push origin v1.0.0
```

## PowerShell version

If you prefer a script, [`scripts/Clean-JunkFiles.ps1`](scripts/Clean-JunkFiles.ps1) does the same cleanup from an elevated PowerShell window:

```powershell
Set-ExecutionPolicy -Scope Process Bypass -Force
.\scripts\Clean-JunkFiles.ps1 -DryRun   # preview only
.\scripts\Clean-JunkFiles.ps1           # clean
.\scripts\Clean-JunkFiles.ps1 -RunDiskCleanup
```

## Project layout

```
src/MakeSpace/
  Core/
    Catalog.cs          every item and folder the app cleans (edit this to add more)
    CleanupEngine.cs    scanning, deleting, DISM / Disk Cleanup / Recycle Bin
    ParallelWalker.cs   the parallel folder walk that scanning and deleting both run on
    ProtectedPaths.cs   folders that are never touched
    CleanupItem.cs      item model
    NativeMethods.cs    Windows API calls (known folders, Recycle Bin, fast delete)
  MainWindow.xaml(.cs)  the UI
scripts/
  Clean-JunkFiles.ps1   PowerShell version
```

To add a new cache location, add an entry in `Core/Catalog.cs`. Paths can use `*` in any folder name, for example `...\Packages\*\TempState`.

### How the cleaning is kept fast

Deleting junk is slow because of waiting, not because of arithmetic: every file operation is a round
trip through the Windows filesystem filter stack, where Defender and anything like it inspects it.
A single thread spends nearly all its time blocked.

`ParallelWalker.cs` runs a fixed, small set of threads over a shared queue of folders, so many of
those round trips are in flight at once. Threads take work from the queue as they finish rather than
being handed a fixed share, so one deep folder can't leave the others idle. They run at below-normal
priority, which means the UI and every other app on the machine get the CPU ahead of the cleanup, and
the queue holds folders rather than files, so memory stays flat no matter how many files are found.
Files are deleted during the walk, so each folder is read once rather than three times.

## Disclaimer

The app only removes data that Windows and apps recreate when needed, but you use it at your own risk. Run a scan and look at the list before you clean.
