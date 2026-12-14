using System.Text.Json;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.MappingsProvider.Usmap;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Engine;
using CUE4Parse.UE4.Assets.Exports.Internationalization;
using CUE4Parse.UE4.Localization;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;

namespace LibertyCore.ProbeCore;

public sealed record PakInspectResult(
    bool Mounted,
    int TotalFiles,
    int EncryptedGuidsMissingKey,
    int CandidateDataTableFiles,
    int CandidateStringTableFiles,
    int CandidateLocresFiles,
    int CandidateWorldMapFiles,
    int ExportedJsonFiles,
    int ExportedLocresStrings,
    int IndexedDataTables,
    int IndexedDataTableRowKeys,
    int FailedFiles,
    bool HasUsmap,
    string? SampleFailure);

public sealed record RawDataTableIndexEntry(
    string AssetPath,
    string PackageName,
    string RowStruct,
    string[] RowKeys,
    string[] NameMap,
    string[] ImportMap);

/// <summary>
/// Mounts local Unreal Engine 4/5 (.pak / .utoc / .ucas) containers via CUE4Parse and exports:
/// 1) asset_manifest.json (full archive path manifest),
/// 2) datatables_raw_index.json (raw DataTable NameMap / ImportMap / RowKey index),
/// 3) English Locres &amp; StringTable JSON files, and full UDataTable JSONs when .usmap is present.
/// </summary>
public static class Cue4ParsePakExtractor
{
    private static readonly JsonSerializerSettings ExportJsonSettings = new()
    {
        Formatting = Formatting.Indented
    };

    private static readonly HashSet<string> MetadataNamesToIgnore = new(StringComparer.OrdinalIgnoreCase)
    {
        "None",
        "Class",
        "RowStruct",
        "TLJsonDataTable",
        "DataTable",
        "ScriptStruct",
        "Object",
        "CoreUObject"
    };

    private static bool _tlDataTableRegistered;

    public sealed record GameplayDumpSummary(
        bool Success,
        int ExportedDataTables,
        int ExportedTotalRows,
        int ExportedClientXmls,
        int FailedCount,
        IReadOnlyList<(string RelativePath, int RowCount)> Tables);

