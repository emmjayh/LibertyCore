using LibertyCore.Shared.Persistence;

namespace LibertyCore.World.Tests;

internal sealed class InMemoryCharacterRepository : ICharacterRepository
{
    public CharacterEntity Character { get; } = new()
    {
        CharacterId = 45519275L,
        CharacterGuid = 674757165567686427L,
        AccountId = "test-account",
        WorldId = 10858,
        WorldCode = 84,
        SlotIndex = 0,
        Name = "Vaelor",
        BodyType = 2,
        AppearanceBlob = new byte[200],
        Level = 1,
        ZoneId = 20202,
        PosX = -856133.625f,
        PosY = 630478.1875f,
        PosZ = -51117.01171875f,
        CurrentHp = 5562,
        MaxHp = 5562,
        CurrentMp = 450,
        MaxMp = 450
    };

    public List<(int ZoneId, float X, float Y, float Z)> SavedPositions { get; } = [];

    public Task<AccountEntity> UpsertAccountAsync(string accountId, Guid accountGuid, string username, string? steamId, string authProvider, string? sessionToken, DateTimeOffset? sessionExpiresAt, CancellationToken cancellationToken)
        => Task.FromResult(new AccountEntity { AccountId = accountId, AccountGuid = accountGuid, Username = username });

    public Task<IReadOnlyList<WorldServerEntity>> ListWorldServersAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<WorldServerEntity>>([]);

    public Task<IReadOnlyList<CharacterEntity>> ListCharactersAsync(string accountId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<CharacterEntity>>([Character]);

    public Task<bool> IsNameAvailableAsync(int worldCode, string characterName, CancellationToken cancellationToken)
        => Task.FromResult(!string.Equals(characterName, Character.Name, StringComparison.OrdinalIgnoreCase));

    public Task<CharacterEntity> CreateCharacterAsync(string accountId, int worldId, int worldCode, string characterName, int bodyType, byte[] appearanceBlob, CancellationToken cancellationToken)
        => Task.FromResult(Character);

    public Task<CharacterEntity?> GetByCharacterIdAsync(ulong characterId, CancellationToken cancellationToken)
        => Task.FromResult<CharacterEntity?>(Character);

    public Task<CharacterEntity?> GetByTransferTicketAsync(string transferTicket, CancellationToken cancellationToken)
        => Task.FromResult<CharacterEntity?>(Character);

    public Task<CharacterEntity?> GetMostRecentAsync(string? accountId, CancellationToken cancellationToken)
        => Task.FromResult<CharacterEntity?>(Character);

    public Task SetTransferTicketAsync(ulong characterId, string transferTicket, CancellationToken cancellationToken)
        => Task.CompletedTask;

    public Task<bool> UpdateCharacterNameAsync(ulong characterId, string newName, CancellationToken cancellationToken)
    {
        Character.Name = newName;
        return Task.FromResult(true);
    }

    public Task UpdateCharacterPositionAsync(ulong characterId, int zoneId, float x, float y, float z, CancellationToken cancellationToken)
    {
        Character.ZoneId = zoneId;
        Character.PosX = x;
        Character.PosY = y;
        Character.PosZ = z;
        SavedPositions.Add((zoneId, x, y, z));
        return Task.CompletedTask;
    }

    public Task UpdateCharacterVitalsAsync(ulong characterId, int currentHp, int maxHp, int currentMp, int maxMp, CancellationToken cancellationToken)
    {
        Character.CurrentHp = currentHp;
        Character.MaxHp = maxHp;
        Character.CurrentMp = currentMp;
        Character.MaxMp = maxMp;
        return Task.CompletedTask;
    }

    public List<(int BagSlot, int ItemTemplateId, int Quantity, long ItemGuid)> SavedInventoryItems { get; } = [];

    public List<(int EquipSlot, int ItemTemplateId, long ItemGuid, int EnhancementLevel)> SavedEquipmentItems { get; } = [];

    public Task UpdateCharacterProgressionAsync(ulong characterId, int level, long experience, CancellationToken cancellationToken)
    {
        Character.Level = level;
        Character.Experience = experience;
        return Task.CompletedTask;
    }

    public Task UpsertInventoryItemAsync(
        ulong characterId,
        int bagSlot,
        int itemTemplateId,
        int quantity,
        long itemGuid,
        CancellationToken cancellationToken)
    {
        SavedInventoryItems.Add((bagSlot, itemTemplateId, quantity, itemGuid));
        return Task.CompletedTask;
    }

    public Task UpsertEquipmentItemAsync(
        ulong characterId,
        int equipSlot,
        int itemTemplateId,
        long itemGuid,
        int enhancementLevel,
        CancellationToken cancellationToken)
    {
        SavedEquipmentItems.Add((equipSlot, itemTemplateId, itemGuid, enhancementLevel));
        return Task.CompletedTask;
    }
}

internal sealed class InMemoryGameDataRepository : IGameDataRepository
{
    private readonly WorldTemplateCatalog _catalog;

