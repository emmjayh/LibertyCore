using System.Text.Json;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Versions;
using LibertyCore.ProbeCore;

// World Partition probe for Throne and Liberty.
//   (default)  dump the exports of one cell
//   --scan     walk a cell range and record every NPC actor (name + world position)
// Only values stored in the client assets are reported; nothing is guessed.

string repoRoot = ProbeEnvironment.ResolveRepoRoot();
string paksPath = ProbeEnvironment.GetArgValue(args, "--paks") ?? ProbeEnvironment.DefaultClientPaksPath;
string aesKey = ProbeEnvironment.GetArgValue(args, "--aes") ?? ProbeEnvironment.DefaultClientAesKey;
const string cellRoot = "TL/Content/Map/ElmoredenWP/Levels/MainGrid/";

if (!Directory.Exists(paksPath))
{
    Console.WriteLine($"  Paks directory not found: {paksPath}");
    return 2;
}

var versions = new VersionContainer(EGame.GAME_ThroneAndLiberty);
using var provider = new DefaultFileProvider(paksPath, SearchOption.AllDirectories, versions, StringComparer.OrdinalIgnoreCase);
provider.Initialize();

var keys = new Dictionary<FGuid, FAesKey>();
byte[] zeroKey = new byte[32];
FAesKey? parsedKey = null;
try
{
    parsedKey = new FAesKey(aesKey.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? aesKey[2..] : aesKey);
}
catch (Exception ex)
{
    Console.WriteLine($"  Bad AES key: {ex.Message}");
}

foreach (var reader in provider.UnloadedVfs)
{
    keys[reader.EncryptionKeyGuid] = parsedKey ?? new FAesKey(zeroKey);
}

if (!keys.ContainsKey(new FGuid()))
{
    keys[new FGuid()] = parsedKey ?? new FAesKey(zeroKey);
}

provider.SubmitKeys(keys);
provider.Mount();

bool scan = args.Contains("--scan", StringComparer.OrdinalIgnoreCase);
if (!scan)
{
    return RunSingleCell();
}

return RunScan();

