namespace LibertyCore.World.Configuration;

/// <summary>
/// Configuration settings for the fixed-timestep world simulation and multi-port TCP listeners.
/// </summary>
public sealed class WorldOptions
{
    public const string SectionName = "World";

    public int TickRateHz { get; set; } = 20;

    public float AoiCellSize { get; set; } = 50f;

    public string BindAddress { get; set; } = "127.0.0.1";

    /// <summary>
    /// Primary upstream TCP port for Tutorial / Unified Zone traffic proxied from PacketLogger (:11000 / :22000).
    /// </summary>
    public int TutorialListenPort { get; set; } = 11100;

    /// <summary>
    /// Secondary upstream TCP port for Open World / Lobby RTT traffic proxied from PacketLogger (:11003).
    /// </summary>
    public int OpenWorldListenPort { get; set; } = 11103;

    /// <summary>
    /// Optional direct client ports (e.g., 11000, 11003) when running without PacketLogger.
    /// Defaults to empty so PacketLogger captures 11000 -> 11100 and 11003 -> 11103 unshadowed.
    /// </summary>
    public int[] DirectClientPorts { get; set; } = [];

    public int MaxPacketPayloadBytes { get; set; } = 262144;

    public int ReadBufferSize { get; set; } = 4096;

    /// <summary>Default tutorial zone ID (resolved against tools/data/zones.json).</summary>
    public int TutorialZoneId { get; set; } = 20202;

    /// <summary>Default open-world zone ID (resolved against tools/data/zones.json).</summary>
    // Kastleton (zone 20000) is the real open world after the tutorial; 20212 is Whispering Island.
    public int OpenWorldZoneId { get; set; } = 20000;

    /// <summary>Default world server ID and code seeded into PostgreSQL world_servers.</summary>
    public int DefaultWorldId { get; set; } = 10858;

    public int DefaultWorldCode { get; set; } = 84;

    /// <summary>Default starting character vitals when creating a new character.</summary>
    public int DefaultMaxHp { get; set; } = 5562;

    public int DefaultMaxMp { get; set; } = 3000;

    /// <summary>Default player move speed (cm/s) when not overridden by catalog/morph.</summary>
    public float DefaultMoveSpeed { get; set; } = 600.0f;

    /// <summary>Default NPC aggro radius (cm) when not specified in npcs.json.</summary>
    public float DefaultNpcAggroRangeCm { get; set; } = 1200.0f;
}
