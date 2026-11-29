using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;

using Serilog;

using XIVLauncher.Common.Unix.Compatibility.Dxvk;
using XIVLauncher.Common.Unix.Compatibility.Nvapi;
using XIVLauncher.Common.Unix.Compatibility.Nvapi.Releases;
using XIVLauncher.Common.Unix.Compatibility.Wine;
using XIVLauncher.Common.Unix.Compatibility.Wine.Releases;
using XIVLauncher.Common.Util;

namespace XIVLauncher.Common.Unix.Compatibility;

public class CompatibilityTools
{
    private const uint DXVK_CLEANUP_THRESHHOLD = 5;
    private const uint NVAPI_CLEANUP_THRESHHOLD = 5;
    private const uint WINE_CLEANUP_THRESHHOLD = 10;

    private readonly DirectoryInfo storageDirectory;
    private readonly DirectoryInfo wineDirectory;
    private readonly DirectoryInfo dxvkDirectory;
    private readonly DirectoryInfo nvapiDirectory;
    private readonly DirectoryInfo umuDirectory;
    private readonly DirectoryInfo gameDirectory;
    private readonly DirectoryInfo configDirectory;
    private readonly DirectoryInfo steamDirectory;
    private readonly StreamWriter logWriter;

    // Wine64 will be wine64/wine for wine, proton for proton
    private string Wine64Path => Settings.WinePath;
    private string WineServerPath => Settings.WineServerPath;

    // Umu Launcher will only be used with proton, and can be disabled. If not using runtime,
    // RuntimePath will be the same as Wine64Path.
    private string RuntimePath => Settings.IsUsingUmu ? Settings.UmuLauncher.Name : Wine64Path;

    private List<ExtraCommand> extraCommands;

    private readonly IToolRelease dxvkVersion;
    private readonly RBHudType hudType;
    private readonly string customHud;
    private readonly IToolRelease nvapiVersion;
    private readonly int dxvkFrameRate;
    private readonly bool gamemodeOn;
    private readonly bool dxvkAsyncOn;
    private readonly bool gplAsyncCacheOn;
    private bool isDxvkEnabled => dxvkVersion.Label != "Disabled";
    private bool isNvapiEnabled => isDxvkEnabled && (nvapiVersion.Label != "Disabled");
    
    public bool IsToolReady { get; private set; }
    public WineSettings Settings { get; private set; }
    public bool IsToolDownloaded => File.Exists(RuntimePath) && File.Exists(Wine64Path) && Settings.Prefix.Exists;

