using System.Runtime.InteropServices;
using LibertyCore.Launcher.Configuration;
using LibertyCore.Launcher.Hosts;
using LibertyCore.Launcher.Launch;
using LibertyCore.Launcher.Security;

CliParseResult parseResult = LauncherConfigLoader.ParseArgs(args);

return parseResult switch
{
    CliShowHelp => PrintHelp(),
    CliParseError error => PrintError(error.Message),
    CliCleanupOnly cleanup => RunCleanupOnly(cleanup),
    CliPrepareCaOnly prepareCa => RunPrepareCaOnly(prepareCa),
    CliRunOptions options => await RunLauncherAsync(options),
    null => PrintError("Unexpected empty CLI parse result.")
};

static int PrintHelp()
{
    Console.WriteLine("""
        LibertyCore.Launcher — Dual-Mode Hosts Redirection & Steam Client Launcher (.NET 11 / C# 15)

        Usage:
          LibertyCore.Launcher [options]

        Options:
          --mode <local|live|live-https>  Select LocalEmulator, LivePassive, or LiveHttpsMitm mode.
          --config <path>      Path to launcher.json configuration file.
          --steam              Force launching via steam://rungameid/{steamAppId}.
          --direct             Force launching TL.exe directly with steam_appid.txt.
          --prepare-ca         Export dev PEM and merged-ca-bundle.pem without modifying hosts.
          --cleanup            Remove any leftover LibertyCore hosts/loopback/CA markers and flush DNS.
          -h, --help           Show this help message.
        """);
    return 0;
}

static int PrintError(string message)
{
    Console.Error.WriteLine($"Error: {message}");
    return 1;
}

static int RunCleanupOnly(CliCleanupOnly cleanup)
{
    if (!EnsureAdministrator())
    {
        return 1;
    }

    var hostsManager = new HostsFileManager();
    var loopbackManager = new LoopbackAliasManager();
    var caManager = new CaBundleManager();

    LauncherConfig? config = null;
    try
    {
        (config, _, _) = LauncherConfigLoader.LoadConfig(cleanup.ConfigPath);
    }
    catch
    {
        // Best-effort cleanup even if config cannot be resolved.
    }

    hostsManager.Cleanup();
    loopbackManager.Cleanup(config);
    caManager.Cleanup(config);
    return 0;
}

static int RunPrepareCaOnly(CliPrepareCaOnly prepareCa)
{
    LauncherConfig config;
    string workspaceRoot;
    try
    {
        (config, _, workspaceRoot) = LauncherConfigLoader.LoadConfig(prepareCa.ConfigPath);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Failed to load launcher.json: {ex.Message}");
        return 1;
    }

    var caManager = new CaBundleManager();
    CaBundleResult result = caManager.Prepare(config, workspaceRoot, patchGamePems: false);

    return result switch
    {
        CaBundleReady ready => ReportCaReady(ready),
        CaBundleMissingCert missing => PrintError($"Certificate not found at '{missing.ExpectedCertPath}'. Start ControlApi once first."),
        CaBundleFailed failed => PrintError($"Failed to prepare CA bundle: {failed.Reason}"),
        null => PrintError("Unexpected empty CA bundle result.")
    };

    static int ReportCaReady(CaBundleReady ready)
    {
        Console.WriteLine($"[CA] Exported dev PEM:    {ready.DevPemPath}");
        Console.WriteLine($"[CA] Merged CA bundle:    {ready.MergedBundlePath} ({ready.RootCertCount} system roots + dev root CA)");
        return 0;
    }
}

