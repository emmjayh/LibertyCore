using System.Diagnostics;
using LibertyCore.PacketLogger.Capture;
using LibertyCore.PacketLogger.Configuration;
using LibertyCore.PacketLogger.Protocol;
using LibertyCore.PacketLogger.Proxy;

CliParseResult parseResult = ConfigLoader.ParseArgs(args);

return parseResult switch
{
    CliShowHelp => PrintHelp(),
    CliParseError error => PrintParseError(error.Message),
    CliRunOptions options => await RunPacketLoggerAsync(options),
    null => PrintParseError("Unexpected empty CLI parse result.")
};

static int PrintHelp()
{
    Console.WriteLine("""
        LibertyCore.PacketLogger — Dual-Mode Capture Proxy & Passive pktmon Orchestrator (.NET 11 / C# 15)

        Usage:
          LibertyCore.PacketLogger [options]

        Options:
          --mode <local|live|live-https>  Select LocalEmulator, LivePassive (pktmon), or LiveHttpsMitm (live 443 plaintext capture).
          --no-redact             Disable masking of Authorization, Cookie, Set-Cookie, and Proxy-Authorization headers.
          --split-frames          Enable packet frame splitting using docs/PROTOCOL.md (or FrameHeaderOverride).
          --no-kill-existing      Exit cleanly instead of terminating an already running LibertyCore.PacketLogger instance.
          --config <path>         Path to appsettings.json configuration file.
          --captures-dir <path>   Directory where session logs / .pcapng files are written (default: captures/).
          --protocol-doc <path>   Path to PROTOCOL.md specification (default: docs/PROTOCOL.md).
          -h, --help              Show this help message.
        """);
    return 0;
}

static int PrintParseError(string message)
{
    Console.Error.WriteLine($"Error: {message}");
    return 1;
}

static async Task<int> RunPacketLoggerAsync(CliRunOptions cliOptions)
{
    if (!await HandleExistingInstancesAsync(cliOptions.NoKillExisting).ConfigureAwait(false))
    {
        return 0;
    }

    ProxyConfig config;
    string configPath;
    string workspaceRoot;

    try
    {
        (config, configPath, workspaceRoot) = ConfigLoader.LoadConfig(cliOptions);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Failed to load configuration: {ex.Message}");
        return 1;
    }

    if (!cliOptions.ModeOverride.HasValue)
    {
        config.Mode = PromptModeIfInteractive(config.Mode);
    }

    string capturesDirectory = ConfigLoader.ResolvePathFromWorkspace(config.CapturesDirectory, workspaceRoot);
    Directory.CreateDirectory(capturesDirectory);

    using var cts = new CancellationTokenSource();
    void OnCancelKeyPress(object? _, ConsoleCancelEventArgs eventArgs)
    {
        eventArgs.Cancel = true;
        cts.Cancel();
    }

    Console.CancelKeyPress += OnCancelKeyPress;
    try
    {
        if (config.Mode == CaptureOperationMode.LiveHttpsMitm)
        {
            Console.WriteLine("LibertyCore.PacketLogger starting...");
            Console.WriteLine("  Mode:         LiveHttpsMitm (plaintext HTTPS/WebSocket passthrough -> real NCSoft servers)");
            Console.WriteLine($"  Config:       {configPath}");
            Console.WriteLine($"  Captures Dir: {capturesDirectory}");

            return await LiveHttpsMitmServer.RunAsync(
                capturesDirectory,
                config.RedactCredentials,
                cts.Token).ConfigureAwait(false);
        }

        if (config.Mode == CaptureOperationMode.LivePassive)
        {
            Console.WriteLine("LibertyCore.PacketLogger starting...");
            Console.WriteLine($"  Mode:         LivePassive (pktmon passive capture; no local MITM listeners bound)");
            Console.WriteLine($"  Config:       {configPath}");
            Console.WriteLine($"  Captures Dir: {capturesDirectory}");
            Console.WriteLine($"  Ports:        {string.Join(", ", config.LiveCapturePorts)}");

            return await PktmonCaptureRunner.RunAsync(
                config.LiveCapturePorts,
                capturesDirectory,
                cts.Token).ConfigureAwait(false);
        }

        return await RunLocalProxyAsync(config, configPath, workspaceRoot, capturesDirectory, cts).ConfigureAwait(false);
    }
    finally
    {
        Console.CancelKeyPress -= OnCancelKeyPress;
    }
}

static CaptureOperationMode PromptModeIfInteractive(CaptureOperationMode defaultMode)
{
    if (Console.IsInputRedirected)
    {
        return defaultMode;
    }

    int defaultChoice = defaultMode switch
    {
        CaptureOperationMode.LivePassive => 2,
        CaptureOperationMode.LiveHttpsMitm => 3,
        _ => 1
    };
    Console.WriteLine("Select LibertyCore.PacketLogger Mode:");
    Console.WriteLine("  [1] Local Emulator       (bind ports 443, 80, 9000, 10000 -> 127.0.0.1 ControlApi/Gateway)");
    Console.WriteLine("  [2] Live Passive Capture (no MITM bind; pktmon --pkt-size 0 on configured LiveCapturePorts)");
    Console.WriteLine("  [3] Live HTTPS MITM      (bind 127.0.0.1:443 -> real NCSoft servers; plaintext HTTP/WebSocket log)");

    while (true)
    {
        Console.Write($"Enter choice [1/2/3] (Enter = {defaultChoice} {defaultMode}): ");
        string? input = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(input))
        {
            return defaultMode;
        }

        if (ConfigLoader.TryParseMode(input, out CaptureOperationMode selected))
        {
            return selected;
        }

        Console.WriteLine("Invalid selection. Enter '1' (local) or '2' (live).");
    }
}

