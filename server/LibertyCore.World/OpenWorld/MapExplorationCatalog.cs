using System.Collections.Frozen;
using System.Reflection;
using System.Text.Json;

namespace LibertyCore.World.OpenWorld;

public sealed record TerritoryFogRegion(
    int Uid,
    string Key,
    string NameKey,
    int[] FogIds,
    string WorldType);

public sealed class MapExplorationCatalog
{
    private static readonly Lazy<MapExplorationCatalog> InstanceLazy = new(LoadEmbedded);
    public static MapExplorationCatalog Instance => InstanceLazy.Value;

    public int SolisiumMapId { get; }
    public uint SolisiumWireMapId { get; }
    public int WaypointCount { get; }
    public int MapIconTotal { get; }
    public int MinimapIconCount { get; }
    public FrozenDictionary<int, TerritoryFogRegion> RegionsByUid { get; }
    public FrozenDictionary<string, TerritoryFogRegion> RegionsByKey { get; }

    private MapExplorationCatalog(
        int solisiumMapId,
        uint solisiumWireMapId,
        int waypointCount,
        int mapIconTotal,
        int minimapIconCount,
        FrozenDictionary<int, TerritoryFogRegion> regionsByUid,
        FrozenDictionary<string, TerritoryFogRegion> regionsByKey)
    {
        SolisiumMapId = solisiumMapId;
        SolisiumWireMapId = solisiumWireMapId;
        WaypointCount = waypointCount;
        MapIconTotal = mapIconTotal;
        MinimapIconCount = minimapIconCount;
        RegionsByUid = regionsByUid;
        RegionsByKey = regionsByKey;
    }

    /// <summary>
    /// Builds the 128-byte (1024-bit) <c>ZonePlayerLoadResponse.#85</c> exploration bitfield
    /// where bit <c>uid - 1</c> reveals the corresponding <c>TLTerritoryFog</c> region, its minimap icons,
    /// and its blue Waypoint Teleporter on the World Map (M).
    /// </summary>
    public byte[] BuildExplorationBitfield(IEnumerable<int>? discoveredUids = null)
    {
        byte[] bits = new byte[128];
        // Baseline verified from captures/kastleton.pcapng [3] & captures/talandre.pcapng [3] (88 explored regions)
        byte[] retailBaseline = Convert.FromHexString("CE4103A7606E750087D1FFFFF0FD0800EA8780C280FE0280C000000010");
        retailBaseline.CopyTo(bits, 0);

        // Reveal all explorable Solisium & Talandre open-world regions from TLTerritoryFog.json
        // (Bases, Fields, Open Dungeons, Castle, Portal Areas, Ruins, Guild/Magic Portal, TreHeim, Islands)
        // while excluding unused/instanced fog entries.
        foreach (TerritoryFogRegion region in RegionsByUid.Values)
        {
            if (IsExplorableOpenWorldRegion(region.Key))
            {
                SetFogBit(bits, region.Uid);
            }
        }

        if (discoveredUids is not null)
        {
            foreach (int uid in discoveredUids)
            {
                SetFogBit(bits, uid);
            }
        }

        return bits;
    }