    public CompatibilityTools(WineSettings wineSettings, IToolRelease dxvkVersion, int frameRate, RBHudType hudType, string customHud, IToolRelease nvapiVersion, bool gamemodeOn, bool dxvkAsyncOn, bool gplAsyncCacheOn, List<ExtraCommand> commands = null)
    {
        this.Settings = wineSettings;
        this.dxvkVersion = dxvkVersion;
        this.dxvkFrameRate = (frameRate == 0 || frameRate >= 30) ? frameRate : 0;
        this.hudType = hudType;
        this.customHud = customHud;
        this.nvapiVersion = dxvkVersion.Name != "DISABLED" ? nvapiVersion : new NvapiCustomRelease("Disabled", "Do not use Nvapi", "DISABLED", "");
        this.gamemodeOn = gamemodeOn;
        this.dxvkAsyncOn = dxvkAsyncOn;
        this.gplAsyncCacheOn = gplAsyncCacheOn;
        this.extraCommands = commands;
        this.storageDirectory = Settings.Paths.StorageFolder;
        this.wineDirectory = new DirectoryInfo(Path.Combine(Settings.Paths.StorageFolder.FullName, "compatibilitytool", "wine"));
        this.dxvkDirectory = new DirectoryInfo(Path.Combine(Settings.Paths.StorageFolder.FullName, "compatibilitytool", "dxvk"));
        this.nvapiDirectory = new DirectoryInfo(Path.Combine(Settings.Paths.StorageFolder.FullName, "compatibilitytool", "nvapi"));
        this.umuDirectory = new DirectoryInfo(Path.Combine(Settings.Paths.StorageFolder.FullName, "compatibilitytool", "umu"));
        this.gameDirectory = Settings.Paths.GameFolder;
        this.configDirectory = Settings.Paths.ConfigFolder;
        this.steamDirectory = Settings.Paths.SteamFolder;

        this.wineDirectory.Create();
        this.dxvkDirectory.Create();
        this.nvapiDirectory.Create();
        this.umuDirectory.Create();
    
        // TODO: Replace these with a nicer way of preventing a pileup of compat tools,
        // This implementation is just a hack.
        if (Directory.GetFiles(dxvkDirectory.FullName).Length >= DXVK_CLEANUP_THRESHHOLD)
        {
            Directory.Delete(dxvkDirectory.FullName, true);
            Directory.CreateDirectory(dxvkDirectory.FullName);
        }
        if (Directory.GetFiles(nvapiDirectory.FullName).Length >= NVAPI_CLEANUP_THRESHHOLD)
        {
            Directory.Delete(nvapiDirectory.FullName, true);
            Directory.CreateDirectory(nvapiDirectory.FullName);
        }
        if (Directory.GetFiles(wineDirectory.FullName).Length >= WINE_CLEANUP_THRESHHOLD)
        {
            Directory.Delete(wineDirectory.FullName, true);
            Directory.CreateDirectory(wineDirectory.FullName);
        }

        this.logWriter = new StreamWriter(wineSettings.LogFile.FullName);

        if (!this.steamDirectory.Exists && this.Settings.IsUsingUmu)
        {
            this.steamDirectory.Create();
            this.steamDirectory.CreateSubdirectory(Path.Combine("compatibilitytools.d"));
        }

        var pfx = new FileInfo(Path.Combine(Settings.Prefix.FullName, "pfx"));

        if (!Settings.Prefix.Exists)
            Settings.Prefix.Create();

        // Do proton prefixes like umu, with pfx symlinked back to prefix folder.
        if (Settings.IsProton)
        {
            if (pfx.Exists)
            {
                if (pfx.ResolveLinkTarget(false) is null) // File exists, is not a symlink
                {
                    pfx.Delete();
                    pfx.CreateAsSymbolicLink(Settings.Prefix.FullName);
                }
                if (pfx.ResolveLinkTarget(true).FullName != Settings.Prefix.FullName) // symlink is wrong
                {
                    pfx.Delete();
                    pfx.CreateAsSymbolicLink(Settings.Prefix.FullName);
                }
            }
            else if (!Directory.Exists(pfx.FullName)) // pfx is not a directory, does not exist
            {
                pfx.CreateAsSymbolicLink(Settings.Prefix.FullName);
            }
        }
    }