    /// <summary>
    /// Mounts <c>Content/Paks</c> with <see cref="FileUsmapTypeMappingsProvider"/> and dumps all
    /// non-<c>TLString*</c> <c>DataTable</c>, <c>CompositeDataTable</c>, <c>TLJsonDataTable</c>,
    /// and <c>ClientXml</c> assets under <c>TL/Content/Game/</c> into <paramref name="outputAssetsDir"/>
    /// preserving relative package paths.
    /// </summary>
    public static GameplayDumpSummary DumpAllGameplayAssets(
        string clientPaksPath,
        string aesKeyHex,
        string usmapPath,
        string outputAssetsDir)
    {
        if (!Directory.Exists(clientPaksPath))
        {
            Console.WriteLine($"  [AssetProbe/CUE4Parse] Paks directory not found: {clientPaksPath}");
            return new GameplayDumpSummary(false, 0, 0, 0, 0, []);
        }

        bool hasUsmap = File.Exists(usmapPath);
        // TLJsonDataTable rows are typed JSON rows and read fine without a .usmap. Register it always,
        // otherwise every quest/NPC/item table decodes to 0 rows and is skipped when no mapping file is present.
        if (!_tlDataTableRegistered)
        {
            ObjectTypeRegistry.RegisterClass("TLJsonDataTable", typeof(UDataTable));
            _tlDataTableRegistered = true;
        }

        var versions = new VersionContainer(EGame.GAME_ThroneAndLiberty);
        using var provider = new DefaultFileProvider(clientPaksPath, SearchOption.AllDirectories, versions, StringComparer.OrdinalIgnoreCase);

        if (hasUsmap)
        {
            provider.MappingsContainer = new FileUsmapTypeMappingsProvider(usmapPath);
            Console.WriteLine($"  [AssetProbe/CUE4Parse] Loaded .usmap: {usmapPath}");
        }

        provider.Initialize();
        provider.Mount();
        var keys = new Dictionary<FGuid, FAesKey>();
        byte[] zeroKey = new byte[32];
        FAesKey? parsedKey = TryParseAesKey(aesKeyHex);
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

        Console.WriteLine($"  [AssetProbe/CUE4Parse] Mounted {provider.MountedVfs.Count} VFS readers (unloaded={provider.UnloadedVfs.Count}, totalFiles={provider.Files.Count}).");
        Directory.CreateDirectory(outputAssetsDir);

        int exportedTables = 0;
        int totalRows = 0;
        int exportedXmls = 0;
        int failed = 0;
        var tableSummary = new List<(string RelativePath, int RowCount)>();

        // 1. Dump all ClientXml files under TL/Content/Game/ClientXml/
        foreach ((string path, GameFile file) in provider.Files)
        {
            if (!path.Contains("/Game/ClientXml/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (path.EndsWith(".uexp", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".ubulk", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                if (file.TryRead(out byte[]? rawBytes) && rawBytes is { Length: > 0 })
                {
                    string rel = path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                    string outPath = Path.Combine(outputAssetsDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                    File.WriteAllBytes(outPath, rawBytes);
                    exportedXmls++;
                }
            }
            catch
            {
                failed++;
            }
        }

        // 2. Dump all non-TLString* DataTable / CompositeDataTable / TLJsonDataTable assets under TL/Content/Game/
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string path, GameFile file) in provider.Files)
        {
            if (!path.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!path.Contains("Game/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string fileName = Path.GetFileNameWithoutExtension(path) ?? string.Empty;
            if (fileName.StartsWith("TLString", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Localization/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool isTablePath =
                path.Contains("Game/Client/Table/", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("Game/Client/GuidTable/", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("TLItem", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("TLNpc", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("TLQuest", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("TLShop", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("TLLoot", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("TLDrop", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("TLPolymorph", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("TLMorph", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("TLZone", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("TLWarp", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("TLSkill", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("TLEffect", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("TLTutorial", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("DT_", StringComparison.OrdinalIgnoreCase);

            if (!isTablePath || !seenPaths.Add(path))
            {
                continue;
            }

            try
            {
                if (!provider.TryLoadPackage(file, out IPackage? pkg) || pkg is null)
                {
                    continue;
                }

                UObject[] exports = pkg.GetExports().ToArray();
                int rowCount = exports.OfType<UDataTable>().Sum(dt => dt.RowMap.Count);
                if (rowCount <= 0)
                {
                    continue;
                }

                string cleanRel = path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                string targetPath = Path.ChangeExtension(Path.Combine(outputAssetsDir, cleanRel), ".json");
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                File.WriteAllText(targetPath, JsonConvert.SerializeObject(exports, ExportJsonSettings));

                exportedTables++;
                totalRows += rowCount;
                string relOut = Path.ChangeExtension(path.TrimStart('/'), ".json") ?? path.TrimStart('/');
            tableSummary.Add((relOut, rowCount));
            }
            catch
            {
                failed++;
            }
        }

        Console.WriteLine($"  [AssetProbe/CUE4Parse] Exported {exportedTables} DataTables ({totalRows:N0} rows) and {exportedXmls} ClientXml files (failed={failed}).");
        return new GameplayDumpSummary(true, exportedTables, totalRows, exportedXmls, failed, tableSummary);
    }

    /// <summary>
    /// Lists mounted package paths whose name contains <paramref name="substring"/> (case-insensitive).
    /// Names come from the pak index and need no AES keys, so this is safe to run with an unmounted payload.
    /// </summary>
    /// <summary>
    /// Writes every mounted package path to <paramref name="outPath"/>, one per line, sorted.
    /// Used to find the level packages (<c>.umap</c>) that hold NPC placements.
    /// </summary>
    public static int ExportPackagePathManifest(string clientPaksPath, string aesKeyHex, string outPath)
    {
        if (!Directory.Exists(clientPaksPath))
        {
            Console.WriteLine($"  [CUE4Parse] Paks directory not found: {clientPaksPath}");
            return 0;
        }

        var versions = new VersionContainer(EGame.GAME_ThroneAndLiberty);
        using var provider = new DefaultFileProvider(clientPaksPath, SearchOption.AllDirectories, versions, StringComparer.OrdinalIgnoreCase);
        provider.Initialize();

        var keys = new Dictionary<FGuid, FAesKey>();
        byte[] zeroKey = new byte[32];
        FAesKey? parsedKey = TryParseAesKey(aesKeyHex);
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

        string[] paths = provider.Files.Keys
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        File.WriteAllLines(outPath, paths);
        Console.WriteLine($"  [CUE4Parse] Wrote {paths.Length:N0} package paths -> {outPath}");
        return paths.Length;
    }

    public static IReadOnlyList<string> ListPackagePaths(
        string clientPaksPath,
        string aesKeyHex,
        string substring,
        int limit = 200)
    {
        if (!Directory.Exists(clientPaksPath))
        {
            Console.WriteLine($"  [CUE4Parse] Paks directory not found: {clientPaksPath}");
            return [];
        }

        var versions = new VersionContainer(EGame.GAME_ThroneAndLiberty);
        using var provider = new DefaultFileProvider(clientPaksPath, SearchOption.AllDirectories, versions, StringComparer.OrdinalIgnoreCase);
        provider.Initialize();

        var keys = new Dictionary<FGuid, FAesKey>();
        byte[] zeroKey = new byte[32];
        FAesKey? parsedKey = TryParseAesKey(aesKeyHex);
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

        Console.WriteLine($"  [CUE4Parse] Total indexed files: {provider.Files.Count}");
        foreach (string sample in provider.Files.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).Take(5))
        {
            Console.WriteLine($"    sample: {sample}");
        }

        return provider.Files.Keys
            .Where(path => path.Contains(substring, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();
    }

    public static PakInspectResult MountAndOptionallyDump(
        string clientPaksPath,
        string aesKeyHex,
        string usmapPath,
        string outputDumpDir,
        bool dumpJson,
        int maxSampleProbe = 5,
        bool dumpCombatUsmap = false,
        bool extractZoneFloorNav = false,
        string? zoneFloorNavOutputPath = null)
    {
        bool hasUsmap = File.Exists(usmapPath);
        if (!Directory.Exists(clientPaksPath))
        {
            Console.WriteLine($"  [CUE4Parse] Paks directory not found: {clientPaksPath}");
            return new PakInspectResult(false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, hasUsmap, "Paks directory not found");
        }

        // TLJsonDataTable rows are typed JSON rows and read fine without a .usmap, so register it always.
        if (!_tlDataTableRegistered)
        {
            ObjectTypeRegistry.RegisterClass("TLJsonDataTable", typeof(UDataTable));
            _tlDataTableRegistered = true;
        }

        var versions = new VersionContainer(EGame.GAME_ThroneAndLiberty);
        using var provider = new DefaultFileProvider(clientPaksPath, SearchOption.AllDirectories, versions, StringComparer.OrdinalIgnoreCase);

        if (hasUsmap)
        {
            provider.MappingsContainer = new FileUsmapTypeMappingsProvider(usmapPath);
            Console.WriteLine($"  [CUE4Parse] Loaded .usmap mappings: {usmapPath}");
        }
        else
        {
            Console.WriteLine($"  [CUE4Parse] No .usmap found at {usmapPath}; DataTable row structs (TLJsonDataTable) require build 1.493.12.11086 .usmap, while .locres / StringTables / DataTable NameMaps extract natively.");
        }

        provider.Initialize();

        var keys = new Dictionary<FGuid, FAesKey>();
        byte[] zeroKey = new byte[32];
        FAesKey? parsedKey = TryParseAesKey(aesKeyHex);

        foreach (var reader in provider.UnloadedVfs)
        {
            keys[reader.EncryptionKeyGuid] = parsedKey ?? new FAesKey(zeroKey);
        }

        if (!keys.ContainsKey(new FGuid()))
        {
            keys[new FGuid()] = parsedKey ?? new FAesKey(zeroKey);
        }

        int submitted = provider.SubmitKeys(keys);
        if (provider.UnloadedVfs.Count > 0 && parsedKey is not null)
        {
            var fallbackZeroKeys = new Dictionary<FGuid, FAesKey>();
            foreach (var reader in provider.UnloadedVfs)
            {
                fallbackZeroKeys[reader.EncryptionKeyGuid] = new FAesKey(zeroKey);
            }

            submitted += provider.SubmitKeys(fallbackZeroKeys);
        }

        provider.Mount();

        int missingKeys = provider.UnloadedVfs.Count;
        int totalFiles = provider.Files.Count;
        Console.WriteLine(
            $"  [CUE4Parse] Mounted VFS: {provider.MountedVfs.Count} active readers, {missingKeys} unloaded readers, {totalFiles} total files (submitted {submitted} keys).");

        List<GameFile> dataTableCandidates = [];
        List<GameFile> stringTableCandidates = [];
        List<GameFile> worldCandidates = [];
        List<GameFile> locresCandidates = [];

        foreach ((string path, GameFile file) in provider.Files)
        {
            if (path.StartsWith("Engine/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (path.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
            {
                if (IsStringTableCandidate(path))
                {
                    stringTableCandidates.Add(file);
                }
                else if (IsDataTableCandidate(path))
                {
                    dataTableCandidates.Add(file);
                }
            }
            else if (path.EndsWith(".umap", StringComparison.OrdinalIgnoreCase))
            {
                worldCandidates.Add(file);
            }
            else if (path.EndsWith(".locres", StringComparison.OrdinalIgnoreCase))
            {
                locresCandidates.Add(file);
            }
        }

        string[] distinctDataTables = dataTableCandidates.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p).ToArray();
        string[] distinctStringTables = stringTableCandidates.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p).ToArray();
        string[] distinctLocres = locresCandidates.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p).ToArray();
        string[] distinctMaps = worldCandidates.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p).ToArray();

        Console.WriteLine(
            $"  [CUE4Parse] Discovered game assets â€” DataTables: {distinctDataTables.Length}, StringTables: {distinctStringTables.Length}, Locres: {distinctLocres.Length}, Maps (.umap): {distinctMaps.Length}");

        int exportedFiles = 0;
        int exportedLocresStrings = 0;
        int indexedDataTables = 0;
        int indexedDataTableRowKeys = 0;
        int failed = 0;
        string? sampleFailure = null;

        if (dumpJson)
        {
            Directory.CreateDirectory(outputDumpDir);
            string manifestPath = Path.Combine(outputDumpDir, "asset_manifest.json");
            var manifest = new
            {
                GeneratedAtUtc = DateTimeOffset.UtcNow,
                ClientPaksPath = clientPaksPath,
                HasUsmap = hasUsmap,
                MountedVfsCount = provider.MountedVfs.Count,
                UnloadedVfsCount = missingKeys,
                TotalMountedFiles = totalFiles,
                Counts = new
                {
                    DataTables = distinctDataTables.Length,
                    StringTables = distinctStringTables.Length,
                    Locres = distinctLocres.Length,
                    WorldMaps = distinctMaps.Length
                },
                DataTables = distinctDataTables,
                StringTables = distinctStringTables,
                Locres = distinctLocres,
                WorldMaps = distinctMaps
            };

            File.WriteAllText(manifestPath, JsonConvert.SerializeObject(manifest, ExportJsonSettings));
            exportedFiles++;
            Console.WriteLine($"  [CUE4Parse] Exported asset manifest -> asset_manifest.json");
        }

        // 1. Probe or export English .locres files (deserialize cleanly without .usmap).
        IEnumerable<GameFile> englishLocres = locresCandidates
            .Where(f => f.Path.Contains("/en/", StringComparison.OrdinalIgnoreCase) ||
                        f.Path.Contains("/en-US/", StringComparison.OrdinalIgnoreCase))
            .GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First());

        if (dumpJson)
        {
            var mergedLocres = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (GameFile locFile in englishLocres)
            {
                try
                {
                    if (locFile.TryCreateReader(out var archive))
                    {
                        var locres = new FTextLocalizationResource(archive);
                        foreach ((var ns, var entries) in locres.Entries)
                        {
                            string nsStr = ns.Str ?? string.Empty;
                            foreach ((var key, var entry) in entries)
                            {
                                string keyStr = key.Str ?? string.Empty;
                                string valueStr = entry.LocalizedString;
                                if (string.IsNullOrWhiteSpace(keyStr) || string.IsNullOrWhiteSpace(valueStr))
                                {
                                    continue;
                                }

                                string composite = string.IsNullOrWhiteSpace(nsStr) ? keyStr : $"{nsStr}::{keyStr}";
                                mergedLocres[composite] = valueStr;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    sampleFailure ??= $"{locFile.Path}: {ex.GetType().Name}: {ex.Message}";
                }
            }

            if (mergedLocres.Count > 0)
            {
                string locOutPath = Path.Combine(outputDumpDir, "Localization", "TL_Game_en_locres.json");
                Directory.CreateDirectory(Path.GetDirectoryName(locOutPath)!);
                var payload = new
                {
                    Type = "StringTable",
                    Name = "TL_Game_en_locres",
                    StringTable = new
                    {
                        TableNamespace = string.Empty,
                        KeysToEntries = mergedLocres
                    }
                };
                File.WriteAllText(locOutPath, JsonConvert.SerializeObject(new[] { payload }, ExportJsonSettings));
                exportedFiles++;
                exportedLocresStrings = mergedLocres.Count;
                Console.WriteLine($"  [CUE4Parse] Exported {exportedLocresStrings} English localization strings -> Localization/TL_Game_en_locres.json");
            }
        }
        else
        {
            foreach (GameFile locFile in englishLocres.Take(3))
            {
                try
                {
                    if (locFile.TryCreateReader(out var archive))
                    {
                        var locres = new FTextLocalizationResource(archive);
                        int count = locres.Entries.Values.Sum(ns => ns.Count);
                        exportedLocresStrings += count;
                        Console.WriteLine($"  [CUE4Parse] Locres OK: {locFile.Path} ({locres.Entries.Count} namespaces, {count} strings)");
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    sampleFailure ??= $"{locFile.Path}: {ex.Message}";
                }
            }
        }

        // 2. Probe or export English/neutral UStringTable assets (work cleanly without .usmap).
        IEnumerable<GameFile> stringTableWork = stringTableCandidates
            .Where(IsEnglishOrNeutralStringTable)
            .GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First());

        foreach (GameFile gameFile in dumpJson ? stringTableWork : stringTableWork.Take(maxSampleProbe))
        {
            try
            {
                if (!provider.TryLoadPackage(gameFile, out IPackage? package) || package is null)
                {
                    failed++;
                    sampleFailure ??= $"TryLoadPackage returned false for {gameFile.Path}";
                    continue;
                }

                UObject[] exports = package.GetExports().ToArray();
                if (!dumpJson && exports.Length > 0 && exports[0] is UStringTable st)
                {
                    Console.WriteLine($"  [CUE4Parse] StringTable OK: {gameFile.Path} ({st.StringTable.KeysToEntries.Count} entries)");
                }

                if (dumpJson && exports.Any(e => e is UStringTable))
                {
                    string cleanRel = gameFile.Path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                    string targetPath = Path.ChangeExtension(Path.Combine(outputDumpDir, cleanRel), ".json");
                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    File.WriteAllText(targetPath, JsonConvert.SerializeObject(exports, ExportJsonSettings));
                    exportedFiles++;
                }
            }
            catch (Exception ex)
            {
                failed++;
                sampleFailure ??= $"{gameFile.Path}: {ex.GetType().Name}: {ex.Message}";
            }
        }

        // 3. Probe/index DataTable NameMap + ImportMap + RowKeys (and dump full UDataTable JSON when .usmap is loaded).
        IEnumerable<GameFile> uniqueDataTables = dataTableCandidates
            .GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First());

        List<RawDataTableIndexEntry>? rawIndexEntries = dumpJson ? [] : null;
        foreach (GameFile dtFile in dumpJson ? uniqueDataTables : uniqueDataTables.Take(maxSampleProbe))
        {
            try
            {
                if (!provider.TryLoadPackage(dtFile, out IPackage? pkg) || pkg is null)
                {
                    failed++;
                    sampleFailure ??= $"TryLoadPackage returned false for {dtFile.Path}";
                    continue;
                }

                UObject[] exports = pkg.GetExports().ToArray();
                string rowStruct = ResolveRowStructName(exports);
                string[] nameMap = pkg.NameMap
                    .Select(n => n.Name ?? string.Empty)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                string[] importMap = pkg switch
                {
                    IoPackage ioPkg => ioPkg.ImportMap.Select(i => i.ToString() ?? string.Empty).ToArray(),
                    Package uPkg => uPkg.ImportMap.Select(i => i.ObjectName.Text ?? string.Empty).ToArray(),
                    _ => []
                };
                string[] rowKeys = ExtractCandidateRowKeys(nameMap, rowStruct);

                indexedDataTables++;
                indexedDataTableRowKeys += rowKeys.Length;

                if (!dumpJson)
                {
                    Console.WriteLine(
                        $"  [CUE4Parse] DataTable probe {dtFile.Path} => RowStruct={rowStruct}, NameMap={nameMap.Length}, RowKeys={rowKeys.Length}");
                }
                else
                {
                    rawIndexEntries!.Add(new RawDataTableIndexEntry(
                        dtFile.Path,
                        pkg.Name,
                        rowStruct,
                        rowKeys,
                        nameMap,
                        importMap));

                    if (hasUsmap && exports.Any(e => e is UDataTable dt && dt.RowMap.Count > 0))
                    {
                        string cleanRel = dtFile.Path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                        string targetPath = Path.ChangeExtension(Path.Combine(outputDumpDir, cleanRel), ".json");
                        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                        File.WriteAllText(targetPath, JsonConvert.SerializeObject(exports, ExportJsonSettings));
                        exportedFiles++;
                    }
                }
            }
            catch (Exception ex)
            {
                failed++;
                sampleFailure ??= $"{dtFile.Path}: {ex.GetType().Name}: {ex.Message}";
            }
        }

        if (dumpJson && rawIndexEntries is not null)
        {
            string indexPath = Path.Combine(outputDumpDir, "datatables_raw_index.json");
            File.WriteAllText(indexPath, JsonConvert.SerializeObject(rawIndexEntries, ExportJsonSettings));
            exportedFiles++;
            Console.WriteLine(
                $"  [CUE4Parse] Exported raw DataTable index -> datatables_raw_index.json ({indexedDataTables} tables, {indexedDataTableRowKeys} NameMap row keys)");
            Console.WriteLine(
                $"  [CUE4Parse] Dump finished â€” Exported: {exportedFiles} JSON files ({exportedLocresStrings} locres strings), Skipped/Failed: {failed}");
            if (!hasUsmap)
            {
                Console.WriteLine(
                    $"  [CUE4Parse] Note: {distinctDataTables.Length} TLJsonDataTable assets still need a build 1.493.12.11086 .usmap at '{usmapPath}' for typed RowStruct property values.");
            }
        }

        // 3b. Targeted .usmap combat/skill/tutorial DataTable dump (--dump-combat-usmap).
        if (dumpCombatUsmap && hasUsmap)
        {
            string usmapOutDir = Path.Combine(outputDumpDir, "UsmapExports");
            Directory.CreateDirectory(usmapOutDir);
            List<GameFile> combatTables = uniqueDataTables
                .Where(f =>
                {
                    string n = Path.GetFileNameWithoutExtension(f.Path);
                    return n.Contains("Skill", StringComparison.OrdinalIgnoreCase) ||
                           n.Contains("Effect", StringComparison.OrdinalIgnoreCase) ||
                           n.Contains("Tutorial", StringComparison.OrdinalIgnoreCase) ||
                           n.Contains("Combo", StringComparison.OrdinalIgnoreCase);
                })
                .ToList();

            Console.WriteLine($"  [CUE4Parse] Dumping {combatTables.Count} Skill/Effect/Tutorial DataTables with .usmap -> {usmapOutDir}...");
            int dumpedTables = 0;
            int totalRows = 0;
            foreach (GameFile dtFile in combatTables)
            {
                try
                {
                    if (!provider.TryLoadPackage(dtFile, out IPackage? pkg) || pkg is null)
                    {
                        continue;
                    }

                    UObject[] exports = pkg.GetExports().ToArray();
                    int rowCount = exports.OfType<UDataTable>().Sum(dt => dt.RowMap.Count);
                    if (rowCount > 0)
                    {
                        string cleanRel = dtFile.Path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                        string targetPath = Path.ChangeExtension(Path.Combine(usmapOutDir, cleanRel), ".json");
                        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                        File.WriteAllText(targetPath, JsonConvert.SerializeObject(exports, ExportJsonSettings));
                        dumpedTables++;
                        totalRows += rowCount;
                        Console.WriteLine($"    [UsmapDT] {Path.GetFileNameWithoutExtension(dtFile.Path)}: {rowCount} rows");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"    [UsmapDT] {Path.GetFileNameWithoutExtension(dtFile.Path)} failed: {ex.GetType().Name}: {ex.Message}");
                }
            }

            Console.WriteLine($"  [CUE4Parse] Combat .usmap dump complete: {dumpedTables}/{combatTables.Count} DataTables with typed rows ({totalRows} total rows).");
        }

        // 4. Probe/extract tutorial zone (.umap) floor collision/actor elevation nodes when .usmap is loaded.
        if (extractZoneFloorNav && hasUsmap && worldCandidates.Count > 0)
        {
            ProbeTutorialMapGeometry(provider, worldCandidates, zoneFloorNavOutputPath);
        }

        return new PakInspectResult(
            Mounted: provider.MountedVfs.Count > 0,
            TotalFiles: totalFiles,
            EncryptedGuidsMissingKey: missingKeys,
            CandidateDataTableFiles: distinctDataTables.Length,
            CandidateStringTableFiles: distinctStringTables.Length,
            CandidateLocresFiles: distinctLocres.Length,
            CandidateWorldMapFiles: distinctMaps.Length,
            ExportedJsonFiles: exportedFiles,
            ExportedLocresStrings: exportedLocresStrings,
            IndexedDataTables: indexedDataTables,
            IndexedDataTableRowKeys: indexedDataTableRowKeys,
            FailedFiles: failed,
            HasUsmap: hasUsmap,
            SampleFailure: sampleFailure);
    }

    private static void ProbeTutorialMapGeometry(
        DefaultFileProvider provider,
        List<GameFile> worldCandidates,
        string? zoneFloorNavOutputPath)
    {
        List<GameFile> tutorialMaps = worldCandidates
            .Where(f => f.Path.Contains("Tutorial", StringComparison.OrdinalIgnoreCase) ||
                        f.Path.Contains("TalkingIsland", StringComparison.OrdinalIgnoreCase) ||
                        f.Path.Contains("FI_", StringComparison.OrdinalIgnoreCase) ||
                        f.Path.Contains("20212", StringComparison.OrdinalIgnoreCase) ||
                        f.Path.Contains("20202", StringComparison.OrdinalIgnoreCase))
            .GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Take(25)
            .ToList();

        Console.WriteLine($"  [CUE4Parse] Probing {tutorialMaps.Count} tutorial/TalkingIsland .umap assets with .usmap...");
        int loadedMaps = 0;
        int extractedFloorNodes = 0;
        foreach (GameFile mapFile in tutorialMaps)
        {
            try
            {
                if (!provider.TryLoadPackage(mapFile, out IPackage? pkg) || pkg is null)
                {
                    continue;
                }

                UObject[] exports = pkg.GetExports().ToArray();
                loadedMaps++;
                int locationCount = 0;
                foreach (UObject obj in exports)
                {
                    string typeName = obj.ExportType ?? string.Empty;
                    if (typeName.Contains("Nav", StringComparison.OrdinalIgnoreCase) ||
                        typeName.Contains("StaticMeshComponent", StringComparison.OrdinalIgnoreCase) ||
                        typeName.Contains("Landscape", StringComparison.OrdinalIgnoreCase) ||
                        typeName.Contains("BoxComponent", StringComparison.OrdinalIgnoreCase))
                    {
                        locationCount++;
                    }
                }

                extractedFloorNodes += locationCount;
                if (locationCount > 0)
                {
                    Console.WriteLine($"    [Map] {mapFile.Path} -> {exports.Length} exports ({locationCount} geometry/nav components)");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"    [Map] {mapFile.Path} -> failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        Console.WriteLine($"  [CUE4Parse] Map geometry probe complete: loaded {loadedMaps}/{tutorialMaps.Count} .umap packages ({extractedFloorNodes} geometry/nav components, output={zoneFloorNavOutputPath ?? "none"}).");
    }

    private static string ResolveRowStructName(UObject[] exports)
    {
        if (exports.Length == 0)
        {
            return string.Empty;
        }

        string? serialized = JsonConvert.SerializeObject(exports[0]);
        if (string.IsNullOrWhiteSpace(serialized))
        {
            return string.Empty;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(serialized);
            if (doc.RootElement.TryGetProperty("Properties", out JsonElement props) &&
                props.TryGetProperty("RowStruct", out JsonElement rowStructEl) &&
                rowStructEl.TryGetProperty("ObjectName", out JsonElement objName))
            {
                return objName.GetString() ?? string.Empty;
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return string.Empty;
    }

    private static string[] ExtractCandidateRowKeys(string[] nameMap, string rowStruct)
    {
        List<string> keys = [];
        foreach (string entry in nameMap)
        {
            if (entry.Length < 3 ||
                entry.StartsWith('/') ||
                MetadataNamesToIgnore.Contains(entry) ||
                rowStruct.Contains(entry, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            keys.Add(entry);
        }

        return keys.ToArray();
    }

    private static FAesKey? TryParseAesKey(string aesKeyHex)
    {
        if (string.IsNullOrWhiteSpace(aesKeyHex))
        {
            return null;
        }

        string trimmed = aesKeyHex.Trim();
        if (!trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "0x" + trimmed;
        }

        return trimmed.Length == 66 ? new FAesKey(trimmed) : null;
    }

    private static bool IsEnglishOrNeutralStringTable(GameFile file)
    {
        string p = file.Path;
        if (!p.Contains("/Localization/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return p.Contains("/en/", StringComparison.OrdinalIgnoreCase) ||
               p.Contains("/en-US/", StringComparison.OrdinalIgnoreCase) ||
               p.Contains("/en_US/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStringTableCandidate(string path) =>
        path.Contains("StringTable", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("/Localization/", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileNameWithoutExtension(path).StartsWith("ST_", StringComparison.OrdinalIgnoreCase);

    private static bool IsDataTableCandidate(string path)
    {
        string fileName = Path.GetFileNameWithoutExtension(path);
        return path.Contains("/DataTable/", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("/DataTables/", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("/Table/", StringComparison.OrdinalIgnoreCase) ||
               fileName.StartsWith("DT_", StringComparison.OrdinalIgnoreCase);
    }
}

