using System.Text.Json;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.MappingsProvider.Usmap;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;

namespace LibertyCore.ProbeCore;

/// <summary>
/// Reads level packages (<c>.umap</c>) from the client paks and reports the actors that place NPCs,
/// so placements can come from game data instead of a packet capture.
/// Discovery step: it keeps a class histogram per package and the serialized properties of every
/// export whose class name looks like an NPC spawner.
/// </summary>
public static class LevelPlacementProbe
{
    public sealed record ActorEntry(string Package, string Name, string Class, string PropertiesJson);

    public sealed record PackageEntry(string Package, int ExportCount, IReadOnlyDictionary<string, int> ClassCounts);

    public sealed record SurveyReport(
        string Probe,
        int SchemaVersion,
        string PathFilter,
        int PackagesVisited,
        int PackagesLoaded,
        IReadOnlyList<PackageEntry> Packages,
        IReadOnlyList<ActorEntry> Actors);

    public static int Survey(
        string clientPaksPath,
        string aesKeyHex,
        string usmapPath,
        string pathFilter,
        int maxPackages,
        string outPath)
    {
        if (!Directory.Exists(clientPaksPath))
        {
            Console.WriteLine($"  [LevelPlacementProbe] Paks directory not found: {clientPaksPath}");
            return 0;
        }

        var versions = new VersionContainer(EGame.GAME_ThroneAndLiberty);
        using var provider = new DefaultFileProvider(clientPaksPath, SearchOption.AllDirectories, versions, StringComparer.OrdinalIgnoreCase);
        provider.Initialize();

        var keys = new Dictionary<FGuid, FAesKey>();
        FAesKey? parsedKey = TryParseAesKey(aesKeyHex);
        foreach (var reader in provider.UnloadedVfs)
        {
            keys[reader.EncryptionKeyGuid] = parsedKey ?? new FAesKey(new byte[32]);
        }

        if (!keys.ContainsKey(new FGuid()))
        {
            keys[new FGuid()] = parsedKey ?? new FAesKey(new byte[32]);
        }

        provider.SubmitKeys(keys);
        provider.Mount();

        if (File.Exists(usmapPath))
        {
            provider.MappingsContainer = new FileUsmapTypeMappingsProvider(usmapPath);
        }

        List<GameFile> candidates = provider.Files.Values
            .Where(f => f.Path.EndsWith(".umap", StringComparison.OrdinalIgnoreCase))
            .Where(f => string.IsNullOrWhiteSpace(pathFilter) || f.Path.Contains(pathFilter, StringComparison.OrdinalIgnoreCase))
            .GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Take(maxPackages)
            .ToList();

        Console.WriteLine($"  [LevelPlacementProbe] {candidates.Count} .umap packages match '{pathFilter}'.");

        var packages = new List<PackageEntry>();
        var actors = new List<ActorEntry>();
        var globalClassCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int loaded = 0;
        foreach (GameFile file in candidates)
        {
            try
            {
                if (!provider.TryLoadPackage(file, out IPackage? pkg) || pkg is null)
                {
                    continue;
                }

                loaded++;
                UObject[] exports = pkg.GetExports().ToArray();
                Dictionary<string, int> classCounts = exports
                    .Select(e => e.ExportType ?? "?")
                    .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                packages.Add(new PackageEntry(file.Path, exports.Length, classCounts));
                foreach ((string cls, int n) in classCounts)
                {
                    globalClassCounts[cls] = globalClassCounts.GetValueOrDefault(cls) + n;
                }

                foreach (UObject export in exports)
                {
                    string className = export.ExportType ?? string.Empty;
                    if (!LooksLikeNpcSpawner(className))
                    {
                        continue;
                    }

                    string json = JsonConvert.SerializeObject(export);
                    // Keep only entries that can be an NPC placement; the rest are props (MapHiveActor HV_FO_*).
                    bool npcLike = className.Contains("Npc", StringComparison.OrdinalIgnoreCase) ||
                                   className.Contains("Character", StringComparison.OrdinalIgnoreCase) ||
                                   json.Contains("HV_CT_", StringComparison.OrdinalIgnoreCase);
                    if (!npcLike)
                    {
                        continue;
                    }

                    actors.Add(new ActorEntry(file.Path, export.Name, className, json));
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [LevelPlacementProbe] {file.Path} failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        var report = new SurveyReport("LevelPlacementProbe", 1, pathFilter, candidates.Count, loaded, packages, actors);
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        File.WriteAllText(outPath, System.Text.Json.JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }) + "\n");

        Console.WriteLine($"  [LevelPlacementProbe] Loaded {loaded}/{candidates.Count} packages, {actors.Count} NPC-spawner actors -> {outPath}");
        foreach (var group in globalClassCounts
                     .OrderByDescending(kv => kv.Value)
                     .Take(25))
        {
            Console.WriteLine($"    class {group.Key,-60} exports={group.Value}");
        }

        return actors.Count;
    }

    /// <summary>
    /// Loads the packages whose path contains <paramref name="pathFilter"/> and writes the serialized
    /// exports of each one to <paramref name="outPath"/>. Used to inspect Hive entity assets (do they
    /// carry a spawn transform?).
    /// </summary>
    public static int DumpPackages(
        string clientPaksPath,
        string aesKeyHex,
        string usmapPath,
        string pathFilter,
        int maxPackages,
        string outPath)
    {
        if (!Directory.Exists(clientPaksPath))
        {
            Console.WriteLine($"  [LevelPlacementProbe] Paks directory not found: {clientPaksPath}");
            return 0;
        }

        var versions = new VersionContainer(EGame.GAME_ThroneAndLiberty);
        using var provider = new DefaultFileProvider(clientPaksPath, SearchOption.AllDirectories, versions, StringComparer.OrdinalIgnoreCase);
        provider.Initialize();

        var keys = new Dictionary<FGuid, FAesKey>();
        FAesKey? parsedKey = TryParseAesKey(aesKeyHex);
        foreach (var reader in provider.UnloadedVfs)
        {
            keys[reader.EncryptionKeyGuid] = parsedKey ?? new FAesKey(new byte[32]);
        }

        if (!keys.ContainsKey(new FGuid()))
        {
            keys[new FGuid()] = parsedKey ?? new FAesKey(new byte[32]);
        }

        provider.SubmitKeys(keys);
        provider.Mount();
        if (File.Exists(usmapPath))
        {
            provider.MappingsContainer = new FileUsmapTypeMappingsProvider(usmapPath);
        }

        List<GameFile> candidates = provider.Files.Values
            .Where(f => f.Path.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
            .Where(f => f.Path.Contains(pathFilter, StringComparison.OrdinalIgnoreCase))
            .GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Take(maxPackages)
            .ToList();

        var dumped = new List<object>();
        foreach (GameFile file in candidates)
        {
            try
            {
                if (!provider.TryLoadPackage(file, out IPackage? pkg) || pkg is null)
                {
                    continue;
                }

                foreach (UObject export in pkg.GetExports())
                {
                    dumped.Add(new
                    {
                        package = file.Path,
                        name = export.Name,
                        type = export.ExportType,
                        json = JsonConvert.SerializeObject(export)
                    });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [LevelPlacementProbe] {file.Path} failed: {ex.Message}");
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        File.WriteAllText(outPath, System.Text.Json.JsonSerializer.Serialize(
            new { probe = "LevelPlacementProbe.DumpPackages", filter = pathFilter, exports = dumped },
            new JsonSerializerOptions { WriteIndented = true }) + "\n");
        Console.WriteLine($"  [LevelPlacementProbe] Dumped {dumped.Count} exports from {candidates.Count} packages -> {outPath}");
        return dumped.Count;
    }

    private static bool LooksLikeNpcSpawner(string className) =>
        className.Contains("Npc", StringComparison.OrdinalIgnoreCase) ||
        className.Contains("Hive", StringComparison.OrdinalIgnoreCase) ||
        className.Contains("Spawn", StringComparison.OrdinalIgnoreCase);

    private static FAesKey? TryParseAesKey(string keyHex)
    {
        string trimmed = keyHex.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[2..];
        }

        if (trimmed.Length != 64)
        {
            return null;
        }

        byte[] bytes = new byte[32];
        for (int i = 0; i < 32; i++)
        {
            bytes[i] = Convert.ToByte(trimmed.Substring(i * 2, 2), 16);
        }

        return new FAesKey(bytes);
    }
}