    public async Task EnsureTool(HttpClient httpClient, DirectoryInfo tempPath)
    {
        if (Settings.IsUsingUmu)
        {
            // Download Umu Launcher if it's missing.
            var downloadUrlExists = !string.IsNullOrEmpty(Settings.UmuLauncher.DownloadUrl);
            if (!File.Exists(RuntimePath) && !downloadUrlExists)
                throw new ArgumentNullException("Umu Launcher selected, but is not present, and no download url provided.");

            if (downloadUrlExists) 
            {
                var downloadUmu = false;
                var urlParts = Settings.UmuLauncher.DownloadUrl.Split('/');
                var webVersion = urlParts[urlParts.Length - 2]; // The version is the second to last part of the url.
                if (File.Exists(Path.Combine(umuDirectory.FullName, "version")))
                {
                    var currentVersion = File.ReadAllText(Path.Combine(umuDirectory.FullName, "version")).Trim();
                    if (currentVersion != webVersion)
                    {
                        downloadUmu = true;
                        Log.Information($"[UMU]Umu Launcher version mismatch. Current version: {currentVersion}, expected version: {webVersion}. Downloading...");
                    }
                }
                else
                {
                    downloadUmu = true;
                    Log.Information($"[UMU] Umu Launcher version file not found. Expected at {Path.Combine(umuDirectory.FullName, "version")}. Downloading...");
                }                
                
                if (downloadUmu)
                {
                    if (string.IsNullOrEmpty(Settings.UmuLauncher.DownloadUrl))
                        throw new ArgumentNullException("Umu Launcher selected, but is not present, and no download url provided.");
                    umuDirectory.Delete(true);
                    umuDirectory.Create();
                    Log.Information($"[UMU] umu-run is not in $PATH, downloading {Settings.UmuLauncher.DownloadUrl} to {umuDirectory.FullName}");
                    // Download the runtime to the parent folder of umuDirectory, since it will create a folder called "umu" inside it. 
                    await Runtime.DownloadRuntime(httpClient, umuDirectory.Parent, Settings.UmuLauncher.DownloadUrl).ConfigureAwait(false);
                    File.WriteAllText(Path.Combine(umuDirectory.FullName, "version"), webVersion);
                }  
            }

        }

        if (Settings.IsProton)
        {
            if (!File.Exists(Wine64Path))
            {
                if (string.IsNullOrEmpty(Settings.WineRelease.DownloadUrl))
                    throw new ArgumentNullException($"Proton not found at {Wine64Path}, and no download url provided.");
                Log.Information($"{Settings.WineRelease.Label} does not exist. Downloading {Settings.WineRelease.DownloadUrl} to {Settings.WineRelease.ParentFolder}");
                await DownloadTool(httpClient, new DirectoryInfo(Settings.WineRelease.ParentFolder), tempPath).ConfigureAwait(false);
            }
            EnsurePrefix();
            IsToolReady = true;
            return;
        }

        if (!File.Exists(Wine64Path))
        {
            if (string.IsNullOrEmpty(Settings.WineRelease.DownloadUrl))
                throw new ArgumentNullException($"Wine not found at the given path: {Wine64Path}, and no download url provided.");
            Log.Information($"Wine release \"{Settings.WineRelease.Label}\" does not exist. Downloading {Settings.WineRelease.DownloadUrl} to {wineDirectory.FullName}");
            await DownloadTool(httpClient, wineDirectory, tempPath).ConfigureAwait(false);
            Settings.SetWineOrWine64(new FileInfo(Wine64Path).Directory.FullName);
        }

        EnsurePrefix();

        if (isDxvkEnabled)
            await Dxvk.Dxvk.InstallDxvk(httpClient, Settings.Prefix, dxvkDirectory, dxvkVersion).ConfigureAwait(false);
        if (isNvapiEnabled)
        {
            await Nvapi.Nvapi.InstallNvapi(httpClient, Settings.Prefix, nvapiDirectory, nvapiVersion).ConfigureAwait(false);
            Nvapi.Nvapi.CopyNvngx(Settings.Paths.GameFolder, Settings.Prefix, storageDirectory);
        }
        IsToolReady = true;
    }

    private async Task DownloadTool(HttpClient httpClient, DirectoryInfo targetPath, DirectoryInfo tempPath)
    {
        var tempFilePath = Path.Combine(tempPath.FullName, $"{Guid.NewGuid()}");
        await File.WriteAllBytesAsync(tempFilePath, await httpClient.GetByteArrayAsync(Settings.WineRelease.DownloadUrl).ConfigureAwait(false)).ConfigureAwait(false);
        if (!CompatUtil.EnsureChecksumMatch(tempFilePath, Settings.WineRelease.Checksums))
        {
            throw new InvalidDataException("SHA512 checksum verification failed");
        }
        PlatformHelpers.Untar(tempFilePath, targetPath.FullName);
        Log.Information("Compatibility tool {Name} successfully extracted to {Path}", Settings.WineRelease.Label, targetPath.FullName);
        File.Delete(tempFilePath);
    }

    public void EnsurePrefix()
    {
        var verb = "runinprefix";
        // For proton, if the prefix hasn't been initialized, we need to use "proton run" instead of "proton runinprefix"
        // That will generate these files.
        if (!File.Exists(Path.Combine(Settings.Prefix.FullName, "config_info")) &&
            !File.Exists(Path.Combine(Settings.Prefix.FullName, "pfx.lock")) &&
            !File.Exists(Path.Combine(Settings.Prefix.FullName, "tracked_files")) &&
            !File.Exists(Path.Combine(Settings.Prefix.FullName, "version")))
        {
            verb = "run";
        }
        if (Directory.Exists(Path.Combine(Settings.Prefix.FullName, "drive_c", "windows", "system32")))
        {
            // There are too many versions of lsteamclient floating around.
            var lscfix = Settings.LsteamclientFix();
            if (lscfix is null)
            {
                Log.Information("[WINE] lsteamclient.dll versions in " + (Settings.IsProton ? "proton" : "wine") + " and prefix are the same.");
            }
            else if (lscfix == true)
            {
                Log.Information("[WINE] Installing lsteamclient.dll from " + (Settings.IsProton ? "proton" : "wine") + " to prefix.");
            }
            else
            {
                Log.Information("[WINE] lsteamclient.dll is not present in this release of wine. Deleting (if present).");
            }
        }
        RunWithoutRuntime("cmd /c dir %userprofile%/Documents > nul", verb, false).WaitForExit();
        

    }

