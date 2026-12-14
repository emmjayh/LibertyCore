using System.Text.Json;
using LibertyCore.ProbeCore;

string repoRoot = ProbeEnvironment.ResolveRepoRoot();
string paksPath = ProbeEnvironment.GetArgValue(args, "--paks") ?? ProbeEnvironment.DefaultClientPaksPath;
string aesKey = ProbeEnvironment.GetArgValue(args, "--aes") ?? ProbeEnvironment.DefaultClientAesKey;
string usmapPath = ProbeEnvironment.ResolveUsmapPath(repoRoot, ProbeEnvironment.GetArgValue(args, "--usmap"));
string exportsDir = ProbeEnvironment.GetArgValue(args, "--exports")
    ?? Path.Combine(repoRoot, "data", "client_dump", "Exports");
string outDir = Path.Combine(repoRoot, "data", "probe_out", "assets");
bool skipPaks = args.Contains("--no-paks", StringComparer.OrdinalIgnoreCase);
string? listPathsFilter = ProbeEnvironment.GetArgValue(args, "--list-paths");

Directory.CreateDirectory(outDir);

Console.WriteLine("LibertyCore.AssetProbe — Full Gameplay DataTable & ClientXml Extractor");
Console.WriteLine($"  PaksPath   : {paksPath} (exists={Directory.Exists(paksPath)})");
Console.WriteLine($"  UsmapPath  : {usmapPath} (exists={File.Exists(usmapPath)})");
Console.WriteLine($"  ExportsDir : {exportsDir} (exists={Directory.Exists(exportsDir)})");
Console.WriteLine($"  OutputDir  : {outDir}");

string? dumpPackageFilter = ProbeEnvironment.GetArgValue(args, "--dump-package");
if (!string.IsNullOrWhiteSpace(dumpPackageFilter) && Directory.Exists(paksPath))
{
    string dumpOut = ProbeEnvironment.GetArgValue(args, "--dump-out")
        ?? Path.Combine(outDir, "package_dump.json");
    int dumpLimit = int.TryParse(ProbeEnvironment.GetArgValue(args, "--dump-limit"), out int parsedDumpLimit)
        ? parsedDumpLimit
        : 3;
    LevelPlacementProbe.DumpPackages(paksPath, aesKey, usmapPath, dumpPackageFilter, dumpLimit, dumpOut);
    return 0;
}

string? levelActorsFilter = ProbeEnvironment.GetArgValue(args, "--level-actors");
if (!string.IsNullOrWhiteSpace(levelActorsFilter) && Directory.Exists(paksPath))
{
    string levelOut = ProbeEnvironment.GetArgValue(args, "--level-out")
        ?? Path.Combine(outDir, "world", "level_actor_survey.json");
    int levelLimit = int.TryParse(ProbeEnvironment.GetArgValue(args, "--level-limit"), out int parsedLevelLimit)
        ? parsedLevelLimit
        : 50;
    LevelPlacementProbe.Survey(paksPath, aesKey, usmapPath, levelActorsFilter, levelLimit, levelOut);
    return 0;
}

string? dumpPathsTo = ProbeEnvironment.GetArgValue(args, "--dump-paths");
if (!string.IsNullOrWhiteSpace(dumpPathsTo) && Directory.Exists(paksPath))
{
    string resolved = Path.IsPathRooted(dumpPathsTo) ? dumpPathsTo : Path.GetFullPath(Path.Combine(repoRoot, dumpPathsTo));
    Cue4ParsePakExtractor.ExportPackagePathManifest(paksPath, aesKey, resolved);
    return 0;
}

if (!string.IsNullOrWhiteSpace(listPathsFilter) && Directory.Exists(paksPath))
{
    int listLimit = int.TryParse(ProbeEnvironment.GetArgValue(args, "--list-limit"), out int parsedLimit) ? parsedLimit : 200;
    IReadOnlyList<string> matches = Cue4ParsePakExtractor.ListPackagePaths(paksPath, aesKey, listPathsFilter, listLimit);
    Console.WriteLine($"  Package paths containing '{listPathsFilter}': {matches.Count}");
    foreach (string match in matches)
    {
        Console.WriteLine($"    {match}");
    }

    return 0;
}

Cue4ParsePakExtractor.GameplayDumpSummary? pakSummary = null;
if (!skipPaks && Directory.Exists(paksPath))
{
    pakSummary = Cue4ParsePakExtractor.DumpAllGameplayAssets(paksPath, aesKey, usmapPath, outDir);
    if (pakSummary.Tables.Count > 0)
    {
        Console.WriteLine("  Top exported gameplay tables:");
        foreach ((string rel, int rows) in pakSummary.Tables.OrderByDescending(x => x.RowCount).Take(25))
        {
            Console.WriteLine($"    {rel,-78} {rows,7:N0} rows");
        }
    }
}

string[] probedJsons = Directory.GetFiles(outDir, "*.json", SearchOption.AllDirectories)
    .Where(f => !Path.GetFileName(f).Equals("asset_manifest.json", StringComparison.OrdinalIgnoreCase))
    .ToArray();
string[] fallbackExports = Directory.Exists(exportsDir)
    ? Directory.GetFiles(exportsDir, "*.json", SearchOption.AllDirectories)
    : [];

var manifest = new
{
    probe = "AssetProbe",
    schema_version = 1,
    paks_path = paksPath,
    paks_found = Directory.Exists(paksPath),
    usmap_path = usmapPath,
    usmap_exists = File.Exists(usmapPath),
    output_dir = outDir,
    exports_dir = exportsDir,
    counts = new
    {
        probed_data_tables = pakSummary?.ExportedDataTables ?? probedJsons.Length,
        probed_total_rows = pakSummary?.ExportedTotalRows ?? 0,
        probed_client_xmls = pakSummary?.ExportedClientXmls ?? 0,
        fallback_export_jsons = fallbackExports.Length
    },
    tables = pakSummary?.Tables.OrderBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase)
        .Select(t => new { path = t.RelativePath, rows = t.RowCount })
        .ToArray() ?? []
};

string manifestPath = Path.Combine(outDir, "asset_manifest.json");
await File.WriteAllTextAsync(
    manifestPath,
    JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }) + "\n");

Console.WriteLine($"  Wrote asset manifest -> {manifestPath}");
return 0;
