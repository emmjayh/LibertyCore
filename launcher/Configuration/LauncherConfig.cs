using System.Text.Json;
using System.Text.Json.Serialization;

namespace LibertyCore.Launcher.Configuration;

/// <summary>
/// Execution modes supported by LibertyCore.Launcher.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LauncherOperationMode
{
    LocalEmulator,
    LivePassive,
    LiveHttpsMitm
}

/// <summary>
/// Root launcher configuration loaded from launcher.json.
/// </summary>
public sealed class LauncherConfig
{
    public LauncherOperationMode Mode { get; set; } = LauncherOperationMode.LocalEmulator;

    public string LiveSteamAccountName { get; set; } = string.Empty;

    public List<int> LiveCapturePorts { get; set; } = [10000];

    public string GameExePath { get; set; } =
        @"C:\Program Files (x86)\Steam\steamapps\common\Throne and Liberty\TL\Binaries\Win64\TL.exe";

    public int SteamAppId { get; set; } = 2429640;

    public bool LaunchViaSteamUri { get; set; } = true;

    public int ProcessSpawnTimeoutSeconds { get; set; } = 120;

    public int ProcessPollIntervalMs { get; set; } = 500;

    public string ExtraLaunchArgs { get; set; } = string.Empty;

    public string DevCertPath { get; set; } = "captures/certs/libertycore-root-ca.cer";

    public string MergedCaBundlePath { get; set; } = "captures/certs/merged-ca-bundle.pem";

    public bool PatchGamePemBundles { get; set; } = true;

    public List<HostMapping> HostMappings { get; set; } = [];

    public List<LoopbackIpAlias> LoopbackIpAliases { get; set; } = [];
}

/// <summary>
/// Single IP-to-domain hosts redirection entry.
/// </summary>
public sealed class HostMapping
{
    public string Ip { get; set; } = "127.0.0.1";