    public Process RunWithoutRuntime(string command, string verb = "runinprefix", bool redirect = true)
    {
        if (!Settings.IsProton)
            return RunInPrefix(command, redirectOutput: redirect, writeLog: redirect);
        var psi = new ProcessStartInfo(Wine64Path);
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        // Need to set these or proton will refuse to run.
        foreach (var kvp in Settings.EnvVars)
            psi.Environment.Add(kvp);
        psi.Environment.Add("WINEDLLOVERRIDES", Settings.WineDLLOverrides + (isDxvkEnabled ? "n,b" : "b"));
        psi.Environment.Add("STEAM_COMPAT_DATA_PATH", Settings.Prefix.FullName);
        psi.Environment.Add("STEAM_COMPAT_CLIENT_INSTALL_PATH", Settings.Paths.SteamFolder.FullName);
        psi.Arguments = verb + " " + command;
        var quickRun = new Process();
        quickRun.StartInfo = psi;
        quickRun.Start();
        Log.Verbose("Running without runtime: {FileName} {Arguments}", psi.FileName, psi.Arguments);
        return quickRun;
    }

    public Process RunTheGame(string command, string workingDirectory = "", IDictionary<string, string> environment = null, bool redirectOutput = false, bool writeLog = false, bool wineD3D = false)
    {
        // Proton Logging
        environment ??= new Dictionary<string, string>();
        if (Settings.IsProton && Settings.ProtonLoggingOn)
        {
            Log.Information("[WINE] [Proton Logging] Logging Enabled. Check steam-*.log for output");
            environment["PROTON_LOG"] = "1";
            environment["PROTON_LOG_DIR"] = Path.Combine(storageDirectory.FullName, "logs");
            if (Settings.ProtonLoggingVerbose)
            {
                environment["WINEDEBUG"] = "+timestamp,+pid,+tid,+seh,+unwind,+threadname,+debugstr,+loaddll,+mscoree";
                Log.Information("[WINE] [Proton Logging] Verbose Logging Enabled.");
            }
        }

        if (Settings.ProtonVROn)
        {
            Log.Information("[WINE] [Proton VR] Launching through Proton's steam.exe to initialize VR");
            ProtonVR.Prepare(Settings.Prefix, environment);
            if (Settings.WaylandOn)
            {
                // wineopenxr/winevulkan VR interop fails to create the D3D11 device on winewayland (VK_ERROR_EXTENSION_NOT_PRESENT).
                Log.Warning("[WINE] [Proton VR] Wayland is not supported with VR, using X11 instead");
                environment["PROTON_ENABLE_WAYLAND"] = "0";
            }
            environment["WINEDLLOVERRIDES"] = GetWineDllOverrides(wineD3D) + ";steam.exe=b";
            command = ProtonVR.STEAM_HELPER + " " + command;
        }

        var leadProcess = "";
        var extraArgs = "";
        var first = true;
        if (this.extraCommands is null)
            return RunInPrefix(command, workingDirectory, environment, redirectOutput, writeLog, wineD3D);

        foreach (var extra in this.extraCommands)
        {
            if (first)
            {
                leadProcess = extra.Command;
                first = false;
            }
            else
                extraArgs += extra.Command + " ";
            extraArgs += extra.Arguments + " ";
            Log.Information($"Using extra command {extra.Command} with arguments \"{extra.Arguments}\"");
        }           

        var psi = new ProcessStartInfo(leadProcess);
        extraArgs += RuntimePath + " ";
        if (!Settings.IsUsingUmu && Settings.IsProton)
            psi.Arguments = extraArgs + "runinprefix " + command;
        else
            psi.Arguments = extraArgs + command;
        return RunInPrefix(psi, workingDirectory, environment, redirectOutput, writeLog, wineD3D);
    }

    public Process RunInPrefix(string command, string workingDirectory = "", IDictionary<string, string> environment = null, bool redirectOutput = false, bool writeLog = false, bool wineD3D = false)
    {
        var psi = new ProcessStartInfo(RuntimePath);
        // 
        if (!Settings.IsUsingUmu && Settings.IsProton)
            psi.Arguments = "runinprefix " + command;
        else
            psi.Arguments = command;
        Log.Verbose("Running in prefix: {FileName} {Arguments}", psi.FileName, psi.Arguments);
        return RunInPrefix(psi, workingDirectory, environment, redirectOutput, writeLog, wineD3D);
    }