    public InMemoryGameDataRepository()
    {
        var items = new Dictionary<int, ItemTemplateEntity>
        {
            [20084002] = new() { ItemId = 20084002, NameKey = "Item_20084002", DisplayName = "Starter Greatsword", Category = "Weapon", EquipSlot = 7, ItemSlotIndex = 0, WeaponType = "Greatsword" },
            [20024002] = new() { ItemId = 20024002, NameKey = "Item_20024002", DisplayName = "Starter Longbow", Category = "Weapon", EquipSlot = 8, ItemSlotIndex = 2, WeaponType = "Longbow" }
        };

        var skills = new Dictionary<int, SkillTemplateEntity>
        {
            [1911937964] = new() { SkillId = 1911937964, NameKey = "WP_SW2_PrecisionDash", DisplayName = "Precision Dash", WeaponType = "Greatsword", CooldownMs = 1500, ManaCost = 10, RangeCm = 1450 },
            [1924544902] = new() { SkillId = 1924544902, NameKey = "WP_BO_ZephyrsNock", DisplayName = "Zephyr's Nock", WeaponType = "Longbow", CooldownMs = 2000, ManaCost = 20, RangeCm = 1450 },
            [1936926228] = new() { SkillId = 1936926228, NameKey = "CM_SW2_CounterMove_ActionSkill_Slot_Hero", DisplayName = "Iron Point Parry", WeaponType = "Greatsword", CooldownMs = 2000, ManaCost = 0, RangeCm = 0 }
        };

        var skillEffects = new Dictionary<int, SkillEffectEntity>
        {
            [1911937964] = new() { SkillId = 1911937964, EffectType = "dash", DashDistanceCm = 1450, StopOffsetCm = 180, DamageMultiplier = 1.15f }
        };

        var skillSets = new List<SkillSetEntity>
        {
            new() { Id = 1, SkillSetId = "Weapon_Sword2h", WeaponCategory = "Greatsword", DefenseComplexGuid = 963216252, ComplexGuid = 963216252, WireSkillHash = 1926432504L, SkillIdKey = "CM_SW2_CounterMove_ActionSkill_Slot_Hero", SlotAffinity = "kDefenseAction" },
            new() { Id = 2, SkillSetId = "Weapon_Bow", WeaponCategory = "Longbow", DefenseComplexGuid = 963001555, ComplexGuid = 963001555, WireSkillHash = 1926003110L, SkillIdKey = "CM_BO_CounterMove_ActionSkill_Slot_Hero", SlotAffinity = "kDefenseAction" }
        };

        var safePoints = new List<ZoneSafePointEntity>
        {
            new() { ZoneId = 20202, Name = "TutorialSpawn", PosX = -856133.625f, PosY = 630478.1875f, PosZ = -51117.01171875f, IsDefaultSpawn = true },
            new() { ZoneId = 20212, Name = "OpenWorldSpawn", PosX = -881360.25f, PosY = 617221.8125f, PosZ = -43119.6171875f, IsDefaultSpawn = true }
        };

        var spawns = new List<StaticNpcSpawnEntity>
        {
            new() { Id = 1, ZoneId = 20202, NpcId = 2020018, PosX = -855380.0f, PosY = 631120.0f, PosZ = -51117.0f },
            new() { Id = 2, ZoneId = 20202, NpcId = 2020020, PosX = -861250.0f, PosY = 634010.0f, PosZ = -50950.0f },
            new() { Id = 3, ZoneId = 20202, NpcId = 2020016, PosX = -874814.56f, PosY = 633016.0f, PosZ = -51079.0f }
        };

        _catalog = new WorldTemplateCatalog(
            Skills: skills,
            Items: items,
            Npcs: new Dictionary<int, NpcTemplateEntity>(),
            StaticNpcSpawns: spawns,
            Quests: new Dictionary<int, QuestTemplateEntity>(),
            SafePoints: safePoints,
            LocalizationStringCount: 0,
            LoadedFromPostgres: false,
            SkillSetCombos: null,
            SkillEffects: skillEffects,
            SkillSets: skillSets);
    }