    public static bool IsExplorableOpenWorldRegion(string key) =>
        key.StartsWith("Open_Base_", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("Open_Field_", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("Open_Dungeon_", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("Open_Castle", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("Open_PortalArea", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("Open_Ruin", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("Open_Guild", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("Open_MagicPortal", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("Open_TreHeim", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("Open_T_", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("Open_NI_", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("Open_IN_", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("Oepn_", StringComparison.OrdinalIgnoreCase);

    public bool TryFindRegionForTeleportKey(string? teleportNameKey, out TerritoryFogRegion? region)
    {
        region = null;
        if (string.IsNullOrWhiteSpace(teleportNameKey))
        {
            return false;
        }

        if (RegionsByKey.TryGetValue(teleportNameKey, out region))
        {
            return true;
        }

        // Map common teleport name prefixes/names to their TLTerritoryFog key (e.g. CastlerTown -> Open_Base_GD_B01, HerbaVillage -> Open_Base_L04_B01).
        if (teleportNameKey.Contains("Castler", StringComparison.OrdinalIgnoreCase) &&
            RegionsByKey.TryGetValue("Open_Base_GD_B01", out region))
        {
            return true;
        }

        if (teleportNameKey.Contains("Herba", StringComparison.OrdinalIgnoreCase) &&
            RegionsByKey.TryGetValue("Open_Base_L04_B01", out region))
        {
            return true;
        }

        if (teleportNameKey.Contains("GoldenRye", StringComparison.OrdinalIgnoreCase) &&
            RegionsByKey.TryGetValue("Open_Field_GD_A06", out region))
        {
            return true;
        }

        foreach (TerritoryFogRegion candidate in RegionsByUid.Values)
        {
            if (!string.IsNullOrEmpty(candidate.NameKey) &&
                candidate.NameKey.Contains(teleportNameKey, StringComparison.OrdinalIgnoreCase))
            {
                region = candidate;
                return true;
            }
        }

        return false;
    }

    public static void SetFogBit(byte[] bitfield, int uid)
    {
        int bitIndex = uid - 1;
        if (bitIndex >= 0 && (bitIndex >> 3) < bitfield.Length)
        {
            bitfield[bitIndex >> 3] |= (byte)(1 << (bitIndex & 7));
        }
    }

    public static bool IsFogBitSet(ReadOnlySpan<byte> bitfield, int uid)
    {
        int bitIndex = uid - 1;
        return bitIndex >= 0 && (bitIndex >> 3) < bitfield.Length &&
               ((bitfield[bitIndex >> 3] >> (bitIndex & 7)) & 1) != 0;
    }

    private static MapExplorationCatalog LoadEmbedded()
    {
        Assembly asm = typeof(MapExplorationCatalog).Assembly;
        using Stream? stream = asm.GetManifestResourceStream("LibertyCore.Data.map_exploration.json");
        if (stream is null)
        {
            return new MapExplorationCatalog(
                10000,
                20000u,
                0,
                0,
                0,
                FrozenDictionary<int, TerritoryFogRegion>.Empty,
                FrozenDictionary<string, TerritoryFogRegion>.Empty);
        }

        using JsonDocument doc = JsonDocument.Parse(stream);
        JsonElement root = doc.RootElement;
        int solisiumMapId = root.TryGetProperty("solisium_map_id", out JsonElement sm) ? sm.GetInt32() : 10000;
        uint solisiumWireMapId = root.TryGetProperty("solisium_wire_map_id", out JsonElement swm) ? swm.GetUInt32() : 20000u;
        int wpCount = root.TryGetProperty("waypoint_count", out JsonElement wc) ? wc.GetInt32() : 0;
        int iconTotal = root.TryGetProperty("map_icon_total", out JsonElement it) ? it.GetInt32() : 0;
        int mmIconCount = root.TryGetProperty("minimap_icon_count", out JsonElement mc) ? mc.GetInt32() : 0;

        var byUid = new Dictionary<int, TerritoryFogRegion>();
        var byKey = new Dictionary<string, TerritoryFogRegion>(StringComparer.OrdinalIgnoreCase);

        if (root.TryGetProperty("records", out JsonElement records) && records.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement row in records.EnumerateArray())
            {
                int uid = row.TryGetProperty("uid", out JsonElement u) ? u.GetInt32() : 0;
                string key = row.TryGetProperty("key", out JsonElement k) ? (k.GetString() ?? string.Empty) : string.Empty;
                if (uid <= 0 || string.IsNullOrEmpty(key))
                {
                    continue;
                }

                string nameKey = row.TryGetProperty("name_key", out JsonElement nk) ? (nk.GetString() ?? string.Empty) : string.Empty;
                string worldType = row.TryGetProperty("world_type", out JsonElement wt) ? (wt.GetString() ?? string.Empty) : string.Empty;
                List<int> fogIds = [];
                if (row.TryGetProperty("fog_ids", out JsonElement fi) && fi.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement f in fi.EnumerateArray())
                    {
                        if (f.TryGetInt32(out int fv))
                        {
                            fogIds.Add(fv);
                        }
                    }
                }

                var region = new TerritoryFogRegion(uid, key, nameKey, [.. fogIds], worldType);
                byUid[uid] = region;
                byKey[key] = region;
            }
        }

        return new MapExplorationCatalog(
            solisiumMapId,
            solisiumWireMapId,
            wpCount,
            iconTotal,
            mmIconCount,
            byUid.ToFrozenDictionary(),
            byKey.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase));
    }
}