static async Task<int> RunLauncherAsync(CliRunOptions cliOptions)
{
    if (!EnsureAdministrator())
    {
        return 1;
    }

    LauncherConfig config;
    string configPath;
    string workspaceRoot;
    try
    {
        (config, configPath, workspaceRoot) = LauncherConfigLoader.LoadConfig(
            cliOptions.ConfigPath,
            cliOptions.ForceSteamUri,
            cliOptions.ForceDirect,
            cliOptions.ModeOverride);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Failed to load launcher.json: {ex.Message}");
        return 1;
    }

    if (!cliOptions.ModeOverride.HasValue)
    {
        config.Mode = PromptModeIfInteractive(config.Mode);
    }

    var hostsManager = new HostsFileManager();
    var loopbackManager = new LoopbackAliasManager();
    var caManager = new CaBundleManager();
    using var cts = new CancellationTokenSource();
    int cancelRequests = 0;

    int cleanupExecuted = 0;

    void CleanupAll()
    {
        if (Interlocked.Exchange(ref cleanupExecuted, 1) != 0)
        {
            return;
        }

        hostsManager.Cleanup();
        loopbackManager.Cleanup(config);
        caManager.Cleanup(config);
    }

    void OnProcessExit(object? sender, EventArgs e)
    {
        CleanupAll();
    }

    bool OnConsoleCtrlEvent(uint ctrlType)
    {
        // CTRL_CLOSE_EVENT (2), CTRL_LOGOFF_EVENT (5), CTRL_SHUTDOWN_EVENT (6):
        // Run synchronous hosts/DNS cleanup before Windows tears down the console process.
        if (ctrlType is 2u or 5u or 6u)
        {
            CleanupAll();
        }

        return false;
    }

    ConsoleCtrlHandlerDelegate consoleCtrlHandler = OnConsoleCtrlEvent;

    void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        int count = Interlocked.Increment(ref cancelRequests);
        if (count == 1)
        {
            e.Cancel = true;
            Console.WriteLine("\n[Launcher] Cancellation requested (Ctrl+C). Cleaning up...");
            cts.Cancel();
        }
        else
        {
            CleanupAll();
        }
    }

    AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    Console.CancelKeyPress += OnCancelKeyPress;
    bool consoleCtrlRegistered = OperatingSystem.IsWindows() && ConsoleCtrlNative.SetConsoleCtrlHandler(consoleCtrlHandler, true);

    Console.WriteLine("LibertyCore.Launcher starting...");
    Console.WriteLine($"  Mode:        {config.Mode}");
    Console.WriteLine($"  Config:      {configPath}");
    Console.WriteLine($"  Hosts File:  {hostsManager.HostsFilePath}");
    Console.WriteLine($"  Steam AppID: {config.SteamAppId}");
    Console.WriteLine($"  Launch Mode: {(config.LaunchViaSteamUri ? "Steam URI" : "Direct Executable")}");

    try
    {
        string? mergedCaBundlePath = null;

        if (config.Mode == LauncherOperationMode.LivePassive)
        {
            Console.WriteLine("[LivePassive] Ensuring clean network (removing hosts, loopback aliases, and CA overrides)...");
            hostsManager.Cleanup();
            loopbackManager.Cleanup(config);
            caManager.Cleanup(config);
            Environment.SetEnvironmentVariable("SSL_CERT_FILE", null);
            Environment.SetEnvironmentVariable("CURL_CA_BUNDLE", null);

            if (!SteamAccountVerifier.ConfirmLiveSteamAccount(config.LiveSteamAccountName))
            {
                Console.WriteLine("[LivePassive] Launch aborted cleanly.");
                return 0;
            }
        }
        else if (config.Mode == LauncherOperationMode.LiveHttpsMitm)
        {
            Console.WriteLine("[LiveHttpsMitm] Redirecting HTTPS domains to 127.0.0.1:443 (keeping live Gate/World IPs untouched)...");
            loopbackManager.Cleanup(config);
            mergedCaBundlePath = PrepareCaBundleForSession(caManager, config, workspaceRoot);
            hostsManager.ApplyMappings(config.HostMappings);
        }
        else
        {
            mergedCaBundlePath = PrepareCaBundleForSession(caManager, config, workspaceRoot);
            hostsManager.ApplyMappings(config.HostMappings);
            loopbackManager.ApplyAliases(config.LoopbackIpAliases);
        }

        LaunchMode mode = GameProcessRunner.BuildMode(config, mergedCaBundlePath);
        LaunchOutcome outcome = await GameProcessRunner.RunAsync(mode, cts.Token).ConfigureAwait(false);

        return outcome switch
        {
            GameExitedNormally exited => ReportExited(exited),
            GameSpawnTimedOut timedOut => ReportTimedOut(timedOut),
            LaunchCancelled cancelled => ReportCancelled(cancelled),
            LaunchFailed failed => ReportFailed(failed),
            null => ReportFailed(new LaunchFailed("Unexpected empty launch outcome."))
        };
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[Launcher] Unexpected error: {ex.Message}");
        return 1;
    }
    finally
    {
        CleanupAll();
        if (consoleCtrlRegistered)
        {
            ConsoleCtrlNative.SetConsoleCtrlHandler(consoleCtrlHandler, false);
        }

        Console.CancelKeyPress -= OnCancelKeyPress;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
    }
}

