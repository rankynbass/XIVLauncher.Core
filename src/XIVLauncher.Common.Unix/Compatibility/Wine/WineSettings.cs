using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Linq;
using System.Collections.Generic;

using XIVLauncher.Common.Unix.Compatibility.Wine.Releases;

namespace XIVLauncher.Common.Unix.Compatibility.Wine;

public class WineSettings
{
    private const string WINEDLLOVERRIDES = "msquic=,mscoree=n,b;d3d9,d3d11,d3d10core,dxgi=";

    public IWineRelease WineRelease { get; private set; }
    public IToolRelease UmuLauncher { get; private set; }

    public bool FsyncOn { get; }
    public bool NTSyncOn { get; }
    public bool WaylandOn { get; }
    public string WineDLLOverrides { get; private set; }
    public string DebugVars { get; }
    public FileInfo LogFile { get; }
    public DirectoryInfo Prefix { get; }
    public XLCorePaths Paths { get; }
    private FileInfo sourceLsc;
    private FileInfo prefixLsc;

    public bool IsProton => WineRelease.IsProton;
    public bool IsUsingUmu => (UmuLauncher != null) && IsProton;
    private string parentPath { get; }
    public string WinePath { get; private set; }
    public string WineServerPath { get; private set; }

    private bool protonLogging = false;
    public bool ProtonLoggingOn => IsProton && protonLogging;

    private bool protonLoggingVerbose = false;
    public bool ProtonLoggingVerbose => IsProton && protonLoggingVerbose;

    private bool protonVR = false;
    public bool ProtonVROn => IsProton && protonVR;

    public Dictionary<string, string> EnvVars { get; private set; }

    public WineSettings(IWineRelease wineRelease, IToolRelease umuLauncher, string dlloverrides, XLCorePaths paths, string debugVars, FileInfo logFile, RBWineSyncType wineSync, bool waylandOn, bool protonLogging, bool protonLoggingVerbose, bool protonVR)
    {
        this.WineRelease = wineRelease;
        if (wineRelease.IsProton)
        {
            this.parentPath = (wineRelease.Label == "CUSTOM") ? wineRelease.Name : Path.Combine(wineRelease.ParentFolder, wineRelease.Name);
            this.WinePath = Path.Combine(parentPath, "proton");
            this.WineServerPath = Path.Combine(parentPath, "files", "bin", "wineserver");
            this.UmuLauncher = umuLauncher;
            this.protonLogging = protonLogging;
            this.protonLoggingVerbose = protonLoggingVerbose;
            this.protonVR = protonVR;
            var libDir = Directory.Exists(Path.Combine(parentPath, "files", "lib64")) ? "lib64" : "lib";
            this.sourceLsc = new FileInfo(Path.Combine(parentPath, "files", libDir, "wine", "x86_64-windows", "lsteamclient.dll"));
        }
        else
        {
            this.parentPath = (wineRelease.Label == "CUSTOM") ? wineRelease.Name : Path.Combine(wineRelease.ParentFolder, wineRelease.Name, "bin");
            this.SetWineOrWine64(parentPath);
            this.WineServerPath = Path.Combine(parentPath, "wineserver");
            this.UmuLauncher = null;
            var tmpPath = Directory.GetParent(parentPath).FullName;
            var libDir = Directory.Exists(Path.Combine(tmpPath, "lib64")) ? "lib64" : "lib";
            this.sourceLsc = new FileInfo(Path.Combine(tmpPath, libDir, "wine", "x86_64-windows", "lsteamclient.dll"));
        }
        this.FsyncOn = wineSync == RBWineSyncType.FSync || wineSync == RBWineSyncType.NTSync;
        this.NTSyncOn = wineSync == RBWineSyncType.NTSync;
        this.WaylandOn = waylandOn;
        this.DebugVars = debugVars;
        this.LogFile = logFile;
        this.Prefix = paths.Prefix;
        this.prefixLsc = new FileInfo(Path.Combine(Prefix.FullName, "drive_c", "windows", "system32", "lsteamclient.dll"));
        this.Paths = paths;
        this.WineDLLOverrides = (WineSettings.WineDLLOverrideIsValid(dlloverrides) && !string.IsNullOrEmpty(dlloverrides) ? dlloverrides + ";" : "") + WINEDLLOVERRIDES;
        this.EnvVars = new Dictionary<string, string>();
        if (IsProton)
        {
            if (!IsUsingUmu)
            {
                EnvVars.Add("STEAM_COMPAT_DATA_PATH", Prefix.FullName);
                EnvVars.Add("STEAM_COMPAT_CLIENT_INSTALL_PATH", Paths.SteamFolder.FullName);
            }
            else
            {
                EnvVars.Add("WINEPREFIX", Prefix.FullName);
                EnvVars.Add("PROTONPATH", parentPath);
                EnvVars.Add("STORE", "none");
                EnvVars.Add("PROTON_VERB", "runinprefix");
            }
            EnvVars.Add("STEAM_COMPAT_INSTALL_PATH", Paths.GameFolder.FullName);
            EnvVars.Add("PROTON_NO_NTSYNC", NTSyncOn ? "0" : "1");
            EnvVars.Add("PROTON_USE_NTSYNC", NTSyncOn ? "1" : "0");

            if (!FsyncOn)
            {
                EnvVars.Add("PROTON_NO_FSYNC", "1");
            }

            if (WaylandOn)
                EnvVars.Add("PROTON_ENABLE_WAYLAND", "1");
            
            setSteamCompatMounts();
        }
        else
        {
            EnvVars.Add("WINEESYNC", "1");
            EnvVars.Add("WINEFSYNC", FsyncOn ? "1" : "0");
            EnvVars.Add("WINENTSYNC", NTSyncOn ? "1" : "0");
            EnvVars.Add("WINEPREFIX", Prefix.FullName);
            if (WaylandOn)
                EnvVars.Add("DISPLAY", null);
        }
    }

