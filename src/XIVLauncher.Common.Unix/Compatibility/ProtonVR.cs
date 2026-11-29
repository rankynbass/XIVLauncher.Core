using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using Serilog;

namespace XIVLauncher.Common.Unix.Compatibility;

// VR support for Proton (used by VR plugins such as FFXIV VR, through OpenXR/SteamVR).
//
// The game is normally started with "proton runinprefix", which skips the VR setup that "proton run" does when
// Steam launches a game: setup_openvr_paths() and running the game through Proton's own steam.exe. That steam.exe
// writes the volatile HKCU\Software\Wine\VR registry key (Vulkan extensions and state) that wineopenxr and DXVK
// wait for, but only when SteamGameId is set. Without it, OpenXR calls fail with XR_ERROR_INSTANCE_LOST.
//
// Limitations:
// - winewayland: DXVK can't create the D3D11 device with the VR Vulkan extensions (VK_ERROR_EXTENSION_NOT_PRESENT),
//   so the game is forced to X11 (see CompatibilityTools.RunTheGame).
// - Flatpak: the sandbox has its own PID namespace, and SteamVR (running on the host) drops clients whose reported
//   PID doesn't exist on the host, so the option is disabled there.
public static class ProtonVR
{
    public const string STEAM_HELPER = "c:\\windows\\system32\\steam.exe";
    private const string DEFAULT_STEAM_GAME_ID = "39210";

    public static void Prepare(DirectoryInfo prefix, IDictionary<string, string> environment)
    {
        SetupOpenVRPaths(prefix, environment);

        // steam.exe only initializes VR when it thinks it's running a Steam game.
        if (string.IsNullOrEmpty(GetEnv("SteamGameId", environment)))
            environment["SteamGameId"] = DEFAULT_STEAM_GAME_ID;
        if (string.IsNullOrEmpty(GetEnv("SteamAppId", environment)))
            environment["SteamAppId"] = environment["SteamGameId"];

        // steam.exe has no console, so Dalamud.Injector.exe would otherwise open its own console window.
        environment["PROTON_HIDE_PROCESS_WINDOW"] = "1";

        if (!File.Exists(Path.Combine(prefix.FullName, "drive_c", "vrclient", "bin", "vrclient_x64.dll")))
            Log.Warning("[WINE] [Proton VR] drive_c/vrclient/bin/vrclient_x64.dll is missing from the prefix. VR initialization will likely fail.");
    }

    private static string GetEnv(string key, IDictionary<string, string> environment)
    {
        if (environment.TryGetValue(key, out var value))
            return value;
        return Environment.GetEnvironmentVariable(key);
    }

    // Same lookup and rewrite as setup_openvr_paths() in the proton script.
    private static void SetupOpenVRPaths(DirectoryInfo prefix, IDictionary<string, string> environment)
    {
        var vrPathFile = GetEnv("VR_PATHREG_OVERRIDE", environment);
        if (string.IsNullOrEmpty(vrPathFile))
        {
            var configHome = GetEnv("XDG_CONFIG_HOME", environment);
            if (string.IsNullOrEmpty(configHome))
                configHome = Path.Combine(GetEnv("HOME", environment) ?? string.Empty, ".config");
            vrPathFile = Path.Combine(configHome, "openvr", "openvrpaths.vrpath");
        }

        if (!File.Exists(vrPathFile))
        {
            Log.Warning($"[WINE] [Proton VR] Could not find {vrPathFile}. Is SteamVR installed?");
            return;
        }

        JObject contents;
        try
        {
            contents = JObject.Parse(File.ReadAllText(vrPathFile));
        }
        catch (Exception ex)
        {
            Log.Error(ex, $"[WINE] [Proton VR] Could not parse {vrPathFile}");
            return;
        }

        var vrOverride = GetEnv("VR_OVERRIDE", environment);
        if (!string.IsNullOrEmpty(vrOverride))
            environment["PROTON_VR_RUNTIME"] = vrOverride;
        else if (contents["runtime"] is JArray runtimes && runtimes.Count > 0)
            environment["PROTON_VR_RUNTIME"] = runtimes[0].ToString();

        Log.Information($"[WINE] [Proton VR] Using {vrPathFile}, PROTON_VR_RUNTIME={(environment.TryGetValue("PROTON_VR_RUNTIME", out var runtime) ? runtime : "(none)")}");

        contents["runtime"] = new JArray("C:\\vrclient\\", "C:\\vrclient");
        foreach (var key in new[] { "config", "log" })
        {
            if (contents[key] is JArray paths)
                contents[key] = new JArray(paths.Select(p => "\\??\\unix" + p.ToString()));
            else
                contents.Remove(key);
        }

        var prefixVrPathDir = Path.Combine(prefix.FullName, "drive_c", "users", "steamuser", "AppData", "Local", "openvr");
        Directory.CreateDirectory(prefixVrPathDir);
        File.WriteAllText(Path.Combine(prefixVrPathDir, "openvrpaths.vrpath"), contents.ToString(Formatting.Indented));
    }
}
