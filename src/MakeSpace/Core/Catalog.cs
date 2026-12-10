using System.IO;
namespace MakeSpace.Core;

/// <summary>
/// Everything the app knows how to clean. Only data that Windows or the owning app rebuilds
/// automatically is listed here - never documents, settings, history, cookies or passwords.
/// </summary>
public static class Catalog
{
    public const string GroupTemp = "Temporary files";
    public const string GroupWindows = "Windows";
    public const string GroupBrowsers = "Browser caches (history, cookies and passwords are kept)";
    public const string GroupApps = "App caches";

    public static List<CleanupItem> Build()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localLow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow");
        string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        string L(params string[] p) => Path.Combine([local, .. p]);
        string R(params string[] p) => Path.Combine([roaming, .. p]);
        string W(params string[] p) => Path.Combine([windir, .. p]);

        var items = new List<CleanupItem>
        {
            // ---------------------------------------------------------------- Temporary files
            new()
            {
                Id = "user-temp", Group = GroupTemp, IsSelected = true,
                Name = "Your temporary files",
                Description = "Files apps and installers left in your Temp folder.",
                Targets = [new(L("Temp"), UseMinAge: true)],
            },
            new()
            {
                Id = "windows-temp", Group = GroupTemp, IsSelected = true,
                Name = "Windows temporary files",
                Description = "System-wide Temp folder (C:\\Windows\\Temp).",
                Targets = [new(W("Temp"), UseMinAge: true)],
            },
            new()
            {
                Id = "store-temp", Group = GroupTemp, IsSelected = true,
                Name = "Store app temporary files",
                Description = "Temp and web cache folders of Microsoft Store apps.",
                Targets =
                [
                    new(L("Packages", "*", "TempState"), UseMinAge: true),
                    new(L("Packages", "*", "AC", "Temp"), UseMinAge: true),
                    new(L("Packages", "*", "AC", "INetCache")),
                ],
            },

            // ---------------------------------------------------------------- Windows
            new()
            {
                Id = "windows-update", Group = GroupWindows, IsSelected = true, Kind = ItemKind.WindowsUpdate,
                Name = "Windows Update downloads",
                Description = "Update files that were already installed. Windows re-downloads if needed.",
                Targets = [new(W("SoftwareDistribution", "Download"))],
            },
            new()
            {
                Id = "delivery-optimization", Group = GroupWindows, IsSelected = true, Kind = ItemKind.DeliveryOptimization,
                Name = "Delivery Optimization cache",
                Description = "Update pieces kept for sharing with other PCs.",
                Targets = [new(W("ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache"))],
            },
            new()
            {
                Id = "error-reports", Group = GroupWindows, IsSelected = true,
                Name = "Error reports",
                Description = "Windows Error Reporting files.",
                Targets =
                [
                    new(Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportArchive")),
                    new(Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportQueue")),
                    new(L("Microsoft", "Windows", "WER")),
                ],
            },
            new()
            {
                Id = "crash-dumps", Group = GroupWindows, IsSelected = true,
                Name = "Crash dumps",
                Description = "Memory dumps written when apps or Windows crashed.",
                Targets =
                [
                    new(L("CrashDumps")),
                    new(W("Minidump")),
                    new(W("MEMORY.DMP"), IsFile: true),
                ],
            },
            new()
            {
                Id = "thumbnails", Group = GroupWindows, IsSelected = true,
                Name = "Thumbnail and icon cache",
                Description = "File Explorer rebuilds these as you browse.",
                Targets =
                [
                    new(L("Microsoft", "Windows", "Explorer"), "thumbcache_*.db"),
                    new(L("Microsoft", "Windows", "Explorer"), "iconcache_*.db"),
                ],
            },
            new()
            {
                Id = "inetcache", Group = GroupWindows, IsSelected = true,
                Name = "Internet cache (legacy)",
                Description = "Old Internet Explorer / WinINet cache used by some apps.",
                Targets = [new(L("Microsoft", "Windows", "INetCache"))],
            },
            new()
            {
                Id = "defender-history", Group = GroupWindows, IsSelected = true,
                Name = "Defender scan history",
                Description = "Microsoft Defender scan results older than 30 days.",
                Targets = [new(Path.Combine(programData, "Microsoft", "Windows Defender", "Scans", "History", "Results"), FixedMinAgeDays: 30)],
            },
            new()
            {
                Id = "windows-logs", Group = GroupWindows, IsSelected = true,
                Name = "Old Windows log archives",
                Description = "Compressed servicing logs and setup logs older than 30 days.",
                Targets =
                [
                    new(W("Logs", "CBS"), "*.cab"),
                    new(W("Panther"), "*.log", FixedMinAgeDays: 30),
                ],
            },
            new()
            {
                Id = "recycle-bin", Group = GroupWindows, IsSelected = false, Kind = ItemKind.RecycleBin,
                Name = "Recycle Bin",
                Description = "Permanently deletes everything in the Recycle Bin on all drives.",
            },
            new()
            {
                Id = "component-store", Group = GroupWindows, IsSelected = true, Kind = ItemKind.ComponentStore,
                Name = "Old Windows update components",
                Description = "DISM component cleanup. Safe, but can take 5–15 minutes.",
            },
            new()
            {
                Id = "disk-cleanup", Group = GroupWindows, IsSelected = false, Kind = ItemKind.DiskCleanup,
                Name = "Windows Disk Cleanup (extra)",
                Description = "Runs cleanmgr with every option except Downloads and Windows rollback files.",
            },
        };

        // ---------------------------------------------------------------- Browsers
        string[] chromiumCaches =
        [
            "Cache", "Code Cache", "GPUCache", Path.Combine("Service Worker", "CacheStorage"),
            Path.Combine("Service Worker", "ScriptCache"), "DawnCache", "DawnWebGPUCache", "DawnGraphiteCache",
        ];

        List<CleanupTarget> Chromium(string userData, bool profilesAtRoot = false)
        {
            var t = new List<CleanupTarget>();
            string[] profiles = profilesAtRoot ? [userData] : [Path.Combine(userData, "Default"), Path.Combine(userData, "Profile *")];
            foreach (var p in profiles)
                foreach (var c in chromiumCaches)
                    t.Add(new(Path.Combine(p, c)));
            t.Add(new(Path.Combine(userData, "ShaderCache")));
            t.Add(new(Path.Combine(userData, "GrShaderCache")));
            return t;
        }

        items.Add(new()
        {
            Id = "chrome", Group = GroupBrowsers, IsSelected = true, Name = "Google Chrome",
            Description = "Cached web pages, images and scripts.", LockingProcesses = ["chrome"],
            Targets = Chromium(L("Google", "Chrome", "User Data")),
        });
        items.Add(new()
        {
            Id = "edge", Group = GroupBrowsers, IsSelected = true, Name = "Microsoft Edge",
            Description = "Cached web pages, images and scripts.", LockingProcesses = ["msedge"],
            Targets = Chromium(L("Microsoft", "Edge", "User Data")),
        });
        items.Add(new()
        {
            Id = "brave", Group = GroupBrowsers, IsSelected = true, Name = "Brave",
            Description = "Cached web pages, images and scripts.", LockingProcesses = ["brave"],
            Targets = Chromium(L("BraveSoftware", "Brave-Browser", "User Data")),
        });
        items.Add(new()
        {
            Id = "vivaldi", Group = GroupBrowsers, IsSelected = true, Name = "Vivaldi",
            Description = "Cached web pages, images and scripts.", LockingProcesses = ["vivaldi"],
            Targets = Chromium(L("Vivaldi", "User Data")),
        });
        items.Add(new()
        {
            Id = "opera", Group = GroupBrowsers, IsSelected = true, Name = "Opera",
            Description = "Cached web pages, images and scripts.", LockingProcesses = ["opera"],
            Targets = [.. Chromium(R("Opera Software", "Opera Stable"), profilesAtRoot: true),
                       new(L("Opera Software", "Opera Stable", "Cache"))],
        });
        items.Add(new()
        {
            Id = "firefox", Group = GroupBrowsers, IsSelected = true, Name = "Mozilla Firefox",
            Description = "Cached web pages, images and scripts.", LockingProcesses = ["firefox"],
            Targets =
            [
                new(L("Mozilla", "Firefox", "Profiles", "*", "cache2")),
                new(L("Mozilla", "Firefox", "Profiles", "*", "startupCache")),
            ],
        });

        // ---------------------------------------------------------------- App caches
        items.Add(new()
        {
            Id = "teams", Group = GroupApps, IsSelected = true, Name = "Microsoft Teams",
            Description = "Web cache for new and classic Teams. Chats are not affected.",
            LockingProcesses = ["ms-teams", "Teams"],
            Targets =
            [
                new(L("Packages", "MSTeams_8wekyb3d8bbwe", "LocalCache", "Microsoft", "MSTeams", "EBWebView", "Default", "Cache")),
                new(L("Packages", "MSTeams_8wekyb3d8bbwe", "LocalCache", "Microsoft", "MSTeams", "EBWebView", "Default", "Code Cache")),
                new(R("Microsoft", "Teams", "Cache")),
                new(R("Microsoft", "Teams", "GPUCache")),
                new(R("Microsoft", "Teams", "Code Cache")),
                new(R("Microsoft", "Teams", "blob_storage")),
            ],
        });
        items.Add(new()
        {
            Id = "discord", Group = GroupApps, IsSelected = true, Name = "Discord",
            Description = "Cached images and code.", LockingProcesses = ["Discord"],
            Targets = [new(R("discord", "Cache")), new(R("discord", "Code Cache")), new(R("discord", "GPUCache"))],
        });
        items.Add(new()
        {
            Id = "slack", Group = GroupApps, IsSelected = true, Name = "Slack",
            Description = "Cached images and code.", LockingProcesses = ["slack"],
            Targets = [new(R("Slack", "Cache")), new(R("Slack", "Code Cache")), new(R("Slack", "Service Worker", "CacheStorage"))],
        });
        items.Add(new()
        {
            Id = "vscode", Group = GroupApps, IsSelected = true, Name = "Visual Studio Code",
            Description = "Caches, downloaded extension packages and logs. Settings and extensions are kept.",
            LockingProcesses = ["Code"],
            Targets =
            [
                new(R("Code", "Cache")), new(R("Code", "CachedData")), new(R("Code", "CachedExtensionVSIXs")),
                new(R("Code", "Code Cache")), new(R("Code", "logs")),
            ],
        });
        items.Add(new()
        {
            Id = "spotify", Group = GroupApps, IsSelected = true, Name = "Spotify",
            Description = "Streaming cache. Downloaded songs are kept.", LockingProcesses = ["Spotify"],
            Targets = [new(L("Spotify", "Data"))],
        });
        items.Add(new()
        {
            Id = "whatsapp", Group = GroupApps, IsSelected = true, Name = "WhatsApp (Store app)",
            Description = "Local cache. Chats are not affected.", LockingProcesses = ["WhatsApp", "WhatsApp.Root"],
            Targets = [new(L("Packages", "5319275A.WhatsAppDesktop_cv1g1gvanyjgm", "LocalCache"))],
        });
        items.Add(new()
        {
            Id = "app-logs", Group = GroupApps, IsSelected = true, Name = "Zoom and OneDrive logs",
            Description = "Diagnostic log files.",
            Targets = [new(R("Zoom", "logs")), new(L("Microsoft", "OneDrive", "logs"))],
        });
        items.Add(new()
        {
            Id = "shader-cache", Group = GroupApps, IsSelected = true, Name = "Graphics shader caches",
            Description = "DirectX, NVIDIA, AMD and Intel shader caches. Games may stutter briefly while rebuilding.",
            Targets =
            [
                new(L("D3DSCache")),
                new(L("NVIDIA", "DXCache")), new(L("NVIDIA", "GLCache")),
                new(Path.Combine(localLow, "NVIDIA", "PerDriverVersion", "DXCache")),
                new(L("AMD", "DxCache")), new(L("AMD", "DxcCache")), new(L("AMD", "GLCache")),
                new(Path.Combine(localLow, "Intel", "ShaderCache")),
            ],
        });
        items.Add(new()
        {
            Id = "dev-caches", Group = GroupApps, IsSelected = true, Name = "Developer package caches",
            Description = "npm, pip, Yarn and NuGet download caches. Packages re-download when needed.",
            Targets =
            [
                new(L("npm-cache")), new(L("pip", "Cache")), new(L("Yarn", "Cache")),
                new(L("NuGet", "v3-cache")), new(L("Package Cache", "Temp")),
            ],
        });

        return items;
    }
}