    public Process RunInPrefix(string[] args, string workingDirectory = "", IDictionary<string, string> environment = null, bool redirectOutput = false, bool writeLog = false, bool wineD3D = false)
    {
        var psi = new ProcessStartInfo(RuntimePath);
        if (!Settings.IsUsingUmu && Settings.IsProton)
            psi.ArgumentList.Add("runinprefix");
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        Log.Verbose("Running in prefix: {FileName} {Arguments}", psi.FileName, psi.ArgumentList.Aggregate(string.Empty, (a, b) => a + " " + b));
        return RunInPrefix(psi, workingDirectory, environment, redirectOutput, writeLog, wineD3D);
    }

    private void MergeDictionaries(StringDictionary a, IDictionary<string, string> b)
    {
        if (b is null)
            return;

        foreach (var keyValuePair in b)
        {
            if (a.ContainsKey(keyValuePair.Key))
            {
                if (keyValuePair.Key == "LD_PRELOAD")
                    a[keyValuePair.Key] = MergeLDPreload(a[keyValuePair.Key], keyValuePair.Value);
                else
                    a[keyValuePair.Key] = keyValuePair.Value;
            }
            else
                a.Add(keyValuePair.Key, keyValuePair.Value);
        }
    }

    private string MergeLDPreload(string a, string b)
    {
        a ??= "";
        b ??= "";
        return (a.Trim(':') + ":" + b.Trim(':')).Trim(':');
    }

    private string GetWineDllOverrides(bool wineD3D)
    {
        var ogl = wineD3D || !isDxvkEnabled;
        return Settings.WineDLLOverrides + (ogl ? "b" : "n,b");
    }

    private Process RunInPrefix(ProcessStartInfo psi, string workingDirectory, IDictionary<string, string> environment, bool redirectOutput, bool writeLog, bool wineD3D)
    {
        psi.RedirectStandardOutput = redirectOutput;
        psi.RedirectStandardError = writeLog;
        psi.UseShellExecute = false;
        psi.WorkingDirectory = workingDirectory;

        var ogl = wineD3D || !isDxvkEnabled;

        var wineEnvironmentVariables = new Dictionary<string, string>();

        wineEnvironmentVariables.Add("WINEDLLOVERRIDES", GetWineDllOverrides(wineD3D));

        if (!ogl)
        {
            wineEnvironmentVariables.Add("DXVK_FRAME_RATE", dxvkFrameRate.ToString());
            if (!Settings.IsProton && isNvapiEnabled)
                wineEnvironmentVariables.Add("DXVK_ENABLE_NVAPI", "1");
            else if (Settings.IsProton && !isNvapiEnabled)
                wineEnvironmentVariables.Add("PROTON_DISABLE_NVAPI", "1");
        }

        if (!string.IsNullOrEmpty(Settings.DebugVars) && !(environment?.ContainsKey("WINEDEBUG") ?? false))
        {
            wineEnvironmentVariables.Add("WINEDEBUG", Settings.DebugVars);
        }

        wineEnvironmentVariables.Add("XL_WINEONLINUX", "true");
        string ldPreload = Environment.GetEnvironmentVariable("LD_PRELOAD") ?? "";

        var dxvkHud = hudType switch
        {
            RBHudType.None => "",
            RBHudType.Fps => "fps",
            RBHudType.Full => "full",
            RBHudType.Custom => customHud,
            _ => "",
        };

        var mangoHud = hudType switch
        {
            RBHudType.MHCustomFile => customHud,
            RBHudType.MHCustomString => customHud,
            RBHudType.MHDefault => "",
            RBHudType.MHFull => "full",
            _ => "0",
        };

        if (!string.IsNullOrEmpty(dxvkHud))
            wineEnvironmentVariables.Add("DXVK_HUD", dxvkHud);
        if (mangoHud != "0")
        {
            if (hudType == RBHudType.MHCustomFile)
                wineEnvironmentVariables.Add("MANGOHUD_CONFIGFILE", mangoHud);
            else
                wineEnvironmentVariables.Add("MANGOHUD_CONFIG", mangoHud);
        }

        if (this.gamemodeOn == true && !ldPreload.Contains("libgamemodeauto.so.0"))
        {
            ldPreload = ldPreload.Equals("", StringComparison.OrdinalIgnoreCase) ? "libgamemodeauto.so.0" : ldPreload + ":libgamemodeauto.so.0";
        }

        if (dxvkAsyncOn)
        {
            wineEnvironmentVariables.Add("DXVK_ASYNC", "1");
            wineEnvironmentVariables.Add("DXVK_GPLASYNCCACHE", gplAsyncCacheOn ? "1" : "0");
        }

        wineEnvironmentVariables.Add("LD_PRELOAD", ldPreload);

        MergeDictionaries(psi.EnvironmentVariables, wineEnvironmentVariables);
        MergeDictionaries(psi.EnvironmentVariables, Settings.EnvVars);
        MergeDictionaries(psi.EnvironmentVariables, environment);

        Process helperProcess = new();
        helperProcess.StartInfo = psi;
        helperProcess.ErrorDataReceived += new DataReceivedEventHandler((_, errLine) =>
        {
            if (string.IsNullOrEmpty(errLine.Data))
                return;

            try
            {
                logWriter.WriteLine(errLine.Data);
                Console.Error.WriteLine(errLine.Data);
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException ||
                                       ex is OverflowException ||
                                       ex is IndexOutOfRangeException)
            {
                // very long wine log lines get chopped off after a (seemingly) arbitrary limit resulting in strings that are not null terminated
                //logWriter.WriteLine("Error writing Wine log line:");
                //logWriter.WriteLine(ex.Message);
            }
        });

        helperProcess.Start();
        if (writeLog)
            helperProcess.BeginErrorReadLine();

        return helperProcess;
    }