int RunSingleCell()
{
    string? explicitPackage = ProbeEnvironment.GetArgValue(args, "--package");
    string cell = ProbeEnvironment.GetArgValue(args, "--cell") ?? "0/WPRT_Elmoreden_P_MainGrid_Cell_L0_X0_Y0.umap";
    string packagePath = explicitPackage is { Length: > 0 }
        ? (explicitPackage.EndsWith(".umap", StringComparison.OrdinalIgnoreCase) ? explicitPackage[..^5] : explicitPackage)
        : cellRoot + cell;
    if (explicitPackage is null)
    {
        packagePath = packagePath[..^0];
    }

    if (!provider.TryGetGameFile(packagePath + ".umap", out var gameFile))
    {
        Console.WriteLine($"  Cell not found: {packagePath}.umap");
        return 3;
    }

    if (!provider.TryLoadPackage(gameFile, out IPackage? package) || package is null)
    {
        Console.WriteLine("  TryLoadPackage failed.");
        return 4;
    }

    UObject[] exports = package.GetExports().ToArray();
    Console.WriteLine($"  Reading: {gameFile.Path} ({exports.Length} exports)");

    if (args.Contains("--types", StringComparer.OrdinalIgnoreCase))
    {
        foreach (var group in exports.GroupBy(e => e.ExportType).OrderByDescending(g => g.Count()))
        {
            Console.WriteLine($"    {group.Key,-40} {group.Count()}");
        }

        return 0;
    }

    bool showProps = args.Contains("--props", StringComparer.OrdinalIgnoreCase);
    string? nameFilter = ProbeEnvironment.GetArgValue(args, "--filter");
    int shown = 0;
    foreach (UObject export in exports)
    {
        if (!string.IsNullOrWhiteSpace(nameFilter) &&
            !export.Name.Contains(nameFilter, StringComparison.OrdinalIgnoreCase))
        {
            continue;
        }

        Console.WriteLine($"    {export.ExportType,-32} {export.Name}");
        if (showProps)
        {
            try
            {
                foreach (var prop in export.Properties)
                {
                    string value = prop.Tag?.GenericValue?.ToString() ?? string.Empty;
                    Console.WriteLine($"        {prop.Name,-34} {value}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"        <properties unreadable: {ex.GetType().Name}>");
            }
        }

        if (++shown >= (showProps ? 12 : 400))
        {
            Console.WriteLine("    ... (truncated)");
            break;
        }
    }

    return 0;
}

int RunScan()
{
    int x0 = int.Parse(ProbeEnvironment.GetArgValue(args, "--x0") ?? "-38");
    int x1 = int.Parse(ProbeEnvironment.GetArgValue(args, "--x1") ?? "20");
    int y0 = int.Parse(ProbeEnvironment.GetArgValue(args, "--y0") ?? "-24");
    int y1 = int.Parse(ProbeEnvironment.GetArgValue(args, "--y1") ?? "36");
    string outPath = ProbeEnvironment.GetArgValue(args, "--out")
        ?? Path.Combine(repoRoot, "data", "probe_out", "world", "npc_actors.json");
    Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);

    var rows = new List<Dictionary<string, object?>>();
    int cellsRead = 0;
    int cellsFailed = 0;

    for (int x = x0; x <= x1; x++)
    {
        for (int y = y0; y <= y1; y++)
        {
            string packagePath = $"{cellRoot}0/WPRT_Elmoreden_P_MainGrid_Cell_L0_X{x}_Y{y}";
            if (!provider.TryGetGameFile(packagePath + ".umap", out var gameFile))
            {
                continue;
            }

            IPackage? package;
            try
            {
                if (!provider.TryLoadPackage(gameFile, out package) || package is null)
                {
                    cellsFailed++;
                    continue;
                }
            }
            catch
            {
                cellsFailed++;
                continue;
            }

            cellsRead++;
            UObject[] exports;
            try
            {
                exports = package.GetExports().ToArray();
            }
            catch
            {
                cellsFailed++;
                continue;
            }

            var byName = new Dictionary<string, UObject>(StringComparer.OrdinalIgnoreCase);
            foreach (UObject export in exports)
            {
                byName[export.Name] = export;
            }

            foreach (UObject export in exports)
            {
                bool isHiveActor = string.Equals(export.ExportType, "MapHiveActor", StringComparison.OrdinalIgnoreCase)
                                   || export.Name.StartsWith("HV_", StringComparison.OrdinalIgnoreCase);
                if (!isHiveActor)
                {
                    continue;
                }

                string hivePath;
                try
                {
                    hivePath = export.GetOrDefault<string>("HiveEntity", string.Empty);
                }
                catch
                {
                    continue;
                }

                bool looksNpc = hivePath.Contains("/Hive/NPC/", StringComparison.OrdinalIgnoreCase)
                                || export.Name.StartsWith("HV_CT_", StringComparison.OrdinalIgnoreCase);
                if (!looksNpc)
                {
                    continue;
                }

                float px = 0f, py = 0f, pz = 0f;
                bool hasPosition = false;
                try
                {
                    UObject? root = null;
                    if (export.Properties.FirstOrDefault(p => p.Name.Text == "RootComponent")?.Tag?.GenericValue is UObject obj)
                    {
                        root = obj;
                    }
                    else
                    {
                        string rootRef = export.GetOrDefault<string>("RootComponent", string.Empty);
                        int dot = rootRef.LastIndexOf('.');
                        if (dot >= 0)
                        {
                            string compName = rootRef[(dot + 1)..];
                            byName.TryGetValue(compName, out root);
                        }
                    }

                    if (root is not null)
                    {
                        FVector location = root.GetOrDefault<FVector>("RelativeLocation", default);
                        px = location.X;
                        py = location.Y;
                        pz = location.Z;
                        hasPosition = true;
                    }
                }
                catch
                {
                    hasPosition = false;
                }

                rows.Add(new Dictionary<string, object?>
                {
                    ["cell"] = $"X{x}_Y{y}",
                    ["actor"] = export.Name,
                    ["hive"] = hivePath,
                    ["x"] = hasPosition ? px : null,
                    ["y"] = hasPosition ? py : null,
                    ["z"] = hasPosition ? pz : null
                });
            }
        }

        Console.WriteLine($"  X{x}: cells read={cellsRead} failed={cellsFailed} npc actors={rows.Count}");
    }

    var payload = new
    {
        probe = "MapProbe",
        schema_version = 1,
        cell_root = cellRoot,
        x_range = new[] { x0, x1 },
        y_range = new[] { y0, y1 },
        cells_read = cellsRead,
        cells_failed = cellsFailed,
        npc_actor_count = rows.Count,
        records = rows
    };

    File.WriteAllText(outPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }) + "\n");
    Console.WriteLine($"  Wrote {rows.Count} NPC actors -> {outPath}");
    return 0;
}
