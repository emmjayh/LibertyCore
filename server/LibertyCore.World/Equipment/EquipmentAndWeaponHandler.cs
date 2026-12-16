using System.Threading.Channels;
using Google.Protobuf;
using LibertyCore.Shared.Packets;
using LibertyCore.Shared.Persistence;
using LibertyCore.Shared.Protocol;
using LibertyCore.World.Combat;
using LibertyCore.World.Networking;
using Microsoft.Extensions.Logging;

namespace LibertyCore.World.Handlers;

/// <summary>
/// Per-weapon <c>kDefenseAction</c> ('Q') binding extracted from <c>ClientXml/SkillSet/Weapon_*.json</c>
/// and PostgreSQL <c>skill_sets</c>.
/// </summary>
public readonly record struct WeaponDefenseSkillBinding(
    string WeaponCategory,
    uint BaseSkillId,
    uint ActiveVariantSkillId,
    string SkillIdKey);

/// <summary>
/// Modular handler for equipment loadouts (0x1234683A), manual/auto weapon swaps (Y: 0x12344436 / 0x12347D81),
/// active SkillSet bar sync (0x12346878), weapon-specific Q defense bindings, and hotbar cooldown snapshots (0x12346F72).
/// </summary>
public sealed class EquipmentAndWeaponHandler(
    ILogger<EquipmentAndWeaponHandler> logger,
    IGameDataRepository? gameDataRepository = null)
{
    public const uint GreatswordAutoBaseId = 1897506892u;
    public const uint SecondaryAutoBaseId = 1895118858u;
    public const uint GreatswordDefenseBaseId = 1926432504u;
    public const uint GreatswordDefenseVariantId = 1936926228u;
    public const uint LongbowDefenseBaseId = 1926003110u;

    // Quick-slot cooldown FeatureIds by equipped weapon slot and kButton01..04 order (slots 1-4 vs slots 5-8).
    public static readonly int[] Slot0HotbarCooldownFeatureIds = [120, 122, 124, 128];
    public static readonly int[] Slot1HotbarCooldownFeatureIds = [140, 142, 148, 152];
    public static readonly int[] HotbarCooldownFeatureIds = [148, 152, 142, 140, 120, 124, 122, 128, 118];

    public static int ResolveHotbarCooldownFeatureId(int weaponSlot, int buttonIndex)
    {
        int[] featureIds = weaponSlot == 1 ? Slot1HotbarCooldownFeatureIds : Slot0HotbarCooldownFeatureIds;
        return buttonIndex >= 0 && buttonIndex < featureIds.Length ? featureIds[buttonIndex] : 0;
    }

    private static readonly uint[] GreatswordLmbVariants = [1895908316u, 1896825994u, 1896694938u, 1897088176u];
    private static readonly uint[] SecondaryLmbVariants = [1895103854u, 1895046634u, 1894915604u];

    /// <summary>
    /// Verified per-weapon <c>kDefenseAction</c> ('Q') base SkillIds (<c>2 * defense_complex_guid</c>) extracted from
    /// <c>data/client_dump/.../ClientXml/SkillSet/Weapon_*.json</c> and PostgreSQL <c>skill_sets</c>.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, WeaponDefenseSkillBinding> DefaultWeaponDefenseBindings =
        new Dictionary<string, WeaponDefenseSkillBinding>(StringComparer.OrdinalIgnoreCase)
        {
            // Verified live 231357.pcapng ([131], [209], [682]): Greatsword Iron Point Parry (963216252 * 2 = 1926432504 -> 1936926228)
            ["Greatsword"] = new("Greatsword", GreatswordDefenseBaseId, GreatswordDefenseVariantId, "CM_SW2_CounterMove_ActionSkill_Slot_Hero"),
            // Verified ClientXml/SkillSet/Weapon_Bow.json (963001555 * 2 = 1926003110, Overtaker);
            // TODO: Unverified wire field — Longbow Q defense active variant SkillId not yet captured on wire.
            ["Longbow"] = new("Longbow", LongbowDefenseBaseId, 0u, "CM_BO_CounterMove_ActionSkill_Slot_Hero"),
            ["Crossbow"] = new("Crossbow", 1926919784u, 0u, "WP_CR_CR_S_ActionSkill_Defense_Hero"),
            ["Dagger"] = new("Dagger", 1926395150u, 0u, "CM_DA_CounterMove_ActionSkill_Guard_Hero"),
            ["Sword"] = new("Sword", 1926960256u, 0u, "CM_SW_CounterMove_ActionSkill_slot_Hero"),
            ["Staff"] = new("Staff", 1924210320u, 0u, "CM_ST_CounterMove_ActionSkill_slot_Hero"),
            ["Wand"] = new("Wand", 1925347310u, 0u, "CM_WA_CounterMove_ActionSkill_Defence"),
            ["Spear"] = new("Spear", 1926644064u, 0u, "WP_SP_CounterMove_ActionSkill"),
            ["Orb"] = new("Orb", 1959923632u, 0u, "WP_ORB_DefenseActionSkill"),
            ["Gauntlet"] = new("Gauntlet", 1881520210u, 0u, "CM_GT_CounterMove_ActionSkill_Slot")
        };

    public bool HandleWeaponSwap(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        uint triggerOpcode = WorldOpcodes.ZoneWeaponSwapRequestC2S)
    {
        if (!TutorialDirector.IsWeaponSwapUnlocked(session))
        {
            lock (session.SyncRoot)
            {
                session.ActiveWeaponSlot = 0;
            }

            logger.LogDebug(
                "World [C2S] WeaponSwap (0x{Req:X8}) ignored: Secondary weapon (Longbow) is locked until TutorialStage >= 2 (current={Stage}) on session {SessionId}.",
                triggerOpcode,
                session.TutorialStage,
                session.SessionId);
            return true;
        }

        int newWeaponSlot;
        HashSet<uint> hashesToEnd = [];
        bool hadActiveCast;
        lock (session.SyncRoot)
        {
            uint prevAutoBaseId = session.ActiveWeaponSlot == 1 ? 1895118858u : 1897506892u;
            uint prevPrimeSkillId = ResolveActivePrimeSkillId(session, gameDataRepository);
            hadActiveCast = session.PendingCastEndAtUtc is not null ||
                            session.ActiveCastSkillHash != 0u ||
                            session.ActiveCastSkillHashes.Count > 0 ||
                            session.PendingChargeSkillHash != 0u;
            foreach (uint h in session.ActiveCastSkillHashes)
            {
                if (h != 0u) hashesToEnd.Add(h);
            }
            if (session.ActiveCastSkillHash != 0u) hashesToEnd.Add(session.ActiveCastSkillHash);
            if (session.ActiveCastParentSkillId != 0u) hashesToEnd.Add(session.ActiveCastParentSkillId);
            if (session.PendingChargeSkillHash != 0u) hashesToEnd.Add(session.PendingChargeSkillHash);
            if (hadActiveCast)
            {
                hashesToEnd.Add(prevAutoBaseId);
                if (prevPrimeSkillId != 0u)
                {
                    hashesToEnd.Add(prevPrimeSkillId);
                }
            }

            session.ActiveCastSkillHash = 0u;
            session.ActiveCastParentSkillId = 0u;
            session.ActiveCastSkillHashes.Clear();
            session.PendingChargeSkillHash = 0u;
            session.PendingChargeSequence = 0;
            session.PendingChargeActionSlot3 = 0;
            session.PendingCastEndAtUtc = null;
            session.ActionLockUntilUtc = DateTimeOffset.MinValue;

            newWeaponSlot = session.ActiveWeaponSlot == 0 ? 1 : 0;
            session.ActiveWeaponSlot = newWeaponSlot;
            session.AutoAttackComboStep = 0;
            // Restart the encrypted-hotbar fallback order at button 1 for the newly active weapon.
        }

        if (hadActiveCast)
        {
            // Verified 210823.log (+413217ms -> +413683ms): swapping weapons ('Y') mid-cast cleared PendingCastEndAtUtc
            // without emitting 0x1234443B / 0x1234444A, leaving UE4 permanently stuck in "Skills pending".
            foreach (uint hash in hashesToEnd)
            {
                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZoneSkillInstanceEndNotifyS2C,
                    new ZoneSkillInstanceEndNotify { InstanceHash = hash, Flag2 = 0 }.ToByteArray()));
            }

            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneSkillCastEndNotifyS2C,
                new ZoneSkillCastEndNotify { EntityId = session.EntityId, Flag2 = 0 }.ToByteArray()));
        }

        EmitWeaponSwapBatch(session, newWeaponSlot, outboundWriter, DateTimeOffset.UtcNow);

        logger.LogInformation(
            "World [C2S] WeaponSwap (0x{Req:X8}) -> ActiveWeaponSlot={WeaponSlot} ({WeaponName}) on session {SessionId}.",
            triggerOpcode,
            newWeaponSlot,
            ResolveEquippedWeaponCategory(session, newWeaponSlot),
            session.SessionId);
        return true;
    }

    public void EmitWeaponSwapBatch(
        WorldSessionState session,
        int activeWeaponSlot,
        ChannelWriter<RawPacketFrame> outboundWriter,
        DateTimeOffset now)
    {
        ulong activeWeaponGuid = ResolveActiveWeaponVisualGuid(session, activeWeaponSlot);
        byte[] packedVisual = EncodePackedVarint(activeWeaponGuid);
        List<RawPacketFrame> swapBatch =
        [
            new RawPacketFrame(
                WorldOpcodes.ZoneWeaponVisualSync1S2C,
                new ZoneWeaponVisualSyncNotify { PackedVisualGuids = ByteString.CopyFrom(packedVisual) }.ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneWeaponVisualSync2S2C,
                new ZoneWeaponVisualSyncNotify { PackedVisualGuids = ByteString.CopyFrom(packedVisual) }.ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneActiveSkillBarNotifyS2C,
                BuildActiveSkillBar(session, unlockAll: session.CutsceneCompleted, hotbarOnly: true).ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneFeatureUnlockNotifyS2C,
                BuildFeatureCooldownSnapshot(session, HotbarCooldownFeatureIds, now).ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneWeaponSwapStatsS2C,
                BuildWeaponSwapStatsReply(session, activeWeaponSlot).ToByteArray()),
            // Retail 110200.pcapng [906]/[1045]: unlock input and confirm stance;
            // only emit 45_Tutorial_FI_WeaponSwap_00 step-end in Tutorial Zone 20202.
            new RawPacketFrame(
                WorldOpcodes.ZoneInputControlNotifyS2C,
                new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneTargetRelationNotifyS2C,
                new ZoneTargetRelationNotify { EntityId = session.EntityId, Flag2 = 2 }.ToByteArray())
        ];
        if (session.ZoneId == WorldPacketRouter.TutorialZoneId)
        {
            swapBatch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneTutorialStepEndNotifyS2C,
                new ZoneTutorialStepNotify { StepName = "45_Tutorial_FI_WeaponSwap_00" }.ToByteArray()));
            // Retail 110200.pcapng [1051] & [1150..1151]: mark 45_Tutorial_FI_WeaponSwap_00 completed.
            swapBatch.Add(TutorialDirector.BuildTutorialMilestoneSyncFrame(0x5A));
            TutorialDirector.AppendContentUnlock(swapBatch, TutorialDirector.WeaponSwapMilestoneDone, now, TutorialDirector.WeaponSwapMilestoneStart);
        }

        outboundWriter.TryWrite(new RawPacketFrame(
            WorldOpcodes.Lz4BatchS2C,
            Lz4BlockCodec.EncodeBatchedFrames([.. swapBatch])));
    }

    public string ResolveEquippedWeaponCategory(WorldSessionState session, int weaponSlot)
    {
        int equipSlot = weaponSlot == 1 ? 8 : 7;
        int templateId = session.Equipment.FirstOrDefault(e => e.EquipSlot == equipSlot)?.ItemTemplateId
            ?? (weaponSlot == 1 ? 20024002 : 20084002);

        if (gameDataRepository?.CachedCatalog is { Items: { Count: > 0 } items } &&
            items.TryGetValue(templateId, out ItemTemplateEntity? item) &&
            !string.IsNullOrWhiteSpace(item.WeaponType) &&
            DefaultWeaponDefenseBindings.ContainsKey(item.WeaponType))
        {
            return item.WeaponType;
        }

        return templateId switch
        {
            20084002 => "Greatsword",
            20024002 => "Longbow",
            _ => weaponSlot == 1 ? "Longbow" : "Greatsword"
        };
    }

    public static uint ResolveActivePrimeSkillId(WorldSessionState session, IGameDataRepository? gameDataRepository)
    {
        if (session.ZoneId == WorldPacketRouter.TutorialZoneId ||
            gameDataRepository?.CachedCatalog is not { Items.Count: > 0, SkillSets.Count: > 0 } catalog)
        {
            return 0u;
        }

        int equipSlot = session.ActiveWeaponSlot == 1 ? 8 : 7;
        int templateId = session.Equipment.FirstOrDefault(e => e.EquipSlot == equipSlot)?.ItemTemplateId
            ?? (session.ActiveWeaponSlot == 1 ? 20024002 : 20084002);

        string weaponCategory = catalog.Items.TryGetValue(templateId, out ItemTemplateEntity? item) &&
            !string.IsNullOrWhiteSpace(item.WeaponType) &&
            DefaultWeaponDefenseBindings.ContainsKey(item.WeaponType)
                ? item.WeaponType
                : templateId switch
                {
                    20084002 => "Greatsword",
                    20024002 => "Longbow",
                    _ => session.ActiveWeaponSlot == 1 ? "Longbow" : "Greatsword"
                };

        string skillSetId = weaponCategory switch
        {
            "Greatsword" => "Weapon_Sword2h",
            "Longbow" => "Weapon_Bow",
            _ => $"Weapon_{weaponCategory}"
        };

        foreach (SkillSetEntity entry in catalog.SkillSets)
        {
            if (entry.WireSkillHash > 0 &&
                entry.SkillSetId.Equals(skillSetId, StringComparison.OrdinalIgnoreCase) &&
                entry.SlotAffinity.Equals("kPrimeSkill", StringComparison.OrdinalIgnoreCase))
            {
                return unchecked((uint)entry.WireSkillHash);
            }
        }

        return 0u;
    }

    public static uint ResolveActiveDefenseSkillId(WorldSessionState session, IGameDataRepository? gameDataRepository)
    {
        int equipSlot = session.ActiveWeaponSlot == 1 ? 8 : 7;
        int templateId = session.Equipment.FirstOrDefault(e => e.EquipSlot == equipSlot)?.ItemTemplateId
            ?? (session.ActiveWeaponSlot == 1 ? 20024002 : 20084002);

        WorldTemplateCatalog? catalog = gameDataRepository?.CachedCatalog;
        string weaponCategory = catalog?.Items is { Count: > 0 } items &&
            items.TryGetValue(templateId, out ItemTemplateEntity? item) &&
            !string.IsNullOrWhiteSpace(item.WeaponType) &&
            DefaultWeaponDefenseBindings.ContainsKey(item.WeaponType)
                ? item.WeaponType
                : templateId switch
                {
                    20084002 => "Greatsword",
                    20024002 => "Longbow",
                    _ => session.ActiveWeaponSlot == 1 ? "Longbow" : "Greatsword"
                };

        uint defId = DefaultWeaponDefenseBindings.TryGetValue(weaponCategory, out WeaponDefenseSkillBinding binding)
            ? binding.BaseSkillId
            : GreatswordDefenseBaseId;

        if (catalog?.SkillSets is { Count: > 0 } skillSets)
        {
            string skillSetId = weaponCategory switch
            {
                "Greatsword" => "Weapon_Sword2h",
                "Longbow" => "Weapon_Bow",
                _ => $"Weapon_{weaponCategory}"
            };

            foreach (SkillSetEntity entry in skillSets)
            {
                if (entry.WireSkillHash > 0 &&
                    entry.SkillSetId.Equals(skillSetId, StringComparison.OrdinalIgnoreCase) &&
                    entry.SlotAffinity.Equals("kDefenseAction", StringComparison.OrdinalIgnoreCase))
                {
                    return unchecked((uint)entry.WireSkillHash);
                }
            }
        }

        return defId;
    }

    public WeaponDefenseSkillBinding ResolveActiveDefenseBinding(WorldSessionState session)
    {
        string weaponCategory = ResolveEquippedWeaponCategory(session, session.ActiveWeaponSlot);
        WeaponDefenseSkillBinding binding = DefaultWeaponDefenseBindings.TryGetValue(weaponCategory, out WeaponDefenseSkillBinding mapped)
            ? mapped
            : DefaultWeaponDefenseBindings["Greatsword"];

        if (gameDataRepository?.CachedCatalog?.SkillSets is { Count: > 0 } skillSets)
        {
            SkillSetEntity? dbDefense = skillSets.FirstOrDefault(s =>
                string.Equals(s.WeaponCategory, weaponCategory, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(s.SlotAffinity, "kDefenseAction", StringComparison.OrdinalIgnoreCase) ||
                 (s.DefenseComplexGuid > 0 && s.ComplexGuid == s.DefenseComplexGuid)));
            if (dbDefense is not null && dbDefense.WireSkillHash > 0)
            {
                binding = binding with
                {
                    BaseSkillId = unchecked((uint)dbDefense.WireSkillHash),
                    SkillIdKey = string.IsNullOrWhiteSpace(dbDefense.SkillIdKey) ? binding.SkillIdKey : dbDefense.SkillIdKey
                };
            }
        }

        return binding;
    }

    public ZoneActiveSkillBarNotify BuildActiveSkillBar(
        WorldSessionState session,
        bool unlockAll = false,
        bool hotbarOnly = false)
    {
        if (session.ZoneId != WorldPacketRouter.TutorialZoneId &&
            gameDataRepository?.CachedCatalog?.SkillSets is { Count: > 0 })
        {
            string slot0Cat = ResolveEquippedWeaponCategory(session, 0);
            string slot1Cat = ResolveEquippedWeaponCategory(session, 1);
            if (!slot0Cat.Equals("Greatsword", StringComparison.OrdinalIgnoreCase) ||
                !slot1Cat.Equals("Longbow", StringComparison.OrdinalIgnoreCase))
            {
                return BuildDynamicOpenWorldSkillBar(session, slot0Cat, slot1Cat);
            }
        }

        uint activeAutoBaseId = session.ActiveWeaponSlot == 1 ? SecondaryAutoBaseId : GreatswordAutoBaseId;
        uint[] activeLmbChain = session.ActiveWeaponSlot == 1 ? SecondaryLmbVariants : GreatswordLmbVariants;
        uint activeComboVariant = activeLmbChain[session.AutoAttackComboStep % activeLmbChain.Length];

        WeaponDefenseSkillBinding activeDefense = ResolveActiveDefenseBinding(session);
        uint boundDefenseBaseId = activeDefense.ActiveVariantSkillId != 0u
            ? activeDefense.BaseSkillId
            : GreatswordDefenseBaseId;
        uint boundDefenseVariantId = activeDefense.ActiveVariantSkillId != 0u
            ? activeDefense.ActiveVariantSkillId
            : GreatswordDefenseVariantId;

        var msg = new ZoneActiveSkillBarNotify { PresetId = 1 };
        // Order deterministically by SlotIndex so the active weapon's kPrimeSkill (SlotIndex=1, LMB basic attack)
        // is ALWAYS serialized at entry index 0, followed by kButton01..04 (SlotIndex=2..5), secondary actives (6..9),
        // and kDefenseAction (SlotIndex=10, Q block), matching ClientXml/SkillSet/Weapon_*.xml and 231357.pcapng [209].
        IEnumerable<CharacterSkillEntity> orderedSkills = session.Skills
            .OrderBy(sk =>
            {
                uint id = unchecked((uint)sk.SkillId);
                if (id == activeAutoBaseId)
                {
                    return 0;
                }

                return sk.SlotIndex > 0 ? sk.SlotIndex : 1000;
            })
            .ThenBy(sk => sk.SkillId);

        foreach (CharacterSkillEntity sk in orderedSkills)
        {
            uint skillId = unchecked((uint)sk.SkillId);
            bool isActiveWeaponAuto = skillId == activeAutoBaseId;
            bool isInactiveWeaponAuto = (skillId == GreatswordAutoBaseId || skillId == SecondaryAutoBaseId) && !isActiveWeaponAuto;
            if (isInactiveWeaponAuto)
            {
                continue;
            }

            bool isGreatswordOffensiveSkill = skillId is 1897769536u or 1898032096u or 1898294348u or 1898819232u;
            bool isSecondaryOffensiveSkill = skillId is 1891454478u or 1894071908u or 1894858088u or 1895119842u;
            bool isBoundDefenseSkill = skillId == boundDefenseBaseId;

            if (hotbarOnly && !isActiveWeaponAuto && !isGreatswordOffensiveSkill && !isSecondaryOffensiveSkill && !isBoundDefenseSkill)
            {
                // Verified 231357.pcapng ([209], [244], [1249]): weapon-swap 0x12346878 sends only the 10 active hotbar skills (138-154B).
                continue;
            }

            var entry = new ZoneActiveSkillEntry
            {
                SkillId = skillId,
                EquippedVariantOrFlag = isActiveWeaponAuto
                    ? activeComboVariant
                    : isBoundDefenseSkill
                        ? boundDefenseVariantId
                        : unchecked((uint)(sk.EquippedVariantId > 0 ? sk.EquippedVariantId : 1))
            };
            if (isActiveWeaponAuto)
            {
                entry.UnknownField3 = 1;
            }

            if (isBoundDefenseSkill && !TutorialDirector.IsDefenseBlockUnlocked(session))
            {
                // Retail tutorial: Q Defense Block (1926432504) stays locked (UnknownField6=6) on Boss 1 until Boss 2 spawns.
                entry.UnknownField6 = 6;
            }
            else if (unlockAll)
            {
                if (session.ActiveWeaponSlot == 1 && isGreatswordOffensiveSkill)
                {
                    entry.UnknownField6 = 6;
                }
                else if (session.ActiveWeaponSlot == 0 && isSecondaryOffensiveSkill)
                {
                    entry.UnknownField6 = 6;
                }
                else if (session.ZoneId != WorldPacketRouter.TutorialZoneId &&
                         ((session.ActiveWeaponSlot == 0 && isGreatswordOffensiveSkill) ||
                          (session.ActiveWeaponSlot == 1 && isSecondaryOffensiveSkill)))
                {
                    // Verified [30] in captures/kastleton.pcapng: field #4 = 1 highlights active main weapon skills.
                    entry.ActiveWeaponGlow = 1;
                }
            }
            else if (sk.Flags != 0 && !isBoundDefenseSkill)
            {
                entry.UnknownField6 = sk.Flags;
            }

            msg.Entries.Add(entry);
        }

        return msg;
    }

    private ZoneActiveSkillBarNotify BuildDynamicOpenWorldSkillBar(
        WorldSessionState session,
        string slot0Category,
        string slot1Category)
    {
        (uint slot0Prime, List<uint> slot0Buttons, uint slot0Def) = ResolveWeaponHotbarFromCatalog(slot0Category);
        (uint slot1Prime, List<uint> slot1Buttons, uint slot1Def) = ResolveWeaponHotbarFromCatalog(slot1Category);

        uint activePrime = session.ActiveWeaponSlot == 1 ? slot1Prime : slot0Prime;
        uint activeDef = session.ActiveWeaponSlot == 1 ? slot1Def : slot0Def;

        var msg = new ZoneActiveSkillBarNotify { PresetId = 1 };
        if (activePrime != 0u)
        {
            msg.Entries.Add(new ZoneActiveSkillEntry
            {
                SkillId = activePrime,
                EquippedVariantOrFlag = ResolveCatalogVariantId(activePrime),
                UnknownField3 = 1
            });
        }

        foreach (uint btnId in slot0Buttons)
        {
            msg.Entries.Add(new ZoneActiveSkillEntry
            {
                SkillId = btnId,
                EquippedVariantOrFlag = ResolveCatalogVariantId(btnId),
                ActiveWeaponGlow = session.ActiveWeaponSlot == 0 ? 1 : 0,
                UnknownField6 = session.ActiveWeaponSlot == 1 ? 6 : 0
            });
        }

        foreach (uint btnId in slot1Buttons)
        {
            msg.Entries.Add(new ZoneActiveSkillEntry
            {
                SkillId = btnId,
                EquippedVariantOrFlag = ResolveCatalogVariantId(btnId),
                ActiveWeaponGlow = session.ActiveWeaponSlot == 1 ? 1 : 0,
                UnknownField6 = session.ActiveWeaponSlot == 0 ? 6 : 0
            });
        }

        if (activeDef != 0u)
        {
            msg.Entries.Add(new ZoneActiveSkillEntry
            {
                SkillId = activeDef,
                EquippedVariantOrFlag = ResolveCatalogVariantId(activeDef),
                UnknownField6 = 0
            });
        }

        return msg;
    }

    /// <summary>
    /// Retail 0x12346878 field #2 (EquippedVariantOrFlag) for an active skill is the skill's <c>TLSkill</c> variant wire ID
    /// (<c>2 * skills.json skill_id</c> of its <c>SkillSet</c> <c>skill_id_key</c>), e.g. GS 1897769536 -> 1912351328,
    /// Staff kButton01 1896555636 -> 2*968087134. Using literal 1 leaves the slot unresolved/hidden in the client HUD.
    /// </summary>
    private uint ResolveCatalogVariantId(uint wireSkillHash)
    {
        if (wireSkillHash == 0u)
        {
            return 1u;
        }

        uint variant = SkillCatalogResolver.ResolveVariantWireHash(gameDataRepository?.CachedCatalog, wireSkillHash);
        return variant != wireSkillHash ? variant : 1u;
    }

    /// <summary>
    /// Classless Open-World (Zone 20212) skill learning: ensures every skill from <c>skill_sets.json</c>
    /// (<c>PrimeSkillId</c>, <c>Button01..04</c>, <c>DefenseSkillId</c>) for both currently equipped weapons
    /// is present in <see cref="WorldSessionState.Skills"/> so <c>ZoneSkillListNotifyS2C</c> and
    /// <c>ZoneSkillSummaryListNotifyS2C</c> unlock them in TL.exe. Leaves Tutorial (Zone 20202) untouched.
    /// </summary>
    public int EnsureEquippedWeaponSkillsLearned(WorldSessionState session)
    {
        if (session.ZoneId == WorldPacketRouter.TutorialZoneId ||
            gameDataRepository?.CachedCatalog?.SkillSets is not { Count: > 0 })
        {
            return 0;
        }

        var existing = new HashSet<uint>();
        var updated = new List<CharacterSkillEntity>(session.Skills.Count + 12);
        foreach (CharacterSkillEntity sk in session.Skills)
        {
            existing.Add(unchecked((uint)sk.SkillId));
            updated.Add(sk);
        }

        int added = 0;
        for (int slot = 0; slot <= 1; slot++)
        {
            string category = ResolveEquippedWeaponCategory(session, slot);
            (uint primeId, List<uint> buttons, uint defId) = ResolveWeaponHotbarFromCatalog(category);

            void TryLearn(uint hash)
            {
                if (hash == 0u || !existing.Add(hash))
                {
                    return;
                }

                updated.Add(new CharacterSkillEntity
                {
                    CharacterId = (long)session.CharacterId,
                    SkillId = unchecked((int)hash),
                    SkillLevel = 1
                });
                added++;
            }

            TryLearn(primeId);
            foreach (uint btn in buttons)
            {
                TryLearn(btn);
            }
            TryLearn(defId);
        }

        if (added > 0)
        {
            session.Skills = updated;
        }

        return added;
    }

    public (uint PrimeSkillId, List<uint> ButtonSkillIds, uint DefenseSkillId) ResolveWeaponHotbarFromCatalog(string weaponCategory)
    {
        string skillSetId = weaponCategory switch
        {
            "Greatsword" => "Weapon_Sword2h",
            "Longbow" => "Weapon_Bow",
            _ => $"Weapon_{weaponCategory}"
        };

        uint primeId = 0u;
        var buttons = new List<uint>();
        var seenButtons = new HashSet<uint>();
        uint defId = DefaultWeaponDefenseBindings.TryGetValue(weaponCategory, out WeaponDefenseSkillBinding binding)
            ? binding.BaseSkillId
            : GreatswordDefenseBaseId;

        IReadOnlyList<SkillSetEntity>? skillSets = gameDataRepository?.CachedCatalog?.SkillSets;
        if (skillSets is not null)
        {
            string[] buttonAffinities = ["kButton01", "kButton02", "kButton03", "kButton04"];
            foreach (SkillSetEntity entry in skillSets)
            {
                if (!entry.SkillSetId.Equals(skillSetId, StringComparison.OrdinalIgnoreCase) || entry.WireSkillHash <= 0)
                {
                    continue;
                }

                uint hash = unchecked((uint)entry.WireSkillHash);
                if (entry.SlotAffinity.Equals("kPrimeSkill", StringComparison.OrdinalIgnoreCase) && primeId == 0u)
                {
                    primeId = hash;
                }
                else if (entry.SlotAffinity.Equals("kDefenseAction", StringComparison.OrdinalIgnoreCase))
                {
                    defId = hash;
                }
            }

            foreach (string aff in buttonAffinities)
            {
                foreach (SkillSetEntity entry in skillSets)
                {
                    if (!entry.SkillSetId.Equals(skillSetId, StringComparison.OrdinalIgnoreCase) ||
                        entry.WireSkillHash <= 0 ||
                        !entry.SlotAffinity.Equals(aff, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    uint hash = unchecked((uint)entry.WireSkillHash);
                    if (seenButtons.Add(hash))
                    {
                        buttons.Add(hash);
                        break;
                    }
                }
            }
        }

        return (primeId, buttons, defId);
    }

    public static ZoneTutorialFeatureUnlockNotify BuildFeatureCooldownSnapshot(
        WorldSessionState session,
        int[] featureIds,
        DateTimeOffset now)
    {
        var msg = new ZoneTutorialFeatureUnlockNotify();
        lock (session.SyncRoot)
        {
            foreach (int id in featureIds)
            {
                var entry = new ZoneFeatureUnlockEntry { FeatureId = id };
                if (session.ActiveFeatureCooldowns.TryGetValue(id, out (int DurationMs, DateTimeOffset ExpiresAtUtc) cd))
                {
                    int remainingMs = (int)Math.Ceiling((cd.ExpiresAtUtc - now).TotalMilliseconds);
                    if (remainingMs > 0)
                    {
                        // Retail 110200.pcapng: 0x12346F72 DurationMs / RemainingMs are zigzag-encoded (2 * realMs).
                        entry.DurationMs = cd.DurationMs * 2;
                        entry.RemainingMs = remainingMs * 2;
                    }
                    else
                    {
                        session.ActiveFeatureCooldowns.Remove(id);
                    }
                }

                msg.Entries.Add(entry);
            }
        }

        return msg;
    }

    public static ZoneReadyStatsReply BuildWeaponSwapStatsReply(WorldSessionState session, int activeWeaponSlot)
    {
        bool isSecondary = activeWeaponSlot == 1;
        int maxHp = session.MaxHp > 0 ? session.MaxHp : 5562;
        int maxMp = session.MaxMp > 0 ? session.MaxMp : 3000;
        var reply = new ZoneReadyStatsReply
        {
            Container = new ZoneReadyStatsContainer
            {
                Stats = new ZonePlayerStatsDelta
                {
                    MaxHp = new ZoneStatIntValue { Value = maxHp },
                    HpRegen = new ZoneStatIntValue { Value = 404900 },
                    CurrentMp = new ZoneStatIntValue { Value = session.CurrentMp },
                    LevelSummary = new ZonePlayerLevelSummary
                    {
                        Summary = new ZonePlayerLevelValue { Id = 12, Value = isSecondary ? 804 : 3344 },
                        Tier = isSecondary ? 3 : 5
                    },
                    Entries =
                    {
                        new ZoneStatEntry { StatId = 5, BaseValue = 4, BonusA = isSecondary ? 96 : 60, TotalValue = isSecondary ? 100 : 64 },
                        new ZoneStatEntry { StatId = 7, BonusA = isSecondary ? 32 : 66, TotalValue = isSecondary ? 32 : 66 },
                        new ZoneStatEntry { StatId = 10, BonusA = 1350, TotalValue = 1350 },
                        new ZoneStatEntry
                        {
                            StatId = 12,
                            BonusA = isSecondary ? 3200 : 770,
                            BonusB = isSecondary ? 144 : 34,
                            TotalValue = isSecondary ? 3344 : 804
                        },
                        new ZoneStatEntry { StatId = 16, BaseValue = 30000, BonusA = 374900, TotalValue = 404900 },
                        new ZoneStatEntry { StatId = 28, BaseValue = maxMp, TotalValue = maxMp },
                        new ZoneStatEntry { StatId = 208 }
                    }
                },
                Empty7 = ByteString.Empty
            }
        };

        // Verified 121929.pcapng ([250]/[257]/[261]) & 110200.pcapng (+108218ms):
        // Secondary weapon (Longbow, slot 1) sets Flag5 = 2; Primary weapon (Greatsword, slot 0) omits both Flag5 and Flag6.
        if (isSecondary)
        {
            reply.Flag5 = 2;
        }

        return reply;
    }

    public static ulong ResolveActiveWeaponVisualGuid(WorldSessionState session, int activeWeaponSlot)
    {
        int equipSlot = activeWeaponSlot == 1 ? 8 : 7;
        long? guid = session.Equipment.FirstOrDefault(x => x.EquipSlot == equipSlot)?.ItemGuid;
        if (guid is > 0)
        {
            return (ulong)guid.Value;
        }

        return (ulong)(session.Equipment.Count > 0 ? session.Equipment[^1].ItemGuid : 2892951727577603710L);
    }

    private static byte[] EncodePackedVarint(ulong value)
    {
        using var ms = new MemoryStream(12);
        using (var cos = new CodedOutputStream(ms, leaveOpen: true))
        {
            cos.WriteUInt64(value);
        }
        return ms.ToArray();
    }

    public static ZoneEquipmentLoadoutNotify BuildEquipmentLoadout(WorldSessionState session)
    {
        ulong FindGuid(int slot) => (ulong)(session.Equipment.FirstOrDefault(x => x.EquipSlot == slot)?.ItemGuid ?? 0L);

        var body = new ZoneEquipmentLoadoutBody
        {
            Weapon1 = new ZoneEquippedItemRef { ItemGuid = FindGuid(7) },
            Weapon2 = new ZoneEquippedItemRef { ItemGuid = FindGuid(8) },
            Armor11 = new ZoneEquippedItemRef { ItemGuid = FindGuid(11) },
            Armor12 = new ZoneEquippedItemRef { ItemGuid = FindGuid(12) },
            Armor13 = new ZoneEquippedItemRef { ItemGuid = FindGuid(13) },
            Armor14 = new ZoneEquippedItemRef { ItemGuid = FindGuid(14) }
        };

        int[] slotFlags = [16, 0, 34, 2, 20, 22, 24, 26, 4, 8, 12, 10, 14, 6, 28];
        int[] presetFlags = [0, 2, 4];
        foreach (int sf in slotFlags)
        {
            foreach (int pf in presetFlags)
            {
                body.PresetHeaders.Add(new ZoneEquipmentPresetHeader { SlotFlag = sf, PresetFlag = pf });
            }
        }

        return new ZoneEquipmentLoadoutNotify { Body = body };
    }
}