    public int[] GetProcessIds(string executableName)
    {
        var wineDbg = RunInPrefix("winedbg --command \"info proc\"", redirectOutput: true);
        var output = wineDbg.StandardOutput.ReadToEnd();
        var matchingLines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.Contains(executableName));
        Log.Verbose($"[WINE] Found {executableName} with process ids: {string.Join(", ", matchingLines.Select(l => int.Parse(l.Substring(1, 8), System.Globalization.NumberStyles.HexNumber)))}");
        return matchingLines.Select(l => int.Parse(l.Substring(1, 8), System.Globalization.NumberStyles.HexNumber)).ToArray();
    }

    public int GetProcessId(string executableName)
    {
        return GetProcessIds(executableName).FirstOrDefault();
    }

    public Int32 GetUnixProcessId(Int32 winePid, string? executableName = null)
    {
        if (Settings.IsProton && !Settings.WineRelease.Name.ToLowerInvariant().Contains("xiv-"))
        {
            var processName = executableName ?? GetProcessName(winePid);
            return GetUnixProcessIdByName(processName);
        }
        var wineDbg = RunInPrefix("winedbg --command \"info procmap\"", redirectOutput: true);
        var output = wineDbg.StandardOutput.ReadToEnd();
        if (output.Contains("syntax error\n") || output.Contains("Exception c0000005")) // valve wine changed the error message
        {
            var processName = executableName ?? GetProcessName(winePid);
            return GetUnixProcessIdByName(processName);
        }
        var matchingLines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Where(
            l => int.Parse(l.Substring(1, 8), System.Globalization.NumberStyles.HexNumber) == winePid);
        var unixPids = matchingLines.Select(l => int.Parse(l.Substring(10, 8), System.Globalization.NumberStyles.HexNumber)).ToArray();
        Log.Verbose($"[WINE] Found {unixPids.Length} unix process ids for wine pid {winePid}: {string.Join(", ", unixPids)}");
        return unixPids.FirstOrDefault();
    }

    private string GetProcessName(Int32 winePid)
    {
        var wineDbg = RunInPrefix("winedbg --command \"info proc\"", redirectOutput: true);
        var output = wineDbg.StandardOutput.ReadToEnd();
        var matchingLines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Where(
            l => int.Parse(l.Substring(1, 8), System.Globalization.NumberStyles.HexNumber) == winePid);
        var processNames = matchingLines.Select(l => l.Substring(20).Trim('\'')).ToArray();
        Log.Verbose($"[WINE] Found process names for wine pid {winePid}: {string.Join(", ", processNames)}");
        return processNames.FirstOrDefault();
    }

    public Int32 GetUnixProcessIdByName(string executableName)
    {
        int closest = 0;
        int early = 0;
        var currentProcess = Process.GetCurrentProcess(); // Gets XIVLauncher.Core's process
        bool nonunique = false;
        foreach (var process in Process.GetProcessesByName(executableName))
        {
            if (process.Id < currentProcess.Id)
            {
                early = process.Id;
                continue;  // Process was launched before XIVLauncher.Core
            }
            // Assume that the closest PID to XIVLauncher.Core's is the correct one. But log an error if more than one is found.
            if ((closest - currentProcess.Id) > (process.Id - currentProcess.Id) || closest == 0)
            {
                if (closest != 0) nonunique = true;
                closest = process.Id;
            }
            if (nonunique) Log.Error($"More than one {executableName} found! Selecting the most likely match with process id {closest}.");
        }
        // Deal with rare edge-case where pid rollover causes the ffxiv pid to be lower than XLCore's.
        if (closest == 0 && early != 0) closest = early;
        if (closest != 0) Log.Verbose($"[WINE] Process for {executableName} found using fallback method: {closest}. XLCore pid: {currentProcess.Id}");
        return closest;
    }

    // Proton's steam.exe doesn't always exit after the game does, which keeps the wineserver alive.
    public void StopProtonVRHelper()
    {
        if (!Settings.ProtonVROn)
            return;

        var steamHelperPid = GetUnixProcessIdByName("steam.exe");
        if (steamHelperPid == 0)
            return;

        try
        {
            Process.GetProcessById(steamHelperPid).Kill();
            Log.Information("[WINE] [Proton VR] Stopped steam.exe (pid {Pid}) after the game exited", steamHelperPid);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[WINE] [Proton VR] Could not stop steam.exe (pid {Pid})", steamHelperPid);
        }
    }

    public string UnixToWinePath(string unixPath)
    {
        var launchArguments = $"winepath --windows \"{unixPath}\"";
        var winePath = RunWithoutRuntime(launchArguments);
        var output = winePath.StandardOutput.ReadToEnd();
        Log.Verbose($"[WINE] UnixToWinePath: {unixPath} -> {output.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()}");
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
    }

    public void AddRegistryKey(string key, string value, string data)
    {
        var args = $"reg add \"{key}\" /v \"{value}\" /d \"{data}\" /f";
        var wineProcess = RunWithoutRuntime(args);
        wineProcess.WaitForExit();
        Log.Verbose($"[WINE] Registry key added: {key}\\{value} = {data}");
    }

    public void Kill()
    {
        var psi = new ProcessStartInfo(WineServerPath)
        {
            Arguments = "-k"
        };
        psi.EnvironmentVariables.Add("WINEPREFIX", Settings.Prefix.FullName);

        Process.Start(psi);
    }

    public void SetWineD3DVulkan(bool useVulkan)
    {
        var renderer = useVulkan ? "vulkan" : "gl";
        var wined3dFile = new FileInfo(Path.Combine(Settings.Prefix.FullName, "xl_wined3d.txt"));
        if (wined3dFile.Exists)
        {
            var current = File.ReadAllText(wined3dFile.FullName);
            if (current.Trim() == renderer)
            {
                Log.Verbose($"[WINEPREFIX] WineD3D renderer is already set to {renderer}");
                return;
            }
        }
        Log.Verbose($"[WINEPREFIX] WineD3D renderer changed to {renderer}");
        File.WriteAllText(wined3dFile.FullName, renderer);
        AddRegistryKey("HKEY_CURRENT_USER\\Software\\Wine\\Direct3D", "renderer", renderer);
    }

    public void SetHideWineExports(bool hide)
    {
        var hidden = hide ? "Y" : "N";
        var hideExportsFile = new FileInfo(Path.Combine(Settings.Prefix.FullName, "xl_hidewineexports.txt"));
        if (hideExportsFile.Exists)
        {
            var current = File.ReadAllText(hideExportsFile.FullName);
            if (current.Trim() == hidden)
            {
                Log.Verbose($"[WINEPREFIX] HideWineExports currently set to {hidden}.");
                return;
            }
        }
        Log.Verbose($"[WINEPREFIX] HideWineExports changed to {hidden}.");
        File.WriteAllText(hideExportsFile.FullName, hidden);
        AddRegistryKey("HKEY_CURRENT_USER\\Software\\Wine\\AppDefaults", "HideWineExports", hidden);
    }
}
