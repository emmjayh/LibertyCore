using System.Text.Json;
using System.Text.Json.Serialization;

namespace LibertyCore.PacketLogger.Configuration;

/// <summary>
/// Capture operation modes supported by LibertyCore.PacketLogger.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CaptureOperationMode
{
    LocalEmulator,
    LivePassive,
    LiveHttpsMitm
}

/// <summary>
/// Root proxy and passive-capture configuration loaded from appsettings.json and overridden by CLI arguments.
/// </summary>
public sealed class ProxyConfig
{
    public CaptureOperationMode Mode { get; set; } = CaptureOperationMode.LocalEmulator;

    public string LiveSteamAccountName { get; set; } = string.Empty;

    public List<int> LiveCapturePorts { get; set; } = [10000];

    public string CapturesDirectory { get; set; } = "captures";

    public string ProtocolDocPath { get; set; } = "docs/PROTOCOL.md";

    public bool RedactCredentials { get; set; } = true;

    public bool EnableFrameSplitter { get; set; }

    public int MaxFrameBytes { get; set; } = 1_048_576;

    public FrameHeaderOverride? FrameHeaderOverride { get; set; }

    public List<ForwardingRule> Rules { get; set; } = [];
}

/// <summary>
/// Single port-forwarding listener rule.
/// </summary>
public sealed class ForwardingRule
{
    public string Name { get; set; } = "proxy";

    public string Protocol { get; set; } = "tcp";

    public string ListenAddress { get; set; } = "127.0.0.1";

    public int ListenPort { get; set; }

    public string UpstreamHost { get; set; } = "127.0.0.1";

    public int UpstreamPort { get; set; }

    public bool EnableFrameSplitter { get; set; }

    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Optional explicit header layout override when docs/PROTOCOL.md is not yet finalized.
/// </summary>
public sealed class FrameHeaderOverride
{
    public int HeaderSize { get; set; }

    public int LengthOffset { get; set; }

    public int LengthSize { get; set; }

    public bool LengthLittleEndian { get; set; } = true;

    public int OpcodeOffset { get; set; }

    public int OpcodeSize { get; set; }

    public bool OpcodeLittleEndian { get; set; } = true;

    public bool LengthIncludesHeader { get; set; }
}

/// <summary>
/// Parsed CLI execution options.
/// </summary>
public sealed record CliRunOptions(
    string? ConfigPath,
    bool? NoRedact,
    bool? SplitFrames,
    string? CapturesDir,
    string? ProtocolDocPath,
    bool NoKillExisting = false,
    CaptureOperationMode? ModeOverride = null);

/// <summary>
/// Indicates the user requested CLI help output.
/// </summary>
public sealed record CliShowHelp();

/// <summary>
/// Indicates invalid CLI arguments were supplied.
/// </summary>
public sealed record CliParseError(string Message);

/// <summary>
/// Closed C# 15 union for CLI argument parsing results.
/// </summary>
public union CliParseResult(CliRunOptions, CliShowHelp, CliParseError);

/// <summary>
/// Parses CLI arguments and resolves configuration and workspace-relative paths.
/// </summary>
public static class ConfigLoader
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
        bool? noRedact = null;
        bool? splitFrames = null;
        string? capturesDir = null;
        string? protocolDocPath = null;
        bool noKillExisting = false;
        CaptureOperationMode? modeOverride = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "-h":
                case "--help":
                    return new CliShowHelp();

                case "--no-redact":
                    noRedact = true;
                    break;

                case "--split-frames":
                    splitFrames = true;
                    break;

                case "--no-kill-existing":
                    noKillExisting = true;
                    break;

                case "--mode":
                    if (!TryReadOptionValue(args, ref i, arg, out string? rawMode, out string modeErr))
                    {
                        return new CliParseError(modeErr);
                    }

                    if (!TryParseMode(rawMode, out CaptureOperationMode parsedMode))
                    {
                        return new CliParseError(
                            $"Invalid mode '{rawMode}'. Expected 'local' (LocalEmulator), 'live' (LivePassive), or 'live-https' (LiveHttpsMitm).");
                    }

                    modeOverride = parsedMode;
                    break;

