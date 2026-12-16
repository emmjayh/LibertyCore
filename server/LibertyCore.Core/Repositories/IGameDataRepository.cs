using System.Collections.Frozen;

namespace LibertyCore.Shared.Persistence;

/// <summary>
/// Parsed FModel <c>ClientXml/SkillSet</c> combo metadata extracted from <c>skill_templates.raw_properties_json</c>.
/// </summary>
public sealed record SkillSetComboMetadata(
    int ComplexGuid,
    uint WireSkillHash,
    int DefenseComplexGuid,
    string WeaponType,
    bool IsBasicAttack,
    IReadOnlyList<string> ComboSkillIds);

/// <summary>
/// Opening tutorial step metadata loaded from <c>TLTutorial.json</c> and linked to its
/// <c>TLTutorialConditionObject</c> Blueprint in <c>Content/TutorialCondition/*.json</c>.
/// </summary>
public sealed record TutorialStepDefinition(
    string RowName,
    string ConditionBlueprintAsset,
    string ConditionBlueprintName,
    int DelayMs,
    string WidgetKey,
    string TutorialActiveType,
    int ConditionEventCount);

/// <summary>
/// Single 3D patrol waypoint extracted from retail <c>0x12347A53</c> / <c>0x12347A78</c> / <c>0x12347A7B</c> captures.
/// </summary>
public readonly record struct NpcPatrolWaypoint(float X, float Y, float Z);

/// <summary>
/// Full retail NPC spawn &amp; patrol definition loaded from <c>tools/data/world_npcs.json</c>.
/// </summary>
public sealed record NpcSpawnDefinition(
    ulong EntityId,
    int NpcTemplateId,
    int ZoneId,
    float X,
    float Y,
    float Z,
    uint Yaw,
    int MaxHp,
    int Level,
    bool IsHostile,
    float WalkSpeed,
    float RunSpeed,
    IReadOnlyList<NpcPatrolWaypoint> PatrolWaypoints);

public sealed record ShopTemplateRecord(int ShopId, string NameKey, string SourceTable, string ShopType, string CurrencyItem, int Price);
public sealed record LootTemplateRecord(int LootId, string NameKey, string SourceTable, string ItemKey, int MinQuantity, int MaxQuantity, float DropRate);
public sealed record MorphTemplateRecord(int MorphId, string NameKey, string DisplayName, string MorphType, float MoveSpeed);
public sealed record ZoneTemplateRecord(int ZoneId, string NameKey, string DisplayName, string ZoneType, float PosX, float PosY, float PosZ, int Yaw, bool IsSafePoint);
public sealed record WorldObjectRecord(ulong ObjectId, string GuidHex, string Category, string SourceTable);
public sealed record AbnormalTemplateRecord(
    int AbnormalId,
    string NameKey,
    string GoodOrBad,
    bool IsDebuff,
    int StackCap,
    int Priority,
    bool DisablesMove,
    bool DisablesAttack,
    bool DisablesDefense,
    string ModifyGroup = "",
    bool DisablesMoveSkill = false,
    bool DisablesRotation = false,
    bool DisablesJump = false,
    bool DisablesEquip = false,
    bool DisablesItem = false,
    bool Stealth = false,
    bool PreventsTargeting = false)
{
    /// <summary>True when the abnormal's <c>EModifyGroup</c> or name marks hard crowd control.</summary>
    public bool IsHardCrowdControl =>
        ModifyGroup is "kStun" or "kBind" or "kSleep" or "kPetrification" or "kSilence" or "kBlind" or "kCollide" or "kFear"
        || DisablesMove || DisablesAttack;
}
public sealed record CraftRecipeRecord(int CraftId, string NameKey, string CraftType, string ResultItem, int MaxCount, float CriticalRate, float FailureRate);
public sealed record AchievementTemplateRecord(int AchievementId, string GuidHex, string AchievementType, string RewardKey, int GoalPoint, bool IsHidden);
public sealed record TeleportTemplateRecord(int TeleportId, string NameKey, int MapId, float PosX, float PosY, float PosZ);
public sealed record LevelProgressionRecord(int Level, long ExpThreshold, int StatPoints, int SkillTraitPoints, int MaxContracts, int MaxItemContracts, int HpMax = 0, int CostMax = 0, int AttackRating = 0);
public sealed record SocialTemplateRecord(int SocialId, string NameKey, string Kind, string SubType, int DurationMs, int MaxMembers);

