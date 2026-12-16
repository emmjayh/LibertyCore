using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using LibertyCore.Shared.Persistence;
using LibertyCore.World.Combat;
using LibertyCore.World.Simulation;

namespace LibertyCore.Shared.World;

/// <summary>
/// Assembly-embedded <see cref="IGameDataRepository"/> that loads normalized
/// <c>tools/data/*.json</c> resources (<c>LibertyCore.Data.*.json</c> with
/// <c>{ "table", "schema_version", "count", "records": [...] }</c> and <c>snake_case</c> fields)
/// into <see cref="FrozenDictionary{TKey, TValue}"/> lookups on boot, with optional dev-mode
/// disk override (<c>World:DevDataOverrideDir</c>, defaulting to <c>tools/data</c> in Development).
/// </summary>
public sealed class EmbeddedJsonCatalogLoader : IGameDataRepository
{
    private const string ResourcePrefix = "LibertyCore.Data.";
    private const float DefaultPlayerMoveSpeed = 600.0f;

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly ZoneSafePointEntity TutorialDefaultSafePoint = new()
    {
        Id = 2020201,
        ZoneId = 20202,
        Name = "Tutorial Island Spawn",
        PosX = -856133.625f,
        PosY = 630478.1875f,
        PosZ = -51117.01171875f,
        Yaw = 37864,
        IsDefaultSpawn = true
    };

    private static readonly ZoneSafePointEntity OpenWorldDefaultSafePoint = new()
    {
        Id = 2021201,
        ZoneId = 20212,
        Name = "Open World Safe Place",
        PosX = -881360.25f,
        PosY = 617221.8125f,
        PosZ = -43119.6171875f,
        Yaw = 104068,
        IsDefaultSpawn = true
    };

    private readonly Assembly _resourceAssembly;
    private readonly string? _devOverrideDir;
    private readonly Action<string>? _infoLogger;
    private readonly Action<string>? _warnLogger;
    private readonly object _loadLock = new();
    private WorldTemplateCatalog? _cachedCatalog;
    private FrozenDictionary<string, string>? _lazyLocalization;

    public FrozenDictionary<int, ShopTemplateRecord> Shops { get; private set; } = FrozenDictionary<int, ShopTemplateRecord>.Empty;
    public FrozenDictionary<int, LootTemplateRecord> Loot { get; private set; } = FrozenDictionary<int, LootTemplateRecord>.Empty;
    public FrozenDictionary<int, MorphTemplateRecord> Morphs { get; private set; } = FrozenDictionary<int, MorphTemplateRecord>.Empty;
    public FrozenDictionary<int, ZoneTemplateRecord> Zones { get; private set; } = FrozenDictionary<int, ZoneTemplateRecord>.Empty;
    public FrozenDictionary<ulong, WorldObjectRecord> WorldObjects { get; private set; } = FrozenDictionary<ulong, WorldObjectRecord>.Empty;
    public FrozenDictionary<int, AbnormalTemplateRecord> Abnormals { get; private set; } = FrozenDictionary<int, AbnormalTemplateRecord>.Empty;
    public FrozenDictionary<string, AbnormalTemplateRecord> AbnormalsByName { get; private set; } = FrozenDictionary<string, AbnormalTemplateRecord>.Empty;
    public FrozenDictionary<int, CraftRecipeRecord> Crafts { get; private set; } = FrozenDictionary<int, CraftRecipeRecord>.Empty;
    public FrozenDictionary<int, AchievementTemplateRecord> Achievements { get; private set; } = FrozenDictionary<int, AchievementTemplateRecord>.Empty;
    public FrozenDictionary<int, TeleportTemplateRecord> Teleports { get; private set; } = FrozenDictionary<int, TeleportTemplateRecord>.Empty;
    public FrozenDictionary<int, LevelProgressionRecord> Levels { get; private set; } = FrozenDictionary<int, LevelProgressionRecord>.Empty;
    public FrozenDictionary<int, SocialTemplateRecord> Social { get; private set; } = FrozenDictionary<int, SocialTemplateRecord>.Empty;

    public IReadOnlyList<NoticeboardProductRecord> NoticeboardProducts { get; private set; } = [];

    public Stream? OpenNavGridStream() => OpenCatalogStream("nav_zone_20212.json");

    public WorldTemplateCatalog? CachedCatalog => Volatile.Read(ref _cachedCatalog);

    public string? DevOverrideDir => _devOverrideDir;

    public long LastLoadElapsedMs { get; private set; }

    public string ActiveSourceMode => !string.IsNullOrWhiteSpace(_devOverrideDir) && Directory.Exists(_devOverrideDir)
        ? $"DevDiskOverride({_devOverrideDir})"
        : "EmbeddedAssembly(LibertyCore.World.Engine)";

    public EmbeddedJsonCatalogLoader(
        string? devDataOverrideDir = null,
        bool isDevelopment = false,
        Action<string>? infoLogger = null,
        Action<string>? warnLogger = null)
    {
        _resourceAssembly = typeof(EmbeddedJsonCatalogLoader).Assembly;
        _devOverrideDir = ResolveDevOverrideDir(devDataOverrideDir, isDevelopment);
        _infoLogger = infoLogger;
        _warnLogger = warnLogger;
    }

    public Task<WorldTemplateCatalog> LoadWorldCatalogAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (CachedCatalog is { } existing)
        {
            return Task.FromResult(existing);
        }