    public WorldTemplateCatalog? CachedCatalog => _catalog;

    public Task<WorldTemplateCatalog> LoadWorldCatalogAsync(CancellationToken cancellationToken) => Task.FromResult(_catalog);

    public Task<ZoneSafePointEntity> GetDefaultSafePointAsync(int zoneId, CancellationToken cancellationToken)
        => Task.FromResult(_catalog.SafePoints.First(s => s.ZoneId == zoneId));

    public Task<ItemTemplateEntity?> GetItemTemplateAsync(int itemId, CancellationToken cancellationToken)
        => Task.FromResult(_catalog.Items.TryGetValue(itemId, out ItemTemplateEntity? v) ? v : null);

    public Task<IReadOnlyList<StarterLoadoutSeed.EquipmentSeed>> GetStarterEquipmentAsync(CancellationToken cancellationToken)
        => Task.FromResult(StarterLoadoutSeed.StarterEquipment);

    public Task<SkillTemplateEntity?> GetSkillTemplateAsync(int skillId, CancellationToken cancellationToken)
        => Task.FromResult(_catalog.Skills.TryGetValue(skillId, out SkillTemplateEntity? v) ? v : null);

    public Task<IReadOnlyDictionary<int, SkillTemplateEntity>> GetSkillTemplatesByIdsAsync(IEnumerable<int> skillIds, CancellationToken cancellationToken)
        => Task.FromResult(_catalog.Skills);

    public Task<IReadOnlyList<StarterLoadoutSeed.SkillSeed>> GetStarterSkillsAsync(CancellationToken cancellationToken)
        => Task.FromResult(StarterLoadoutSeed.StarterSkills);

    public Task<float> GetDefaultMoveSpeedAsync(CancellationToken cancellationToken)
        => Task.FromResult(600.0f);

    public Task<QuestTemplateEntity?> GetQuestTemplateAsync(int questId, CancellationToken cancellationToken)
        => Task.FromResult<QuestTemplateEntity?>(null);

    public Task<NpcTemplateEntity?> GetNpcTemplateAsync(int npcId, CancellationToken cancellationToken)
        => Task.FromResult<NpcTemplateEntity?>(null);

    public Task<IReadOnlyList<StaticNpcSpawnEntity>> GetStaticNpcSpawnsByZoneAsync(int zoneId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<StaticNpcSpawnEntity>>(_catalog.StaticNpcSpawns.Where(s => s.ZoneId == zoneId).ToArray());

    public Task<string?> GetLocalizationAsync(string stringKey, CancellationToken cancellationToken)
        => Task.FromResult<string?>(null);
}