/// <summary>Granted item of a Solisium Noticeboard / Special Shop product (<c>0x1234677B #2.4</c>).</summary>
public sealed record NoticeboardProductItem(uint ItemId, uint Count);

/// <summary>Price/requirement row of a Noticeboard product (<c>0x1234677B #2.11</c>); semantics partly unverified.</summary>
public sealed record NoticeboardProductPrice(uint Kind, ulong Value, uint Flag, ulong CurrencyGuid);

/// <summary>Per-reset purchase stock of a Noticeboard product (<c>0x1234677B #2.14</c>).</summary>
public sealed record NoticeboardProductStock(uint Kind, uint CounterFlag, uint Remaining, uint Maximum, bool HasReset, uint ResetType, long NextResetUnix);

/// <summary>
/// Solisium Noticeboard / Special Shop catalog entry decoded from <c>captures/chatnoticeboard.pcapng [2370]</c>
/// into <c>tools/data/noticeboard_products.json</c> by <c>tools/noticeboard.py</c>.
/// </summary>
public sealed record NoticeboardProductRecord(
    uint ProductId,
    IReadOnlyList<NoticeboardProductItem> Items,
    long Time8Unix,
    long Time9Unix,
    long Time10Unix,
    IReadOnlyList<NoticeboardProductPrice> Prices,
    (uint Kind, ulong Value)? Limit,
    (ulong CurrencyGuid, ulong Amount)? Cost,
    NoticeboardProductStock? Stock);

/// <summary>
/// Snapshot of all static reference tables loaded from embedded <c>tools/data/*.json</c> resources on World startup.
/// </summary>
public sealed record WorldTemplateCatalog(
    IReadOnlyDictionary<int, SkillTemplateEntity> Skills,
    IReadOnlyDictionary<int, ItemTemplateEntity> Items,
    IReadOnlyDictionary<int, NpcTemplateEntity> Npcs,
    IReadOnlyList<StaticNpcSpawnEntity> StaticNpcSpawns,
    IReadOnlyDictionary<int, QuestTemplateEntity> Quests,
    IReadOnlyList<ZoneSafePointEntity> SafePoints,
    int LocalizationStringCount,
    bool LoadedFromPostgres,
    IReadOnlyDictionary<uint, SkillSetComboMetadata>? SkillSetCombos = null,
    IReadOnlyDictionary<int, SkillEffectEntity>? SkillEffects = null,
    IReadOnlyList<SkillSetEntity>? SkillSets = null,
    IReadOnlyDictionary<string, TutorialStepDefinition>? TutorialSteps = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? TutorialConditionBlueprints = null,
    FrozenDictionary<ulong, NpcSpawnDefinition>? NpcSpawnsByEntity = null,
    FrozenDictionary<int, ShopTemplateRecord>? Shops = null,
    FrozenDictionary<int, LootTemplateRecord>? Loot = null,
    FrozenDictionary<int, MorphTemplateRecord>? Morphs = null,
    FrozenDictionary<int, ZoneTemplateRecord>? Zones = null,
    FrozenDictionary<ulong, WorldObjectRecord>? WorldObjects = null,
    FrozenDictionary<int, AbnormalTemplateRecord>? Abnormals = null,
    FrozenDictionary<int, CraftRecipeRecord>? Crafts = null,
    FrozenDictionary<int, AchievementTemplateRecord>? Achievements = null,
    FrozenDictionary<int, TeleportTemplateRecord>? Teleports = null,
    FrozenDictionary<int, LevelProgressionRecord>? Levels = null,
    FrozenDictionary<int, SocialTemplateRecord>? Social = null,
    IReadOnlyList<NoticeboardProductRecord>? NoticeboardProducts = null,
    FrozenDictionary<string, AbnormalTemplateRecord>? AbnormalsByName = null,
    IReadOnlyDictionary<uint, int>? SkillHashAliases = null);

/// <summary>
/// Read-only static game-data lookup service backed by embedded <c>tools/data/*.json</c> catalogs with verified fallback defaults.
/// </summary>
public interface IGameDataRepository
{
    WorldTemplateCatalog? CachedCatalog { get; }

    FrozenDictionary<int, ShopTemplateRecord> Shops => CachedCatalog?.Shops ?? FrozenDictionary<int, ShopTemplateRecord>.Empty;