static LauncherOperationMode PromptModeIfInteractive(LauncherOperationMode defaultMode)
{
    if (Console.IsInputRedirected)
    {
        return defaultMode;
    }

    int defaultChoice = defaultMode switch
    {
        LauncherOperationMode.LivePassive => 2,
        LauncherOperationMode.LiveHttpsMitm => 3,
        _ => 1
    };
    Console.WriteLine("Select LibertyCore.Launcher Mode:");
    Console.WriteLine("  [1] Local Emulator       (hosts + loopback alias + merged CA bundle -> 127.0.0.1)");
    Console.WriteLine("  [2] Live Passive Capture (clean network + Steam test account check -> live NCSoft)");
    Console.WriteLine("  [3] Live HTTPS MITM      (hosts + merged CA bundle -> 127.0.0.1:443; live Gate/World untouched)");

    while (true)
    {
        Console.Write($"Enter choice [1/2/3] (Enter = {defaultChoice} {defaultMode}): ");
        string? input = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(input))
        {
            return defaultMode;
        }

        if (LauncherConfigLoader.TryParseMode(input, out LauncherOperationMode selected))
        {
            return selected;
        }

        Console.WriteLine("Invalid selection. Enter '1' (local) or '2' (live).");
    }
}

static string? PrepareCaBundleForSession(CaBundleManager caManager, LauncherConfig config, string workspaceRoot)
{
    CaBundleResult result = caManager.Prepare(config, workspaceRoot, config.PatchGamePemBundles);
    return result switch
    {
        CaBundleReady ready => ApplyCaEnvironment(ready, config.LaunchViaSteamUri),
        CaBundleMissingCert missing => WarnMissingCert(missing.ExpectedCertPath),
        CaBundleFailed failed => WarnCaFailure(failed.Reason),
        null => null
    };

    static string ApplyCaEnvironment(CaBundleReady ready, bool launchViaSteamUri)
    {
        Environment.SetEnvironmentVariable("SSL_CERT_FILE", ready.MergedBundlePath);
        Environment.SetEnvironmentVariable("CURL_CA_BUNDLE", ready.MergedBundlePath);

        Console.WriteLine(
            $"[CA] Prepared {ready.MergedBundlePath} ({ready.RootCertCount} system roots + {Path.GetFileName(ready.DevPemPath)})");
        Console.WriteLine($"[CA] Process env SSL_CERT_FILE & CURL_CA_BUNDLE -> {ready.MergedBundlePath}");

        if (launchViaSteamUri)
        {
            Console.WriteLine("[CA] Note: Steam URI launches via Steam.exe; pass --direct if TL.exe needs direct env inheritance.");
        }

        return ready.MergedBundlePath;
    }

    static string? WarnMissingCert(string expectedPath)
    {
        Console.WriteLine($"[CA] Dev cert not found at {expectedPath}; skipping merged CA bundle.");
        return null;
    }

    static string? WarnCaFailure(string reason)
    {
        Console.Error.WriteLine($"[CA] Warning: {reason}");
        return null;
    }
}

static bool EnsureAdministrator()
{
    if (HostsFileManager.IsRunningAsAdministrator())
    {
        return true;
    }

    Console.Error.WriteLine("Administrator elevation is required to modify C:\\Windows\\System32\\drivers\\etc\\hosts and flush DNS.");
    Console.Error.WriteLine("Please re-run LibertyCore.Launcher from an elevated (Run as Administrator) terminal or executable.");
    return false;
}

static int ReportExited(GameExitedNormally exited)
{
    string codeText = exited.ExitCode.HasValue ? exited.ExitCode.Value.ToString() : "unknown";
    Console.WriteLine($"[Launcher] Game exited (code={codeText}, runtime={exited.Runtime:hh\\:mm\\:ss}).");
    return 0;
}

static int ReportTimedOut(GameSpawnTimedOut timedOut)
{
    Console.Error.WriteLine(
        $"[Launcher] Timed out after {timedOut.Waited.TotalSeconds:F0}s waiting for '{timedOut.ProcessName}.exe' to start.");
    return 1;
}

static int ReportCancelled(LaunchCancelled cancelled)
{
    Console.WriteLine($"[Launcher] Stopped while {cancelled.Stage}.");
    return 0;
}

static int ReportFailed(LaunchFailed failed)
{
    Console.Error.WriteLine($"[Launcher] Launch failed: {failed.Reason}");
    return 1;
}

internal delegate bool ConsoleCtrlHandlerDelegate(uint ctrlType);

internal static partial class ConsoleCtrlNative
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandlerDelegate handler, [MarshalAs(UnmanagedType.Bool)] bool add);
}