    public void EnableProtonLogging(bool protonLogging = true)
    {
        this.protonLogging = protonLogging;
    }

    private void setSteamCompatMounts()
    {
        var importantPaths = new System.Text.StringBuilder($"{Paths.GameFolder.FullName}:{Paths.ConfigFolder.FullName}");
        var steamCompatMounts = System.Environment.GetEnvironmentVariable("STEAM_COMPAT_MOUNTS");
        if (!string.IsNullOrEmpty(steamCompatMounts))
            importantPaths.Append(":" + steamCompatMounts.Trim(':'));

        // These paths are for winediscordipcbridge.exe. Note that exact files are being passed, not directories.
        // You can't pass the whole /run/user/<userid> directory; it will get ignored, so we pass all 10 potential
        // values for /run/user/<userid>/discord-ipc-{0-9}
        // Flatpak and snap will both use /run/user/<userid> for their XDG_RUNTIME_DIR, so this will work inside flatpak/snap steam
        var runtimeDir = System.Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrEmpty(runtimeDir))
        {
            for (int i = 0; i < 10; i++)
                importantPaths.Append($":{runtimeDir}/discord-ipc-{i}");
            importantPaths.Append($"{runtimeDir}/app/com.discordapp.Discord:{runtimeDir}/app/com.discordapp.DiscordPTB:{runtimeDir}/app/com.discordapp.DiscordCanary:{runtimeDir}/app/dev.vencord.Vesktop:{runtimeDir}/snap.discord");
        }
        EnvVars.Add("STEAM_COMPAT_MOUNTS", importantPaths.ToString());
    }

    // Some 64-bit wine releases, if 64-bit only, may contain a wine binary but not a wine64 binary.
    public void SetWineOrWine64(string parentPath)
    {
        var wine64 = new FileInfo(Path.Combine(parentPath, "wine64"));
        var wine = new FileInfo(Path.Combine(parentPath, "wine"));
        if (wine64.Exists)
            WinePath = wine64.FullName;
        else if (wine.Exists)
            WinePath = wine.FullName;
        else
            WinePath = wine64.FullName;
    }

    public static bool WineDLLOverrideIsValid(string dlls)
    {
        string[] invalid = { "msquic", "mscoree", "d3d9", "d3d11", "d3d10core", "dxgi" };
        var format = @"^(?:(?:[a-zA-Z0-9_\-\.]+,?)+=(?:n,b|b,n|n|b|d|,|);?)+$";

        if (string.IsNullOrEmpty(dlls)) return true;
        if (invalid.Any(s => dlls.Contains(s))) return false;
        if (Regex.IsMatch(dlls, format)) return true;

        return false;
    }

    public static bool HasLsteamclient(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        var name = new DirectoryInfo(path).Name;
        var parent = name == "bin" ? new DirectoryInfo(path).Parent.FullName : path;
        // Arch
        if (File.Exists(Path.Combine(parent, "lib", "wine", "x86_64-windows", "lsteamclient.dll")))
            return true;
        // Fedora
        if (File.Exists(Path.Combine(parent, "lib64", "wine", "x86_64-windows", "lsteamclient.dll")))
            return true;
        // Some Debian/Ubuntu distros/builds
        if (File.Exists(Path.Combine(parent, "lib", "x86_64-linux-gnu", "wine", "x86_64-windows", "lsteamclient.dll")))
            return true;
        return false;
    }

    public static bool IsValidWineBinaryPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        if (File.Exists(Path.Combine(path, "wine64")))
            return true;
        if (File.Exists(Path.Combine(path, "wine")))
            return true;
        return false;
    }

    public static bool IsValidProtonBinaryPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        if (File.Exists(Path.Combine(path, "proton")))
            return true;
        return false;
    }

    public bool? LsteamclientFix()
    {
        if (!sourceLsc.Exists)
        {
            if(prefixLsc.Exists)
                prefixLsc.Delete();
            return false;
        }
        if (!prefixLsc.Exists)
        {
            prefixLsc.CreateAsSymbolicLink(sourceLsc.FullName);
            return true;
        }
        if (prefixLsc.ResolveLinkTarget(false) is null) // File exists, not symlink
        {
            prefixLsc.Delete();
            prefixLsc.CreateAsSymbolicLink(sourceLsc.FullName);
            return true;
        }
        if (prefixLsc.ResolveLinkTarget(true).FullName != sourceLsc.FullName) // Symlink points to wrong target
        {
            prefixLsc.Delete();
            prefixLsc.CreateAsSymbolicLink(sourceLsc.FullName);
            return true;
        }
        return null;
    }

}