    FrozenDictionary<int, LootTemplateRecord> Loot => CachedCatalog?.Loot ?? FrozenDictionary<int, LootTemplateRecord>.Empty;

    FrozenDictionary<int, MorphTemplateRecord> Morphs => CachedCatalog?.Morphs ?? FrozenDictionary<int, MorphTemplateRecord>.Empty;

    FrozenDictionary<int, ZoneTemplateRecord> Zones => CachedCatalog?.Zones ?? FrozenDictionary<int, ZoneTemplateRecord>.Empty;

    FrozenDictionary<ulong, WorldObjectRecord> WorldObjects => CachedCatalog?.WorldObjects ?? FrozenDictionary<ulong, WorldObjectRecord>.Empty;

    FrozenDictionary<int, AbnormalTemplateRecord> Abnormals => CachedCatalog?.Abnormals ?? FrozenDictionary<int, AbnormalTemplateRecord>.Empty;

    FrozenDictionary<string, AbnormalTemplateRecord> AbnormalsByName =>
        CachedCatalog?.AbnormalsByName ?? FrozenDictionary<string, AbnormalTemplateRecord>.Empty;

    /// <summary>Resolves a <c>TLEffectProperty.Abnormal</c> row name (e.g. <c>abn_WP_SW2_Stun</c>) to its template record.</summary>
    AbnormalTemplateRecord? ResolveAbnormalByName(string? nameKey) =>
        !string.IsNullOrWhiteSpace(nameKey) && AbnormalsByName.TryGetValue(nameKey, out AbnormalTemplateRecord? found) ? found : null;

    FrozenDictionary<int, CraftRecipeRecord> Crafts => CachedCatalog?.Crafts ?? FrozenDictionary<int, CraftRecipeRecord>.Empty;

    FrozenDictionary<int, AchievementTemplateRecord> Achievements => CachedCatalog?.Achievements ?? FrozenDictionary<int, AchievementTemplateRecord>.Empty;

    FrozenDictionary<int, TeleportTemplateRecord> Teleports => CachedCatalog?.Teleports ?? FrozenDictionary<int, TeleportTemplateRecord>.Empty;

    FrozenDictionary<int, LevelProgressionRecord> Levels => CachedCatalog?.Levels ?? FrozenDictionary<int, LevelProgressionRecord>.Empty;

    FrozenDictionary<int, SocialTemplateRecord> Social => CachedCatalog?.Social ?? FrozenDictionary<int, SocialTemplateRecord>.Empty;

    /// <summary>Noticeboard products in retail display order (<c>0x1234677B #2</c>).</summary>
    IReadOnlyList<NoticeboardProductRecord> NoticeboardProducts => CachedCatalog?.NoticeboardProducts ?? [];

    Stream? OpenNavGridStream() => null;

    Task<WorldTemplateCatalog> LoadWorldCatalogAsync(CancellationToken cancellationToken);

    Task<WorldTemplateCatalog> ReloadWorldCatalogAsync(CancellationToken cancellationToken) =>
        LoadWorldCatalogAsync(cancellationToken);

    Task<ZoneSafePointEntity> GetDefaultSafePointAsync(int zoneId, CancellationToken cancellationToken);

    Task<ItemTemplateEntity?> GetItemTemplateAsync(int itemId, CancellationToken cancellationToken);

    Task<IReadOnlyList<StarterLoadoutSeed.EquipmentSeed>> GetStarterEquipmentAsync(CancellationToken cancellationToken);

    Task<SkillTemplateEntity?> GetSkillTemplateAsync(int skillId, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<int, SkillTemplateEntity>> GetSkillTemplatesByIdsAsync(
        IEnumerable<int> skillIds,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<StarterLoadoutSeed.SkillSeed>> GetStarterSkillsAsync(CancellationToken cancellationToken);

    Task<float> GetDefaultMoveSpeedAsync(CancellationToken cancellationToken);

    Task<QuestTemplateEntity?> GetQuestTemplateAsync(int questId, CancellationToken cancellationToken);

    Task<NpcTemplateEntity?> GetNpcTemplateAsync(int npcId, CancellationToken cancellationToken);

    Task<IReadOnlyList<StaticNpcSpawnEntity>> GetStaticNpcSpawnsByZoneAsync(int zoneId, CancellationToken cancellationToken);

    Task<string?> GetLocalizationAsync(string stringKey, CancellationToken cancellationToken);
}