                case "--config":
                    if (!TryReadOptionValue(args, ref i, arg, out configPath, out string configErr))
                    {
                        return new CliParseError(configErr);
                    }
                    break;

                case "--captures-dir":
                    if (!TryReadOptionValue(args, ref i, arg, out capturesDir, out string capErr))
                    {
                        return new CliParseError(capErr);
                    }
                    break;

                case "--protocol-doc":
                    if (!TryReadOptionValue(args, ref i, arg, out protocolDocPath, out string protoErr))
                    {
                        return new CliParseError(protoErr);
                    }
                    break;

                default:
                    return new CliParseError($"Unknown argument '{arg}'. Use --help for usage.");
            }
        }

        return new CliRunOptions(configPath, noRedact, splitFrames, capturesDir, protocolDocPath, noKillExisting, modeOverride);
    }

    public static bool TryParseMode(string? raw, out CaptureOperationMode mode)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "local":
            case "localemulator":
            case "1":
                mode = CaptureOperationMode.LocalEmulator;
                return true;

            case "live":
            case "livepassive":
            case "2":
                mode = CaptureOperationMode.LivePassive;
                return true;

            case "live-https":
            case "livehttps":
            case "livehttpsmitm":
            case "3":
                mode = CaptureOperationMode.LiveHttpsMitm;
                return true;

            default:
                mode = CaptureOperationMode.LocalEmulator;
                return false;
        }
    }

    public static (ProxyConfig Config, string ResolvedConfigPath, string WorkspaceRoot) LoadConfig(CliRunOptions cli)
    {
        string workspaceRoot = ResolveWorkspaceRoot();
        string configPath = ResolveConfigPath(cli.ConfigPath, workspaceRoot);

        string json = File.ReadAllText(configPath);
        ProxyConfig config = JsonSerializer.Deserialize<ProxyConfig>(json, JsonOptions)
            ?? throw new InvalidDataException($"Failed to deserialize configuration from '{configPath}'.");

        if (cli.ModeOverride.HasValue)
        {
            config.Mode = cli.ModeOverride.Value;
        }

        if (config.LiveCapturePorts.Count == 0)
        {
            config.LiveCapturePorts = [10000];
        }

        if (cli.NoRedact == true)
        {
            config.RedactCredentials = false;
        }

        if (cli.SplitFrames == true)
        {
            config.EnableFrameSplitter = true;
        }

        if (!string.IsNullOrWhiteSpace(cli.CapturesDir))
        {
            config.CapturesDirectory = cli.CapturesDir;
        }

        if (!string.IsNullOrWhiteSpace(cli.ProtocolDocPath))
        {
            config.ProtocolDocPath = cli.ProtocolDocPath;
        }

        if (config.MaxFrameBytes <= 0)
        {
            config.MaxFrameBytes = 1_048_576;
        }

        return (config, configPath, workspaceRoot);
    }

    public static string ResolvePathFromWorkspace(string path, string workspaceRoot)
    {
        if (Path.IsPathRooted(path))
        {
            return Path.GetFullPath(path);
        }

        return Path.GetFullPath(Path.Combine(workspaceRoot, path));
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

    private static string ResolveConfigPath(string? explicitPath, string workspaceRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            string full = Path.GetFullPath(explicitPath);
            if (!File.Exists(full))
            {
                throw new FileNotFoundException($"Specified config file was not found: '{full}'.", full);
            }

            return full;
        }

        string[] candidates =
        [
            Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json"),
            Path.Combine(AppContext.BaseDirectory, "appsettings.json"),
            Path.Combine(workspaceRoot, "tools", "LibertyCore.PacketLogger", "appsettings.json")
        ];

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        throw new FileNotFoundException(
            "Could not locate appsettings.json in the working directory, application directory, or tools/LibertyCore.PacketLogger.");
    }

    private static bool TryReadOptionValue(
        string[] args,
        ref int index,
        string optionName,
        out string? value,
        out string error)
    {
        if (index + 1 >= args.Length)
        {
            value = null;
            error = $"Missing value for '{optionName}'.";
            return false;
        }

        index++;
        value = args[index];
        error = string.Empty;
        return true;
    }
}