    public string Domain { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Single temporary IPv4 /32 alias bound on Windows Loopback Pseudo-Interface 1.
/// </summary>
public sealed class LoopbackIpAlias
{
    public string Ip { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Normal launcher execution options parsed from CLI arguments.
/// </summary>
public sealed record CliRunOptions(
    string? ConfigPath,
    bool? ForceSteamUri,
    bool? ForceDirect,
    LauncherOperationMode? ModeOverride = null);

/// <summary>
/// Requests cleanup of any leftover LibertyCore hosts block and DNS flush without launching the game.
/// </summary>
public sealed record CliCleanupOnly(string? ConfigPath = null);

/// <summary>
/// Exports libertycore-dev.pem and merged-ca-bundle.pem without modifying hosts or launching the game.
/// </summary>
public sealed record CliPrepareCaOnly(string? ConfigPath = null);

/// <summary>
/// Requests CLI usage help text.
/// </summary>
public sealed record CliShowHelp();

/// <summary>
/// Indicates an invalid CLI argument was provided.
/// </summary>
public sealed record CliParseError(string Message);

/// <summary>
/// Closed C# 15 union for launcher CLI parsing outcomes.
/// </summary>
public union CliParseResult(CliRunOptions, CliCleanupOnly, CliPrepareCaOnly, CliShowHelp, CliParseError);

/// <summary>
/// Parses CLI arguments and resolves launcher.json paths.
/// </summary>
public static class LauncherConfigLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static CliParseResult ParseArgs(string[] args)
    {
        string? configPath = null;
        bool? forceSteam = null;
        bool? forceDirect = null;
        LauncherOperationMode? modeOverride = null;
        bool cleanupOnly = false;
        bool prepareCaOnly = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "-h":
                case "--help":
                    return new CliShowHelp();

                case "--cleanup":
                    cleanupOnly = true;
                    break;

                case "--prepare-ca":
                    prepareCaOnly = true;
                    break;

                case "--steam":
                    forceSteam = true;
                    forceDirect = false;
                    break;

                case "--direct":
                    forceDirect = true;
                    forceSteam = false;
                    break;

                case "--mode":
                    if (i + 1 >= args.Length)
                    {
                        return new CliParseError("Missing value for '--mode'. Use 'local' or 'live'.");
                    }

                    i++;
                    if (!TryParseMode(args[i], out LauncherOperationMode parsedMode))
                    {
                        return new CliParseError(
                            $"Invalid mode '{args[i]}'. Expected 'local' (LocalEmulator), 'live' (LivePassive), or 'live-https' (LiveHttpsMitm).");
                    }

                    modeOverride = parsedMode;
                    break;

                case "--config":
                    if (i + 1 >= args.Length)
                    {
                        return new CliParseError("Missing value for '--config'.");
                    }

                    i++;
                    configPath = args[i];
                    break;

                default:
                    return new CliParseError($"Unknown argument '{arg}'. Use --help for usage.");
            }
        }

        if (cleanupOnly)
        {
            return new CliCleanupOnly(configPath);
        }

        if (prepareCaOnly)
        {
            return new CliPrepareCaOnly(configPath);
        }

        return new CliRunOptions(configPath, forceSteam, forceDirect, modeOverride);
    }

    public static bool TryParseMode(string? raw, out LauncherOperationMode mode)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "local":
            case "localemulator":
            case "1":
                mode = LauncherOperationMode.LocalEmulator;
                return true;

            case "live":
            case "livepassive":
            case "2":
                mode = LauncherOperationMode.LivePassive;
                return true;

            case "live-https":
            case "livehttps":
            case "livehttpsmitm":
            case "3":
                mode = LauncherOperationMode.LiveHttpsMitm;
                return true;

            default:
                mode = LauncherOperationMode.LocalEmulator;
                return false;
        }
    }

    public static (LauncherConfig Config, string ResolvedConfigPath, string WorkspaceRoot) LoadConfig(
        string? explicitConfigPath,
        bool? forceSteamUri = null,
        bool? forceDirect = null,
        LauncherOperationMode? modeOverride = null)
    {
        string workspaceRoot = ResolveWorkspaceRoot();
        string configPath = ResolveConfigPath(explicitConfigPath, workspaceRoot);
        string json = File.ReadAllText(configPath);

        LauncherConfig config = JsonSerializer.Deserialize<LauncherConfig>(json, JsonOptions)
            ?? throw new InvalidDataException($"Failed to deserialize configuration from '{configPath}'.");

        if (modeOverride.HasValue)
        {
            config.Mode = modeOverride.Value;
        }

        if (forceSteamUri == true)
        {
            config.LaunchViaSteamUri = true;
        }
        else if (forceDirect == true)
        {
            config.LaunchViaSteamUri = false;
        }

        if (config.SteamAppId <= 0)
        {
            config.SteamAppId = 2429640;
        }

        if (config.LiveCapturePorts.Count == 0)
        {
            config.LiveCapturePorts = [10000];
        }

        config.ProcessSpawnTimeoutSeconds = Math.Clamp(config.ProcessSpawnTimeoutSeconds, 5, 600);
        config.ProcessPollIntervalMs = Math.Clamp(config.ProcessPollIntervalMs, 100, 5000);

        return (config, configPath, workspaceRoot);
    }

    public static string ResolvePathFromWorkspace(string path, string workspaceRoot) =>
        Path.IsPathRooted(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(workspaceRoot, path));

    private static string ResolveConfigPath(string? explicitPath, string workspaceRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            string full = Path.GetFullPath(explicitPath);
            if (!File.Exists(full))
            {
                throw new FileNotFoundException($"Specified launcher config file not found: '{full}'.", full);
            }

            return full;
        }

        string[] candidates =
        [
            Path.Combine(Directory.GetCurrentDirectory(), "launcher.json"),
            Path.Combine(AppContext.BaseDirectory, "launcher.json"),
            Path.Combine(workspaceRoot, "launcher", "launcher.json")
        ];

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        throw new FileNotFoundException(
            "Could not locate launcher.json in the working directory, application directory, or launcher/.");
    }

    public static string ResolveWorkspaceRoot()
    {
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "LibertyCore.sln")))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        return Directory.GetCurrentDirectory();
    }
}