static async Task<int> RunLocalProxyAsync(
    ProxyConfig config,
    string configPath,
    string workspaceRoot,
    string capturesDirectory,
    CancellationTokenSource cts)
{
    string protocolDocPath = ConfigLoader.ResolvePathFromWorkspace(config.ProtocolDocPath, workspaceRoot);
    ProtocolHeaderSpec headerSpec = ProtocolSpecParser.Resolve(protocolDocPath, config.FrameHeaderOverride);

    List<ForwardingRule> enabledRules = config.Rules.Where(r => r.Enabled).ToList();
    if (enabledRules.Count == 0)
    {
        Console.Error.WriteLine("No enabled forwarding rules configured in appsettings.json.");
        return 1;
    }

    Console.WriteLine("LibertyCore.PacketLogger starting...");
    Console.WriteLine($"  Mode:           LocalEmulator (local MITM forwarding)");
    Console.WriteLine($"  Config:         {configPath}");
    Console.WriteLine($"  Captures Dir:   {capturesDirectory}");
    Console.WriteLine($"  Redaction:      {(config.RedactCredentials ? "ON (use --no-redact to disable)" : "OFF (--no-redact)")}");

    bool anySplitterRequested = config.EnableFrameSplitter || enabledRules.Any(r => r.EnableFrameSplitter);
    string splitterSummary = (anySplitterRequested, headerSpec) switch
    {
        (false, _) => "OFF (raw chunk logging; pass --split-frames or enable in appsettings.json)",
        (true, VerifiedHeaderSpec verified) =>
            $"ON (HeaderSize={verified.HeaderSize}, Length@{verified.LengthOffset}:{verified.LengthSize}, Opcode@{verified.OpcodeOffset}:{verified.OpcodeSize}, Source={verified.Source})",
        (true, UnverifiedHeaderSpec unverified) =>
            $"REQUESTED BUT INACTIVE ({unverified.Reason})",
        (true, null) => "REQUESTED BUT INACTIVE (Unresolved header specification)"
    };
    Console.WriteLine($"  Frame Splitter: {splitterSummary}");

    var listeners = enabledRules
        .Select(rule => new TcpForwardingListener(rule, config, capturesDirectory, headerSpec))
        .ToList();

    int shutdownTriggered = 0;
    void ShutdownListeners()
    {
        if (Interlocked.Exchange(ref shutdownTriggered, 1) != 0)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // CancellationTokenSource already disposed during exit.
        }

        foreach (TcpForwardingListener listener in listeners)
        {
            listener.Stop();
        }
    }

    void OnProcessExit(object? _, EventArgs __) => ShutdownListeners();
    using CancellationTokenRegistration cancelReg = cts.Token.Register(ShutdownListeners);
    AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

    try
    {
        Task[] listenerTasks = listeners
            .Select(listener => listener.RunAsync(cts.Token))
            .ToArray();

        await Task.WhenAll(listenerTasks).ConfigureAwait(false);
    }
    finally
    {
        ShutdownListeners();
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
    }

    Console.WriteLine("LibertyCore.PacketLogger stopped.");
    return 0;
}

static async Task<bool> HandleExistingInstancesAsync(bool noKillExisting)
{
    int currentPid = Environment.ProcessId;
    var staleProcesses = new List<Process>();

    foreach (Process proc in Process.GetProcessesByName("LibertyCore.PacketLogger"))
    {
        if (proc.Id == currentPid)
        {
            proc.Dispose();
            continue;
        }

        staleProcesses.Add(proc);
    }

    if (staleProcesses.Count == 0)
    {
        return true;
    }

    if (noKillExisting)
    {
        string pids = string.Join(", ", staleProcesses.Select(p => p.Id));
        Console.WriteLine($"Existing LibertyCore.PacketLogger instance(s) already running (PID {pids}); exiting due to --no-kill-existing.");
        foreach (Process proc in staleProcesses)
        {
            proc.Dispose();
        }

        return false;
    }

    bool stoppedAny = false;
    foreach (Process proc in staleProcesses)
    {
        using (proc)
        {
            int pid = proc.Id;
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    if (!proc.WaitForExit(3000))
                    {
                        Console.Error.WriteLine($"Warning: Timed out waiting for previous LibertyCore.PacketLogger instance (PID {pid}) to exit.");
                        continue;
                    }
                }

                Console.WriteLine($"Stopped previous LibertyCore.PacketLogger instance (PID {pid})");
                stoppedAny = true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Warning: Could not stop previous LibertyCore.PacketLogger instance (PID {pid}): {ex.Message}");
            }
        }
    }

    if (stoppedAny)
    {
        await Task.Delay(150).ConfigureAwait(false);
    }

    return true;
}