        lock (_loadLock)
        {
            if (CachedCatalog is { } existingLocked)
            {
                return Task.FromResult(existingLocked);
            }

            WorldTemplateCatalog catalog = LoadFrozenCatalog();
            Volatile.Write(ref _cachedCatalog, catalog);
            return Task.FromResult(catalog);
        }
    }

    public Task<WorldTemplateCatalog> ReloadWorldCatalogAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_loadLock)
        {
            WorldTemplateCatalog catalog = LoadFrozenCatalog();
            Volatile.Write(ref _cachedCatalog, catalog);
            _lazyLocalization = null;
            _infoLogger?.Invoke(
                $"EmbeddedJsonCatalogLoader hot-reloaded ({ActiveSourceMode}) in {LastLoadElapsedMs}ms: " +
                $"Skills={catalog.Skills.Count}, SkillEffects={catalog.SkillEffects?.Count ?? 0}, " +
                $"Npcs={catalog.Npcs.Count}, Items={catalog.Items.Count}, Zones={catalog.Zones?.Count ?? 0}.");
            return Task.FromResult(catalog);
        }
    }

    public async Task<ZoneSafePointEntity> GetDefaultSafePointAsync(int zoneId, CancellationToken cancellationToken)
    {
        WorldTemplateCatalog catalog = CachedCatalog ?? await LoadWorldCatalogAsync(cancellationToken).ConfigureAwait(false);
        ZoneSafePointEntity? match = catalog.SafePoints
            .Where(x => x.ZoneId == zoneId)
            .OrderByDescending(x => x.IsDefaultSpawn)
            .ThenBy(x => x.Id)
            .FirstOrDefault();
        if (match is not null)
        {
            return match;
        }

        if (catalog.Zones is not null &&
            catalog.Zones.TryGetValue(zoneId, out ZoneTemplateRecord? zone) &&
            (zone.PosX != 0f || zone.PosY != 0f || zone.PosZ != 0f))
        {
            return new ZoneSafePointEntity
            {
                Id = zoneId * 100 + 1,
                ZoneId = zoneId,
                Name = string.IsNullOrWhiteSpace(zone.DisplayName) ? zone.NameKey : zone.DisplayName,
                PosX = zone.PosX,
                PosY = zone.PosY,
                PosZ = zone.PosZ,
                Yaw = zone.Yaw,
                IsDefaultSpawn = zone.IsSafePoint
            };
        }

        return zoneId == OpenWorldDefaultSafePoint.ZoneId ? OpenWorldDefaultSafePoint : TutorialDefaultSafePoint;
    }

    public async Task<ItemTemplateEntity?> GetItemTemplateAsync(int itemId, CancellationToken cancellationToken)
    {
        WorldTemplateCatalog catalog = CachedCatalog ?? await LoadWorldCatalogAsync(cancellationToken).ConfigureAwait(false);
        return catalog.Items.GetValueOrDefault(itemId);
    }

    public async Task<IReadOnlyList<StarterLoadoutSeed.EquipmentSeed>> GetStarterEquipmentAsync(CancellationToken cancellationToken)
    {
        WorldTemplateCatalog catalog = CachedCatalog ?? await LoadWorldCatalogAsync(cancellationToken).ConfigureAwait(false);
        if (catalog.Items.Count > 0)
        {
            var dedupBySlot = new Dictionary<int, ItemTemplateEntity>();
            foreach (ItemTemplateEntity item in catalog.Items.Values
                .Where(x => x.EquipSlot is not null)
                .OrderBy(x => x.EquipSlot)
                .ThenBy(x => x.ItemId))
            {
                dedupBySlot.TryAdd(item.EquipSlot!.Value, item);
            }

            if (dedupBySlot.Count >= StarterLoadoutSeed.StarterEquipment.Count)
            {
                return dedupBySlot.Values
                    .OrderBy(x => x.EquipSlot)
                    .Select((x, idx) => new StarterLoadoutSeed.EquipmentSeed(
                        EquipSlot: x.EquipSlot!.Value,
                        ItemSlotIndex: x.ItemSlotIndex ?? (idx * 2),
                        ItemTemplateId: x.ItemId))
                    .ToArray();
            }
        }

        return StarterLoadoutSeed.StarterEquipment;
    }

    public async Task<SkillTemplateEntity?> GetSkillTemplateAsync(int skillId, CancellationToken cancellationToken)
    {
        WorldTemplateCatalog catalog = CachedCatalog ?? await LoadWorldCatalogAsync(cancellationToken).ConfigureAwait(false);
        if (catalog.Skills.TryGetValue(skillId, out SkillTemplateEntity? exact)) return exact;
        int resolved = LibertyCore.World.Combat.SkillCatalogResolver.ResolveCatalogId(catalog, unchecked((uint)skillId));
        if (resolved != 0 && catalog.Skills.TryGetValue(resolved, out SkillTemplateEntity? aliased)) return aliased;
        if (skillId > 0 && (skillId & 1) == 0 && catalog.Skills.TryGetValue(skillId / 2, out SkillTemplateEntity? half)) return half;
        return null;
    }

    public async Task<IReadOnlyDictionary<int, SkillTemplateEntity>> GetSkillTemplatesByIdsAsync(
        IEnumerable<int> skillIds,
        CancellationToken cancellationToken)
    {
        WorldTemplateCatalog catalog = CachedCatalog ?? await LoadWorldCatalogAsync(cancellationToken).ConfigureAwait(false);
        var result = new Dictionary<int, SkillTemplateEntity>();
        foreach (int id in skillIds)
        {
            if (catalog.Skills.TryGetValue(id, out SkillTemplateEntity? skill)) result[id] = skill;
            else if (catalog.Skills.TryGetValue(LibertyCore.World.Combat.SkillCatalogResolver.ResolveCatalogId(catalog, unchecked((uint)id)), out SkillTemplateEntity? aliased)) result[id] = aliased;
            else if (id > 0 && (id & 1) == 0 && catalog.Skills.TryGetValue(id / 2, out SkillTemplateEntity? half)) result[id] = half;
        }

        return result;
    }

    public Task<IReadOnlyList<StarterLoadoutSeed.SkillSeed>> GetStarterSkillsAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        return Task.FromResult(StarterLoadoutSeed.StarterSkills);
    }

    public Task<float> GetDefaultMoveSpeedAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        return Task.FromResult(DefaultPlayerMoveSpeed);
    }

    public async Task<QuestTemplateEntity?> GetQuestTemplateAsync(int questId, CancellationToken cancellationToken)
    {
        WorldTemplateCatalog catalog = CachedCatalog ?? await LoadWorldCatalogAsync(cancellationToken).ConfigureAwait(false);
        return catalog.Quests.GetValueOrDefault(questId);
    }

    public async Task<NpcTemplateEntity?> GetNpcTemplateAsync(int npcId, CancellationToken cancellationToken)
    {
        WorldTemplateCatalog catalog = CachedCatalog ?? await LoadWorldCatalogAsync(cancellationToken).ConfigureAwait(false);
        return catalog.Npcs.GetValueOrDefault(npcId);
    }

    public async Task<IReadOnlyList<StaticNpcSpawnEntity>> GetStaticNpcSpawnsByZoneAsync(int zoneId, CancellationToken cancellationToken)
    {
        WorldTemplateCatalog catalog = CachedCatalog ?? await LoadWorldCatalogAsync(cancellationToken).ConfigureAwait(false);
        return catalog.StaticNpcSpawns.Where(x => x.ZoneId == zoneId).OrderBy(x => x.Id).ToArray();
    }

    public Task<string?> GetLocalizationAsync(string stringKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(stringKey)) return Task.FromResult<string?>(null);

        FrozenDictionary<string, string>? loc = Volatile.Read(ref _lazyLocalization);
        if (loc is null)
        {
            string? locPath = ResolveDiskLocalizationPath();
            if (locPath is not null && File.Exists(locPath))
            {
                try
                {
                    using FileStream fs = File.OpenRead(locPath);
                    Dictionary<string, string>? parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(fs, ReadOptions);
                    loc = (parsed ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))
                        .ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
                }
                catch
                {
                    loc = FrozenDictionary<string, string>.Empty;
                }
            }
            else
            {
                loc = FrozenDictionary<string, string>.Empty;
            }

            Volatile.Write(ref _lazyLocalization, loc);
        }

        return Task.FromResult(loc.GetValueOrDefault(stringKey));
    }

    private WorldTemplateCatalog LoadFrozenCatalog()
    {
        var sw = Stopwatch.StartNew();

        Task<FrozenDictionary<int, SkillTemplateEntity>> skillsTask = Task.Run(LoadSkills);
        Task<FrozenDictionary<int, SkillEffectEntity>> effectsTask = Task.Run(LoadSkillEffects);
        Task<IReadOnlyList<SkillSetEntity>> skillSetsTask = Task.Run(LoadSkillSets);
        Task<FrozenDictionary<uint, SkillSetComboMetadata>> combosTask = Task.Run(LoadSkillSetCombos);
        Task<FrozenDictionary<int, NpcTemplateEntity>> npcsTask = Task.Run(LoadNpcs);
        Task<FrozenDictionary<int, ItemTemplateEntity>> itemsTask = Task.Run(LoadItems);
        Task<FrozenDictionary<int, QuestTemplateEntity>> questsTask = Task.Run(LoadQuests);
        Task<(List<ZoneSafePointEntity> SafePoints, List<StaticNpcSpawnEntity> StaticSpawns, FrozenDictionary<ulong, NpcSpawnDefinition> SpawnsByEntity)> spawnsTask =
            Task.Run(LoadWorldNpcs);
        Task<(FrozenDictionary<string, TutorialStepDefinition> Steps, FrozenDictionary<string, IReadOnlyList<string>> Blueprints)> eventsTask =
            Task.Run(LoadMapEvents);
        Task<FrozenDictionary<int, ShopTemplateRecord>> shopsTask = Task.Run(LoadShops);
        Task<FrozenDictionary<int, LootTemplateRecord>> lootTask = Task.Run(LoadLoot);
        Task<FrozenDictionary<int, MorphTemplateRecord>> morphsTask = Task.Run(LoadMorphs);
        Task<FrozenDictionary<int, ZoneTemplateRecord>> zonesTask = Task.Run(LoadZones);
        Task<FrozenDictionary<ulong, WorldObjectRecord>> worldObjectsTask = Task.Run(LoadWorldObjects);
        Task<FrozenDictionary<int, AbnormalTemplateRecord>> abnormalsTask = Task.Run(LoadAbnormals);
        Task<FrozenDictionary<int, CraftRecipeRecord>> craftsTask = Task.Run(LoadCrafts);
        Task<FrozenDictionary<int, AchievementTemplateRecord>> achievementsTask = Task.Run(LoadAchievements);
        Task<FrozenDictionary<int, TeleportTemplateRecord>> teleportsTask = Task.Run(LoadTeleports);
        Task<FrozenDictionary<int, LevelProgressionRecord>> levelsTask = Task.Run(LoadLevels);
        Task<FrozenDictionary<int, SocialTemplateRecord>> socialTask = Task.Run(LoadSocial);
        Task<IReadOnlyList<NoticeboardProductRecord>> noticeboardTask = Task.Run(LoadNoticeboardProducts);
        Task<int> navCellsTask = Task.Run(() => FloorElevationGrid.LoadFromStream(OpenNavGridStream()).TotalCellCount);

        Task.WaitAll(skillsTask, effectsTask, skillSetsTask, combosTask, npcsTask, itemsTask, questsTask, spawnsTask, eventsTask, shopsTask, lootTask, morphsTask, zonesTask, worldObjectsTask, abnormalsTask, craftsTask, achievementsTask, teleportsTask, levelsTask, socialTask, noticeboardTask, navCellsTask);

        Shops = shopsTask.Result;
        Loot = lootTask.Result;
        Morphs = morphsTask.Result;
        Zones = zonesTask.Result;
        WorldObjects = worldObjectsTask.Result;
        Abnormals = abnormalsTask.Result;
        AbnormalsByName = Abnormals.Values
            .Where(a => !string.IsNullOrWhiteSpace(a.NameKey))
            .GroupBy(a => a.NameKey, StringComparer.OrdinalIgnoreCase)
            .ToFrozenDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        Crafts = craftsTask.Result;
        Achievements = achievementsTask.Result;
        Teleports = teleportsTask.Result;
        Levels = levelsTask.Result;
        Social = socialTask.Result;
        NoticeboardProducts = noticeboardTask.Result;
        int navCells = navCellsTask.Result;

        FrozenDictionary<int, SkillTemplateEntity> skills = skillsTask.Result;
        FrozenDictionary<int, SkillEffectEntity> effects = effectsTask.Result;
        IReadOnlyList<SkillSetEntity> skillSets = skillSetsTask.Result;
        FrozenDictionary<uint, SkillSetComboMetadata> combos = combosTask.Result;

        // Wire hash aliases: SkillSet rows carry the base wire SkillId (2 * complex_guid) and its TLSkill key;
        // the catalog rows are keyed by TLSkill.UID (variant wire hash = 2 * UID). Map both wire forms to the row.
        var skillIdByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<int, SkillTemplateEntity> kv in skills)
        {
            if (kv.Key > 0 && !string.IsNullOrWhiteSpace(kv.Value.NameKey))
            {
                skillIdByName.TryAdd(kv.Value.NameKey, kv.Key);
                foreach (string candidate in SkillCatalogResolver.EnumerateSkillKeyCandidates(kv.Value.NameKey))
                {
                    skillIdByName.TryAdd(candidate, kv.Key);
                }
            }
        }

        var skillHashAliases = new Dictionary<uint, int>();
        foreach (SkillSetEntity ss in skillSets)
        {
            if (ss.WireSkillHash <= 0 || string.IsNullOrWhiteSpace(ss.SkillIdKey))
            {
                continue;
            }

            int catalogSkillId = 0;
            foreach (string candidate in SkillCatalogResolver.EnumerateSkillKeyCandidates(ss.SkillIdKey))
            {
                if (skillIdByName.TryGetValue(candidate, out catalogSkillId))
                {
                    break;
                }
            }

            if (catalogSkillId <= 0)
            {
                continue;
            }

            skillHashAliases.TryAdd(unchecked((uint)ss.WireSkillHash), catalogSkillId);
            skillHashAliases.TryAdd(unchecked((uint)catalogSkillId * 2u), catalogSkillId);
        }
        FrozenDictionary<int, NpcTemplateEntity> npcs = npcsTask.Result;
        FrozenDictionary<int, ItemTemplateEntity> items = itemsTask.Result;
        FrozenDictionary<int, QuestTemplateEntity> quests = questsTask.Result;
        (List<ZoneSafePointEntity> safePoints, List<StaticNpcSpawnEntity> staticSpawns, FrozenDictionary<ulong, NpcSpawnDefinition> spawnsByEntity) = spawnsTask.Result;
        (FrozenDictionary<string, TutorialStepDefinition> tutorialSteps, FrozenDictionary<string, IReadOnlyList<string>> tutorialBps) = eventsTask.Result;

        if (safePoints.Count == 0)
        {
            safePoints.Add(TutorialDefaultSafePoint);
            safePoints.Add(OpenWorldDefaultSafePoint);
        }

        sw.Stop();
        LastLoadElapsedMs = sw.ElapsedMilliseconds;

        _infoLogger?.Invoke(
            $"EmbeddedJsonCatalogLoader loaded FrozenDictionary catalog ({ActiveSourceMode}) in {LastLoadElapsedMs}ms: " +
            $"Skills={skills.Count}, SkillEffects={effects.Count}, SkillSets={skillSets.Count}, SkillSetCombos={combos.Count}, " +
            $"Items={items.Count}, Npcs={npcs.Count}, Quests={quests.Count}, Shops={Shops.Count}, Loot={Loot.Count}, Morphs={Morphs.Count}, Zones={Zones.Count}, WorldObjects={WorldObjects.Count}, " +
            $"Abnormals={Abnormals.Count}, Crafts={Crafts.Count}, Achievements={Achievements.Count}, Teleports={Teleports.Count}, Levels={Levels.Count}, Social={Social.Count}, NoticeboardProducts={NoticeboardProducts.Count}, NavCells={navCells}, WorldSpawns={spawnsByEntity.Count}, " +
            $"SafePoints={safePoints.Count}, TutorialSteps={tutorialSteps.Count} (localization disk-only).");

        var catalog = new WorldTemplateCatalog(
            Skills: skills,
            Items: items,
            Npcs: npcs,
            StaticNpcSpawns: staticSpawns,
            Quests: quests,
            SafePoints: safePoints,
            LocalizationStringCount: 0,
            LoadedFromPostgres: false,
            SkillSetCombos: combos,
            SkillEffects: effects,
            SkillSets: skillSets,
            TutorialSteps: tutorialSteps,
            TutorialConditionBlueprints: tutorialBps,
            NpcSpawnsByEntity: spawnsByEntity,
            Shops: Shops,
            Loot: Loot,
            Morphs: Morphs,
            Zones: Zones,
            WorldObjects: WorldObjects,
            Abnormals: Abnormals,
            Crafts: Crafts,
            Achievements: Achievements,
            Teleports: Teleports,
            Levels: Levels,
            Social: Social,
            NoticeboardProducts: NoticeboardProducts,
            AbnormalsByName: AbnormalsByName,
            SkillHashAliases: skillHashAliases.ToFrozenDictionary());

        // Hydrate the shared runtime skill registry from the embedded catalog once so open-world casts
        // resolve real effect descriptors (stun/bind/heal/buff/DoT) and timings without a hard-coded table.
        (int hydratedSkills, int hydratedBindings, int hydratedCombos) =
            LibertyCore.World.Combat.SkillDefinitionRegistry.Default.HydrateFromCatalog(catalog);
        _infoLogger?.Invoke(
            $"SkillDefinitionRegistry hydrated from catalog: Skills={hydratedSkills}, WeaponBindings={hydratedBindings}, ComboLinks={hydratedCombos}.");

        return catalog;
    }

    private Stream? OpenCatalogStream(string fileName)
    {
        if (!string.IsNullOrWhiteSpace(_devOverrideDir))
        {
            string overridePath = Path.Combine(_devOverrideDir, fileName);
            if (File.Exists(overridePath))
            {
                return File.OpenRead(overridePath);
            }
        }

        string logicalName = ResourcePrefix + fileName;
        Stream? embedded = _resourceAssembly.GetManifestResourceStream(logicalName);
        if (embedded is null)
        {
            _warnLogger?.Invoke($"EmbeddedJsonCatalogLoader: missing embedded resource '{logicalName}'.");
        }

        return embedded;
    }

    private FrozenDictionary<int, SkillTemplateEntity> LoadSkills()
    {
        using Stream? stream = OpenCatalogStream("skills.json");
        if (stream is null) return FrozenDictionary<int, SkillTemplateEntity>.Empty;

        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<int, SkillTemplateEntity>.Empty;

        var dict = new Dictionary<int, SkillTemplateEntity>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            int skillId = GetInt(r, "skill_id");
            if (skillId <= 0) continue;

            float skillDelaySec = GetFloat(r, "skill_delay_sec", GetFloat(r, "skill_delay"));
            float hitDelaySec = GetFloat(r, "hit_delay_sec", GetFloat(r, "hit_delay"));
            (int castMs, int hitFrameMs, int animMs, int timerAMs, int hitTimeMs) =
                SkillTimingNormalizer.NormalizeSkillTimings(
                    skillDelaySec, hitDelaySec,
                    GetInt(r, "cast_time_ms"),
                    GetInt(r, "hit_frame_ms"),
                    GetInt(r, "animation_duration_ms"),
                    GetInt(r, "timer_a_ms"),
                    GetInt(r, "hit_time_ms"));

            int cooldownMs = GetInt(r, "cooldown_ms");
            int gcdMs = Math.Max(200, GetInt(r, "global_cooldown_ms", 400));

            dict[skillId] = new SkillTemplateEntity
            {
                SkillId = skillId,
                NameKey = GetString(r, "name_key"),
                DisplayName = GetString(r, "display_name"),
                WeaponType = GetString(r, "weapon_type"),
                ManaCost = GetInt(r, "mana_cost"),
                StaminaCost = GetInt(r, "stamina_cost"),
                CooldownMs = cooldownMs,
                GlobalCooldownMs = gcdMs,
                RangeCm = GetInt(r, "range_cm", 350),
                MinRangeCm = GetInt(r, "min_range_cm"),
                AreaRangeCm = GetInt(r, "area_range_cm"),
                CastTimeMs = castMs,
                HitFrameMs = hitFrameMs,
                AnimationDurationMs = animMs,
                TimerAMs = timerAMs,
                HitTimeMs = hitTimeMs,
                SkillCategory = GetString(r, "skill_category"),
                DamageType = GetString(r, "damage_type"),
                AttackSide = GetString(r, "attack_side"),
                TargetBase = GetString(r, "target_base"),
                TargetRelation = GetString(r, "target_relation"),
                ValidRangeKey = GetString(r, "valid_range_key"),
                BaseEffectKey = GetString(r, "base_effect_key"),
                PrimaryDamageFormula = GetString(r, "primary_damage_formula"),
                ConeAngleDeg = GetFloat(r, "cone_angle_deg"),
                ProjectileSpeed = GetFloat(r, "projectile_speed"),
                HeightMinCm = GetInt(r, "height_min_cm"),
                HeightMaxCm = GetInt(r, "height_max_cm"),
                CanMoveDuringSkill = GetBool(r, "can_move_during_skill"),
                IsPcSkill = GetBool(r, "is_pc_skill"),
                RawPropertiesJson = BuildNormalizedTimingJson(skillDelaySec, hitDelaySec, castMs, hitFrameMs, animMs, timerAMs, hitTimeMs, gcdMs)
            };
        }

        return dict.ToFrozenDictionary();
    }

    private FrozenDictionary<int, SkillEffectEntity> LoadSkillEffects()
    {
        using Stream? stream = OpenCatalogStream("skill_effects.json");
        if (stream is null) return FrozenDictionary<int, SkillEffectEntity>.Empty;

        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<int, SkillEffectEntity>.Empty;

        var dict = new Dictionary<int, SkillEffectEntity>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            int skillId = GetInt(r, "skill_id");
            if (skillId <= 0) continue;

            float skillDelaySec = GetFloat(r, "skill_delay_sec", GetFloat(r, "skill_delay"));
            float hitDelaySec = GetFloat(r, "hit_delay_sec", GetFloat(r, "hit_delay"));
            (int castMs, int hitFrameMs, int animMs, int timerAMs, int hitTimeMs) =
                SkillTimingNormalizer.NormalizeSkillTimings(
                    skillDelaySec, hitDelaySec,
                    GetInt(r, "cast_time_ms"),
                    GetInt(r, "hit_frame_ms"),
                    GetInt(r, "animation_duration_ms"),
                    GetInt(r, "timer_a_ms"),
                    GetInt(r, "hit_time_ms"));

            int gcdMs = Math.Max(200, GetInt(r, "global_cooldown_ms", 400));

            List<SkillEffectDescriptor> descriptors = [];
            if (r.TryGetProperty("effects", out JsonElement effectsEl) && effectsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement e in effectsEl.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.Object) continue;
                    string key = GetString(e, "key");
                    if (string.IsNullOrEmpty(key)) continue;
                    descriptors.Add(new SkillEffectDescriptor(
                        Key: key,
                        Uid: GetInt(e, "uid"),
                        Group: GetString(e, "group"),
                        Abnormal: GetString(e, "abnormal"),
                        FormulaKey: GetString(e, "formula_key"),
                        FormulaType: GetString(e, "formula_type"),
                        Potency: GetFloat(e, "potency"),
                        FlatAmount: GetFloat(e, "flat_amount"),
                        Min: GetFloat(e, "min"),
                        Max: GetFloat(e, "max"),
                        Mul: GetFloat(e, "mul"),
                        Mul2: GetFloat(e, "mul2"),
                        Tooltip1: GetFloat(e, "tooltip1"),
                        Tooltip2: GetFloat(e, "tooltip2"),
                        AreaRangeCm: GetFloat(e, "area_cm"),
                        ProjectileSpeed: GetFloat(e, "projectile_speed")));
                }
            }

            dict[skillId] = new SkillEffectEntity
            {
                SkillId = skillId,
                EffectType = GetString(r, "effect_type", "damage"),
                TargetType = GetString(r, "target_type", "single_enemy"),
                WeaponType = GetString(r, "weapon_type"),
                MpCost = GetInt(r, "mana_cost"),
                StaminaCost = GetInt(r, "stamina_cost"),
                MinRangeCm = GetInt(r, "min_range_cm"),
                MaxRangeCm = GetInt(r, "range_cm", 350),
                CooldownMs = GetInt(r, "cooldown_ms"),
                CastTimeMs = castMs,
                GlobalCooldownMs = gcdMs,
                DamageMultiplier = GetFloat(r, "damage_multiplier", 1.0f),
                DashDistanceCm = GetInt(r, "dash_distance_cm"),
                StopOffsetCm = GetInt(r, "stop_offset_cm", 180),
                DamageType = GetString(r, "damage_type"),
                PrimaryEffectKey = GetString(r, "primary_effect_key"),
                PrimaryFormulaType = GetString(r, "primary_formula_type"),
                PrimaryFormulaKey = GetString(r, "primary_formula_key"),
                RawPropertiesJson = BuildNormalizedTimingJson(skillDelaySec, hitDelaySec, castMs, hitFrameMs, animMs, timerAMs, hitTimeMs, gcdMs),
                Effects = descriptors
            };
        }

        return dict.ToFrozenDictionary();
    }

    private IReadOnlyList<SkillSetEntity> LoadSkillSets()
    {
        using Stream? stream = OpenCatalogStream("skill_sets.json");
        if (stream is null) return [];

        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return [];

        var list = new List<SkillSetEntity>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            list.Add(new SkillSetEntity
            {
                Id = GetLong(r, "id"),
                SkillSetGuid = GetInt(r, "skill_set_guid"),
                SkillSetId = GetString(r, "skill_set_id"),
                WeaponCategory = GetString(r, "weapon_type"),
                DefenseComplexGuid = GetInt(r, "defense_complex_guid"),
                ComplexGuid = GetInt(r, "complex_guid"),
                WireSkillHash = GetLong(r, "wire_skill_hash"),
                SkillIdKey = GetString(r, "skill_id_key"),
                IsBasicAttack = GetBool(r, "is_basic_attack"),
                ComboStep = GetInt(r, "combo_index"),
                NextSkillId = GetString(r, "next_skill_id"),
                SlotAffinity = GetString(r, "slot_affinity"),
                UnlockLevel = GetInt(r, "unlock_level", 1)
            });
        }

        return list;
    }

    private FrozenDictionary<uint, SkillSetComboMetadata> LoadSkillSetCombos()
    {
        using Stream? stream = OpenCatalogStream("skillset_combos.json");
        if (stream is null) return FrozenDictionary<uint, SkillSetComboMetadata>.Empty;

        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<uint, SkillSetComboMetadata>.Empty;

        var dict = new Dictionary<uint, SkillSetComboMetadata>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            uint wireHash = unchecked((uint)GetLong(r, "wire_skill_hash"));
            if (wireHash == 0) continue;

            List<string> ids = [];
            if (r.TryGetProperty("combo_skill_ids", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                    {
                        ids.Add(s);
                    }
                }
            }

            dict[wireHash] = new SkillSetComboMetadata(
                GetInt(r, "complex_guid"),
                wireHash,
                GetInt(r, "defense_complex_guid"),
                GetString(r, "weapon_type"),
                GetBool(r, "is_basic_attack"),
                ids);
        }

        return dict.ToFrozenDictionary();
    }

    private FrozenDictionary<int, NpcTemplateEntity> LoadNpcs()
    {
        using Stream? stream = OpenCatalogStream("npcs.json");
        if (stream is null) return FrozenDictionary<int, NpcTemplateEntity>.Empty;

        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<int, NpcTemplateEntity>.Empty;

        var dict = new Dictionary<int, NpcTemplateEntity>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            int npcId = GetInt(r, "npc_id");
            if (npcId <= 0) continue;
            dict[npcId] = new NpcTemplateEntity
            {
                NpcId = npcId,
                NameKey = GetString(r, "name_key"),
                DisplayName = GetString(r, "display_name"),
                Level = Math.Max(1, GetInt(r, "level", 1)),
                MaxHp = Math.Max(1, GetInt(r, "max_hp", 2600)),
                MoveSpeed = GetFloat(r, "move_speed", 400f),
                IsHostile = GetBool(r, "is_hostile")
            };
        }

        return dict.ToFrozenDictionary();
    }

    private FrozenDictionary<int, ItemTemplateEntity> LoadItems()
    {
        using Stream? stream = OpenCatalogStream("items.json");
        if (stream is null) return FrozenDictionary<int, ItemTemplateEntity>.Empty;

        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<int, ItemTemplateEntity>.Empty;

        var dict = new Dictionary<int, ItemTemplateEntity>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            int itemId = GetInt(r, "item_id");
            if (itemId <= 0) continue;
            string category = GetString(r, "category", "Misc");
            string weaponType = GetString(r, "weapon_type");
            if (string.IsNullOrWhiteSpace(weaponType))
            {
                weaponType = InferWeaponTypeFromCategory(category);
            }

            dict[itemId] = new ItemTemplateEntity
            {
                ItemId = itemId,
                NameKey = GetString(r, "name_key"),
                DisplayName = GetString(r, "display_name"),
                Category = category,
                EquipSlot = GetNullableInt(r, "equip_slot"),
                ItemSlotIndex = GetNullableInt(r, "item_slot_index"),
                WeaponType = weaponType,
                Grade = GetInt(r, "grade")
            };
        }

        return dict.ToFrozenDictionary();
    }

    private static string InferWeaponTypeFromCategory(string category) => category switch
    {
        "EItemCategory::kSword2h" => "Greatsword",
        "EItemCategory::kBow" => "Longbow",
        "EItemCategory::kCrossbow" => "Crossbow",
        "EItemCategory::kDagger" => "Dagger",
        "EItemCategory::kStaff" => "Staff",
        "EItemCategory::kWand" => "Wand",
        "EItemCategory::kSpear" => "Spear",
        "EItemCategory::kSword" => "Sword",
        "EItemCategory::kOrb" => "Orb",
        "EItemCategory::kGauntlet" => "Gauntlet",
        _ => string.Empty
    };

    private FrozenDictionary<int, QuestTemplateEntity> LoadQuests()
    {
        using Stream? stream = OpenCatalogStream("quests.json");
        if (stream is null) return FrozenDictionary<int, QuestTemplateEntity>.Empty;

        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<int, QuestTemplateEntity>.Empty;

        var dict = new Dictionary<int, QuestTemplateEntity>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            int questId = GetInt(r, "quest_id");
            if (questId <= 0) continue;
            dict[questId] = new QuestTemplateEntity
            {
                QuestId = questId,
                NameKey = GetString(r, "name_key"),
                DisplayName = GetString(r, "display_name"),
                Chapter = GetString(r, "chapter"),
                ObjectivesJson = GetString(r, "objectives_json", "[]"),
                RewardsJson = GetString(r, "rewards_json", "[]")
            };
        }

        return dict.ToFrozenDictionary();
    }

    private (List<ZoneSafePointEntity>, List<StaticNpcSpawnEntity>, FrozenDictionary<ulong, NpcSpawnDefinition>) LoadWorldNpcs()
    {
        var safePoints = new List<ZoneSafePointEntity>();
        var staticSpawns = new List<StaticNpcSpawnEntity>();
        var byEntity = new Dictionary<ulong, NpcSpawnDefinition>();

        using Stream? stream = OpenCatalogStream("world_npcs.json");
        if (stream is null) return (safePoints, staticSpawns, byEntity.ToFrozenDictionary());

        using JsonDocument doc = JsonDocument.Parse(stream);
        JsonElement root = doc.RootElement;

        if (root.TryGetProperty("safe_points", out JsonElement spArr) && spArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement sp in spArr.EnumerateArray())
            {
                safePoints.Add(new ZoneSafePointEntity
                {
                    Id = GetInt(sp, "safe_point_id"),
                    ZoneId = GetInt(sp, "zone_id"),
                    Name = GetString(sp, "name"),
                    PosX = GetFloat(sp, "pos_x"),
                    PosY = GetFloat(sp, "pos_y"),
                    PosZ = GetFloat(sp, "pos_z"),
                    Yaw = GetInt(sp, "yaw"),
                    IsDefaultSpawn = GetBool(sp, "is_default_spawn")
                });
            }
        }

        if (TryGetRecordsArray(root, out JsonElement records))
        {
            foreach (JsonElement el in records.EnumerateArray())
            {
                long eidSigned = GetLong(el, "entity_id");
                int npcId = GetInt(el, "npc_id");
                int zoneId = GetInt(el, "zone_id");
                if (eidSigned <= 0 || npcId <= 0 || zoneId <= 0) continue;

                float x = GetFloat(el, "pos_x");
                float y = GetFloat(el, "pos_y");
                float z = GetFloat(el, "pos_z");
                uint yaw = unchecked((uint)Math.Max(0, GetInt(el, "yaw")));

                List<NpcPatrolWaypoint> waypoints = [];
                if (el.TryGetProperty("patrol_waypoints", out JsonElement wpArr) && wpArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement wp in wpArr.EnumerateArray())
                    {
                        waypoints.Add(new NpcPatrolWaypoint(
                            GetFloat(wp, "pos_x", x),
                            GetFloat(wp, "pos_y", y),
                            GetFloat(wp, "pos_z", z)));
                    }
                }

                ulong entityId = (ulong)eidSigned;
                byEntity[entityId] = new NpcSpawnDefinition(
                    entityId,
                    npcId,
                    zoneId,
                    x,
                    y,
                    z,
                    yaw,
                    Math.Max(1, GetInt(el, "max_hp", 2600)),
                    Math.Max(1, GetInt(el, "level", 1)),
                    GetBool(el, "is_hostile"),
                    Math.Clamp(GetFloat(el, "walk_speed", 220f), 100f, 450f),
                    Math.Clamp(GetFloat(el, "run_speed", 400f), 150f, 750f),
                    waypoints);

                staticSpawns.Add(new StaticNpcSpawnEntity
                {
                    Id = eidSigned,
                    ZoneId = zoneId,
                    NpcId = npcId,
                    PosX = x,
                    PosY = y,
                    PosZ = z,
                    Yaw = (int)yaw
                });
            }
        }

        return (safePoints, staticSpawns, byEntity.ToFrozenDictionary());
    }

    private (FrozenDictionary<string, TutorialStepDefinition>, FrozenDictionary<string, IReadOnlyList<string>>) LoadMapEvents()
    {
        using Stream? stream = OpenCatalogStream("map_events.json");
        if (stream is null)
        {
            return (FrozenDictionary<string, TutorialStepDefinition>.Empty, FrozenDictionary<string, IReadOnlyList<string>>.Empty);
        }

        using JsonDocument doc = JsonDocument.Parse(stream);
        JsonElement root = doc.RootElement;

        var steps = new Dictionary<string, TutorialStepDefinition>(StringComparer.OrdinalIgnoreCase);
        if (TryGetRecordsArray(root, out JsonElement records))
        {
            foreach (JsonElement r in records.EnumerateArray())
            {
                string rowName = GetString(r, "row_name");
                if (string.IsNullOrWhiteSpace(rowName)) continue;
                steps[rowName] = new TutorialStepDefinition(
                    rowName,
                    GetString(r, "condition_blueprint_asset"),
                    GetString(r, "condition_blueprint_name"),
                    GetInt(r, "delay_ms"),
                    GetString(r, "widget_key"),
                    GetString(r, "tutorial_active_type"),
                    GetInt(r, "condition_event_count"));
            }
        }

        var bps = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("tutorial_condition_blueprints", out JsonElement bpObj) && bpObj.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in bpObj.EnumerateObject())
            {
                List<string> hooks = [];
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement h in prop.Value.EnumerateArray())
                    {
                        if (h.ValueKind == JsonValueKind.String && h.GetString() is { Length: > 0 } hs) hooks.Add(hs);
                    }
                }

                bps[prop.Name] = hooks;
            }
        }

        return (steps.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase), bps.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase));
    }

    private FrozenDictionary<int, ShopTemplateRecord> LoadShops()
    {
        using Stream? stream = OpenCatalogStream("shops.json");
        if (stream is null) return FrozenDictionary<int, ShopTemplateRecord>.Empty;
        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<int, ShopTemplateRecord>.Empty;
        var dict = new Dictionary<int, ShopTemplateRecord>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            int id = GetInt(r, "shop_id");
            if (id <= 0) continue;
            dict[id] = new ShopTemplateRecord(id, GetString(r, "name_key"), GetString(r, "source_table"), GetString(r, "shop_type"), GetString(r, "currency_item"), GetInt(r, "price"));
        }
        return dict.ToFrozenDictionary();
    }

    private FrozenDictionary<int, LootTemplateRecord> LoadLoot()
    {
        using Stream? stream = OpenCatalogStream("loot.json");
        if (stream is null) return FrozenDictionary<int, LootTemplateRecord>.Empty;
        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<int, LootTemplateRecord>.Empty;
        var dict = new Dictionary<int, LootTemplateRecord>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            int id = GetInt(r, "loot_id");
            if (id <= 0) continue;
            dict[id] = new LootTemplateRecord(id, GetString(r, "name_key"), GetString(r, "source_table"), GetString(r, "item_key"), GetInt(r, "min_quantity", 1), GetInt(r, "max_quantity", 1), GetFloat(r, "drop_rate", 1f));
        }
        return dict.ToFrozenDictionary();
    }

    private FrozenDictionary<int, MorphTemplateRecord> LoadMorphs()
    {
        using Stream? stream = OpenCatalogStream("morphs.json");
        if (stream is null) return FrozenDictionary<int, MorphTemplateRecord>.Empty;
        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<int, MorphTemplateRecord>.Empty;
        var dict = new Dictionary<int, MorphTemplateRecord>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            int id = GetInt(r, "morph_id");
            if (id <= 0) continue;
            dict[id] = new MorphTemplateRecord(id, GetString(r, "name_key"), GetString(r, "display_name"), GetString(r, "morph_type"), GetFloat(r, "move_speed", 650f));
        }
        return dict.ToFrozenDictionary();
    }

    private FrozenDictionary<int, ZoneTemplateRecord> LoadZones()
    {
        using Stream? stream = OpenCatalogStream("zones.json");
        if (stream is null) return FrozenDictionary<int, ZoneTemplateRecord>.Empty;
        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<int, ZoneTemplateRecord>.Empty;
        var dict = new Dictionary<int, ZoneTemplateRecord>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            int id = GetInt(r, "zone_id");
            if (id <= 0) continue;
            dict[id] = new ZoneTemplateRecord(id, GetString(r, "name_key"), GetString(r, "display_name"), GetString(r, "zone_type"), GetFloat(r, "pos_x"), GetFloat(r, "pos_y"), GetFloat(r, "pos_z"), GetInt(r, "yaw"), GetBool(r, "is_safe_point"));
        }
        return dict.ToFrozenDictionary();
    }

    private FrozenDictionary<ulong, WorldObjectRecord> LoadWorldObjects()
    {
        using Stream? stream = OpenCatalogStream("world_objects.json");
        if (stream is null) return FrozenDictionary<ulong, WorldObjectRecord>.Empty;
        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<ulong, WorldObjectRecord>.Empty;
        var dict = new Dictionary<ulong, WorldObjectRecord>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            long rawId = GetLong(r, "object_id");
            if (rawId <= 0) continue;
            ulong id = (ulong)rawId;
            dict[id] = new WorldObjectRecord(id, GetString(r, "guid_hex"), GetString(r, "category"), GetString(r, "source_table"));
        }
        return dict.ToFrozenDictionary();
    }

    private FrozenDictionary<int, AbnormalTemplateRecord> LoadAbnormals()
    {
        using Stream? stream = OpenCatalogStream("abnormals.json");
        if (stream is null) return FrozenDictionary<int, AbnormalTemplateRecord>.Empty;
        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<int, AbnormalTemplateRecord>.Empty;
        var dict = new Dictionary<int, AbnormalTemplateRecord>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            int id = GetInt(r, "abnormal_id");
            if (id <= 0) continue;
            dict[id] = new AbnormalTemplateRecord(
                id,
                GetString(r, "name_key"),
                GetString(r, "good_or_bad"),
                GetBool(r, "is_debuff"),
                GetInt(r, "stack_cap", 1),
                GetInt(r, "priority"),
                GetBool(r, "disables_move"),
                GetBool(r, "disables_attack"),
                GetBool(r, "disables_defense"),
                ModifyGroup: GetString(r, "modify_group"),
                DisablesMoveSkill: GetBool(r, "disables_move_skill"),
                DisablesRotation: GetBool(r, "disables_rotation"),
                DisablesJump: GetBool(r, "disables_jump"),
                DisablesEquip: GetBool(r, "disables_equip"),
                DisablesItem: GetBool(r, "disables_item"),
                Stealth: GetBool(r, "stealth"),
                PreventsTargeting: GetBool(r, "prevents_targeting"));
        }
        return dict.ToFrozenDictionary();
    }

    private FrozenDictionary<int, CraftRecipeRecord> LoadCrafts()
    {
        using Stream? stream = OpenCatalogStream("crafts.json");
        if (stream is null) return FrozenDictionary<int, CraftRecipeRecord>.Empty;
        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<int, CraftRecipeRecord>.Empty;
        var dict = new Dictionary<int, CraftRecipeRecord>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            int id = GetInt(r, "craft_id");
            if (id <= 0) continue;
            dict[id] = new CraftRecipeRecord(id, GetString(r, "name_key"), GetString(r, "craft_type"), GetString(r, "result_item"), GetInt(r, "max_count", 1), GetFloat(r, "critical_rate"), GetFloat(r, "failure_rate"));
        }
        return dict.ToFrozenDictionary();
    }

    private FrozenDictionary<int, AchievementTemplateRecord> LoadAchievements()
    {
        using Stream? stream = OpenCatalogStream("achievements.json");
        if (stream is null) return FrozenDictionary<int, AchievementTemplateRecord>.Empty;
        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<int, AchievementTemplateRecord>.Empty;
        var dict = new Dictionary<int, AchievementTemplateRecord>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            int id = GetInt(r, "achievement_id");
            if (id <= 0) continue;
            dict[id] = new AchievementTemplateRecord(id, GetString(r, "guid_hex"), GetString(r, "achievement_type"), GetString(r, "reward_key"), GetInt(r, "goal_point"), GetBool(r, "is_hidden"));
        }
        return dict.ToFrozenDictionary();
    }

    private FrozenDictionary<int, TeleportTemplateRecord> LoadTeleports()
    {
        using Stream? stream = OpenCatalogStream("teleports.json");
        if (stream is null) return FrozenDictionary<int, TeleportTemplateRecord>.Empty;
        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<int, TeleportTemplateRecord>.Empty;
        var dict = new Dictionary<int, TeleportTemplateRecord>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            int id = GetInt(r, "teleport_id");
            if (id <= 0) continue;
            dict[id] = new TeleportTemplateRecord(id, GetString(r, "name_key"), GetInt(r, "map_id"), GetFloat(r, "pos_x"), GetFloat(r, "pos_y"), GetFloat(r, "pos_z"));
        }
        return dict.ToFrozenDictionary();
    }

    private FrozenDictionary<int, LevelProgressionRecord> LoadLevels()
    {
        using Stream? stream = OpenCatalogStream("levels.json");
        if (stream is null) return FrozenDictionary<int, LevelProgressionRecord>.Empty;
        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<int, LevelProgressionRecord>.Empty;
        var dict = new Dictionary<int, LevelProgressionRecord>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            int lvl = GetInt(r, "level");
            if (lvl <= 0) continue;
            dict[lvl] = new LevelProgressionRecord(lvl, GetLong(r, "exp_threshold"), GetInt(r, "stat_points"), GetInt(r, "skill_trait_points"), GetInt(r, "max_contracts"), GetInt(r, "max_item_contracts"), GetInt(r, "hp_max"), GetInt(r, "cost_max"), GetInt(r, "attack_rating"));
        }
        return dict.ToFrozenDictionary();
    }

    private FrozenDictionary<int, SocialTemplateRecord> LoadSocial()
    {
        using Stream? stream = OpenCatalogStream("social.json");
        if (stream is null) return FrozenDictionary<int, SocialTemplateRecord>.Empty;
        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return FrozenDictionary<int, SocialTemplateRecord>.Empty;
        var dict = new Dictionary<int, SocialTemplateRecord>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            int id = GetInt(r, "social_id");
            if (id <= 0) continue;
            dict[id] = new SocialTemplateRecord(id, GetString(r, "name_key"), GetString(r, "kind"), GetString(r, "sub_type"), GetInt(r, "duration_ms"), GetInt(r, "max_members"));
        }
        return dict.ToFrozenDictionary();
    }

    private IReadOnlyList<NoticeboardProductRecord> LoadNoticeboardProducts()
    {
        using Stream? stream = OpenCatalogStream("noticeboard_products.json");
        if (stream is null) return [];
        using JsonDocument doc = JsonDocument.Parse(stream);
        if (!TryGetRecordsArray(doc.RootElement, out JsonElement records)) return [];
        var list = new List<NoticeboardProductRecord>(records.GetArrayLength());
        foreach (JsonElement r in records.EnumerateArray())
        {
            uint productId = GetUInt(r, "product_id");
            if (productId == 0) continue;

            var items = new List<NoticeboardProductItem>();
            if (r.TryGetProperty("items", out JsonElement itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement i in itemsEl.EnumerateArray())
                {
                    items.Add(new NoticeboardProductItem(GetUInt(i, "item_id"), GetUInt(i, "count")));
                }
            }

            var prices = new List<NoticeboardProductPrice>();
            if (r.TryGetProperty("prices", out JsonElement pricesEl) && pricesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement p in pricesEl.EnumerateArray())
                {
                    prices.Add(new NoticeboardProductPrice(GetUInt(p, "kind"), GetULong(p, "value"), GetUInt(p, "flag"), GetULong(p, "currency_guid")));
                }
            }

            (uint, ulong)? limit = r.TryGetProperty("limit", out JsonElement limitEl) && limitEl.ValueKind == JsonValueKind.Object
                ? (GetUInt(limitEl, "kind"), GetULong(limitEl, "value"))
                : null;
            (ulong, ulong)? cost = r.TryGetProperty("cost", out JsonElement costEl) && costEl.ValueKind == JsonValueKind.Object
                ? (GetULong(costEl, "currency_guid"), GetULong(costEl, "amount"))
                : null;

            NoticeboardProductStock? stock = null;
            if (r.TryGetProperty("stock", out JsonElement stockEl) && stockEl.ValueKind == JsonValueKind.Object)
            {
                bool hasReset = stockEl.TryGetProperty("reset", out JsonElement resetEl) && resetEl.ValueKind == JsonValueKind.Object;
                stock = new NoticeboardProductStock(
                    GetUInt(stockEl, "kind"),
                    GetUInt(stockEl, "counter_flag"),
                    GetUInt(stockEl, "remaining"),
                    GetUInt(stockEl, "maximum"),
                    hasReset,
                    hasReset ? GetUInt(resetEl, "reset_type") : 0u,
                    hasReset ? GetLong(resetEl, "next_reset_unix") : 0L);
            }

            list.Add(new NoticeboardProductRecord(
                productId,
                items,
                GetLong(r, "time_8_unix"),
                GetLong(r, "time_9_unix"),
                GetLong(r, "time_10_unix"),
                prices,
                limit,
                cost,
                stock));
        }

        return list;
    }

    private static bool TryGetRecordsArray(JsonElement root, out JsonElement records)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("records", out records) &&
            records.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        if (root.ValueKind == JsonValueKind.Array)
        {
            records = root;
            return true;
        }

        records = default;
        return false;
    }

    private static int GetInt(JsonElement obj, string prop, int fallback = 0) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v) ? v : fallback;

    private static int? GetNullableInt(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v) ? v : null;

    private static uint GetUInt(JsonElement obj, string prop, uint fallback = 0) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetUInt32(out uint v) ? v : fallback;

    private static ulong GetULong(JsonElement obj, string prop, ulong fallback = 0) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetUInt64(out ulong v) ? v : fallback;

    private static long GetLong(JsonElement obj, string prop, long fallback = 0) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v) ? v : fallback;

    private static float GetFloat(JsonElement obj, string prop, float fallback = 0f) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetSingle(out float v) ? v : fallback;

    private static bool GetBool(JsonElement obj, string prop, bool fallback = false) =>
        obj.TryGetProperty(prop, out JsonElement el) && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
            ? el.GetBoolean()
            : fallback;

    private static string GetString(JsonElement obj, string prop, string fallback = "") =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String ? (el.GetString() ?? fallback) : fallback;

    private static string BuildNormalizedTimingJson(
        float skillDelaySec, float hitDelaySec, int castTimeMs, int hitFrameMs, int animationDurationMs, int timerAMs, int hitTimeMs, int globalCooldownMs)
    {
        if (skillDelaySec <= 0f && hitDelaySec <= 0f && castTimeMs <= 0 && hitFrameMs <= 0 && timerAMs <= 0 && hitTimeMs <= 0)
        {
            return "{}";
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{{\"skill_delay\":{skillDelaySec:0.####},\"hit_delay\":{hitDelaySec:0.####},\"cast_time_ms\":{castTimeMs},\"hit_frame_ms\":{hitFrameMs},\"animation_duration_ms\":{animationDurationMs},\"timer_a_ms\":{timerAMs},\"hit_time_ms\":{hitTimeMs},\"global_cooldown_ms\":{globalCooldownMs}}}");
    }

    private static string? ResolveDevOverrideDir(string? configuredDir, bool isDevelopment)
    {
        if (!string.IsNullOrWhiteSpace(configuredDir))
        {
            string full = Path.GetFullPath(configuredDir);
            if (Directory.Exists(full)) return full;
        }

        if (!isDevelopment) return null;

        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            DirectoryInfo? dir = new(start);
            for (int depth = 0; depth < 8 && dir is not null; depth++)
            {
                string candidate = Path.Combine(dir.FullName, "tools", "data");
                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "skills.json")))
                {
                    return Path.GetFullPath(candidate);
                }

                dir = dir.Parent;
            }
        }

        return null;
    }

    private static string? ResolveDiskLocalizationPath()
    {
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            DirectoryInfo? dir = new(start);
            for (int depth = 0; depth < 8 && dir is not null; depth++)
            {
                string c1 = Path.Combine(dir.FullName, "data", "probe_out", "localization.json");
                if (File.Exists(c1)) return c1;
                string c2 = Path.Combine(dir.FullName, "data", "client_dump", "localization.json");
                if (File.Exists(c2)) return c2;
                dir = dir.Parent;
            }
        }

        return null;
    }
}
