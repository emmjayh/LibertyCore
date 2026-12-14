using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading.Channels;
using Google.Protobuf;
using LibertyCore.Shared.Ipc;
using LibertyCore.Shared.Packets;
using LibertyCore.Shared.Persistence;
using LibertyCore.Shared.Protocol;
using LibertyCore.Shared.World;
using LibertyCore.World.Handlers;
using LibertyCore.World.Simulation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LibertyCore.World.Networking;


public sealed partial class WorldPacketRouter
{
    private static ZonePlayerStats BuildPlayerStats(WorldSessionState session)
    {
        int maxHp = session.MaxHp > 0 ? session.MaxHp : 5562;
        int currentHp = session.CurrentHp > 0 ? Math.Min(session.CurrentHp, maxHp) : maxHp;
        int maxMp = session.MaxMp > 0 ? session.MaxMp : 3000;
        int currentMp = session.CurrentMp >= 0 ? Math.Min(session.CurrentMp, maxMp) : maxMp;
        int maxStamina = session.MaxStamina > 0 ? session.MaxStamina : 200;
        int currentStamina = session.CurrentStamina > 0 ? Math.Min(session.CurrentStamina, maxStamina) : maxStamina;

        var stats = new ZonePlayerStats
        {
            MaxHp = maxHp,
            LifeState = 2,
            CurrentHp = currentHp,
            CurrentMp = currentMp,
            CurrentStamina = currentStamina,
            LevelSummary = new ZonePlayerLevelSummary
            {
                Summary = new ZonePlayerLevelValue { Id = 12, Value = 3344 },
                Tier = 5
            },
            BaseCaps =
            {
                new ZoneStatCap { StatId = 1, Value = 20 },
                new ZoneStatCap { StatId = 2, Value = 20 },
                new ZoneStatCap { StatId = 3, Value = 20 },
                new ZoneStatCap { StatId = 4, Value = 20 },
                new ZoneStatCap { StatId = 253, Value = 20 }
            }
        };

        var entries = new Dictionary<int, ZoneStatEntry>
        {
            [1] = new() { StatId = 1, BaseValue = 20, TotalValue = 20 },
            [2] = new() { StatId = 2, BaseValue = 20, TotalValue = 20 },
            [3] = new() { StatId = 3, BaseValue = 20, TotalValue = 20 },
            [4] = new() { StatId = 4, BaseValue = 20, TotalValue = 20 },
            [5] = new() { StatId = 5, BaseValue = 4, BonusA = 60, TotalValue = 64 },
            [6] = new() { StatId = 6, BaseValue = 4, TotalValue = 4 },
            [7] = new() { StatId = 7, BonusA = 66, TotalValue = 66 },
            [10] = new() { StatId = 10, BonusA = 1350, TotalValue = 1350 },
            [12] = new() { StatId = 12, BonusA = 770, BonusB = 34, TotalValue = 804 },
            [13] = new() { StatId = 13, BonusB = 900, TotalValue = 900 },
            [14] = maxHp == 5562
                ? new ZoneStatEntry { StatId = 14, BaseValue = 3000, BonusA = 2370, BonusB = 192, TotalValue = 5562 }
                : new ZoneStatEntry { StatId = 14, BaseValue = maxHp, TotalValue = maxHp },
            [15] = new() { StatId = 15, BonusB = 720, TotalValue = 720 },
            [16] = new() { StatId = 16, BaseValue = 30000, BonusA = 374900, TotalValue = 404900 },
            [20] = new() { StatId = 20, BonusA = 454, TotalValue = 454 },
            [21] = new() { StatId = 21, BonusA = 444, TotalValue = 444 },
            [24] = new() { StatId = 24, BaseValue = 466, TotalValue = 466 },
            [28] = new() { StatId = 28, BaseValue = maxMp, TotalValue = maxMp },
            [29] = new() { StatId = 29, BaseValue = 580000, BonusB = 50000, TotalValue = 630000 },
            [33] = new() { StatId = 33, BaseValue = 1000, BonusB = 600, TotalValue = 1600 },
            [34] = new() { StatId = 34, BaseValue = 1000, BonusB = 600, TotalValue = 1600 },
            [35] = new() { StatId = 35, BaseValue = 1000, BonusB = 600, TotalValue = 1600 },
            [45] = new() { StatId = 45, BaseValue = 1000, TotalValue = 1000 },
            [46] = new() { StatId = 46, BaseValue = 1000, TotalValue = 1000 },
            [47] = new() { StatId = 47, BaseValue = 1000, TotalValue = 1000 },
            [48] = new() { StatId = 48, BaseValue = 400, BonusB = 400, TotalValue = 800 },
            [49] = new() { StatId = 49, BaseValue = 400, BonusB = 400, TotalValue = 800 },
            [50] = new() { StatId = 50, BaseValue = 400, BonusB = 400, TotalValue = 800 },
            [95] = new() { StatId = 95, BonusB = 900, TotalValue = 900 },
            [117] = new() { StatId = 117, BaseValue = 4000, TotalValue = 4000 },
            [119] = new() { StatId = 119, BaseValue = 4000, TotalValue = 4000 },
            [121] = new() { StatId = 121, BaseValue = 4000, TotalValue = 4000 },
            [123] = new() { StatId = 123, BaseValue = 4000, TotalValue = 4000 },
            [125] = new() { StatId = 125, BaseValue = 4000, TotalValue = 4000 },
            [127] = new() { StatId = 127, BaseValue = 4000, TotalValue = 4000 },
            [129] = new() { StatId = 129, BaseValue = 4000, TotalValue = 4000 },
            [131] = new() { StatId = 131, BaseValue = 4000, TotalValue = 4000 },
            [168] = new() { StatId = 168, BaseValue = 1200, TotalValue = 1200 },
            [189] = new() { StatId = 189, BonusB = 8000, TotalValue = 8000 },
            [199] = new() { StatId = 199, BaseValue = 60000, TotalValue = 60000 },
            [200] = new() { StatId = 200, BaseValue = maxStamina, TotalValue = maxStamina },
            [201] = new() { StatId = 201, BaseValue = 80000, TotalValue = 80000 },
            [253] = new() { StatId = 253, BaseValue = 20, TotalValue = 20 },
            [282] = new() { StatId = 282, BonusB = (int)MathF.Round(session.MoveSpeed), TotalValue = (int)MathF.Round(session.MoveSpeed) },
            [288] = new() { StatId = 288, BaseValue = 20000, BonusB = 1200, TotalValue = 21200 }
        };

        for (int id = 1; id <= 292; id++)
        {
            if (id is >= 177 and <= 180)
            {
                continue;
            }

            stats.Entries.Add(entries.TryGetValue(id, out ZoneStatEntry? populated)
                ? populated
                : new ZoneStatEntry { StatId = id });
        }

        return stats;
    }

    private static ZonePlayerStatsUpdate BuildStatsDeltaVitalsA(WorldSessionState session) => new()
    {
        Delta = new ZonePlayerStatsDelta
        {
            MaxHp = new ZoneStatIntValue { Value = session.MaxHp },
            HpRegen = new ZoneStatIntValue { Value = 404900 },
            CurrentMp = new ZoneStatIntValue { Value = session.CurrentMp },
            MpRegen = new ZoneStatIntValue { Value = 630000 },
            CurrentStamina = new ZoneStatIntValue { Value = session.CurrentStamina },
            StaminaRegen = new ZoneStatIntValue { Value = 80000 },
            LevelSummary = new ZonePlayerLevelSummary
            {
                Summary = new ZonePlayerLevelValue { Id = 12, Value = session.ActiveWeaponSlot == 1 ? 804 : 3344 },
                Tier = session.ActiveWeaponSlot == 1 ? 3 : 5
            },
            Entries =
            {
                new ZoneStatEntry { StatId = 14, BaseValue = session.MaxHp, TotalValue = session.MaxHp },
                new ZoneStatEntry { StatId = 28, BaseValue = session.MaxMp, TotalValue = session.MaxMp },
                new ZoneStatEntry { StatId = 200, BaseValue = session.MaxStamina, TotalValue = session.MaxStamina }
            }
        },
        UnknownField2 = ByteString.Empty
    };

    private static ZonePlayerStatsUpdate BuildStatsDeltaVitalsB(WorldSessionState session) => new()
    {
        Delta = new ZonePlayerStatsDelta
        {
            HpStateOrCurrent = new ZoneStatIntValue { Value = session.CurrentHp & ~1 },
            CurrentHp = new ZoneStatIntValue { Value = session.CurrentHp & ~1 },
            LevelSummary = new ZonePlayerLevelSummary
            {
                Summary = new ZonePlayerLevelValue { Id = 12, Value = 3344 },
                Tier = 5
            },
            Entries =
            {
                new ZoneStatEntry { StatId = 51, BonusB = 30, TotalValue = 30 },
                new ZoneStatEntry { StatId = 52, BonusB = 30, TotalValue = 30 },
                new ZoneStatEntry { StatId = 53, BonusB = 1000, TotalValue = 1000 },
                new ZoneStatEntry { StatId = 54, BonusB = 1000, TotalValue = 1000 },
                new ZoneStatEntry { StatId = 55, BonusB = 1000, TotalValue = 1000 },
                new ZoneStatEntry { StatId = 59, BonusB = 1000, TotalValue = 1000 },
                new ZoneStatEntry { StatId = 60, BonusB = 1000, TotalValue = 1000 },
                new ZoneStatEntry { StatId = 61, BonusB = 1000, TotalValue = 1000 },
                new ZoneStatEntry { StatId = 181, BonusB = 20000, TotalValue = 20000 },
                new ZoneStatEntry { StatId = 182, BonusB = 20000, TotalValue = 20000 }
            }
        },
        UnknownField2 = ByteString.Empty
    };

    private static ZonePlayerStatsUpdate BuildStatsDeltaVitalsC(WorldSessionState session) => new()
    {
        Delta = new ZonePlayerStatsDelta
        {
            HpStateOrCurrent = new ZoneStatIntValue { Value = session.CurrentHp & ~1 },
            CurrentHp = new ZoneStatIntValue { Value = session.CurrentHp & ~1 },
            CurrentMp = new ZoneStatIntValue { Value = session.CurrentMp },
            CurrentStamina = new ZoneStatIntValue { Value = session.CurrentStamina },
            LevelSummary = new ZonePlayerLevelSummary
            {
                Summary = new ZonePlayerLevelValue { Id = 12, Value = session.ActiveWeaponSlot == 1 ? 804 : 3344 },
                Tier = session.ActiveWeaponSlot == 1 ? 3 : 5
            },
            Entries =
            {
                new ZoneStatEntry { StatId = 28, BaseValue = session.MaxMp, TotalValue = session.MaxMp },
                new ZoneStatEntry { StatId = 200, BaseValue = session.MaxStamina, TotalValue = session.MaxStamina }
            }
        },
        UnknownField2 = ByteString.Empty
    };

    private static ZonePlayerAppearanceNotify BuildAppearanceNotify(WorldSessionState session, GateTimestamp? timestamp = null) => new()
    {
        Transform = new WorldTransform
        {
            Position = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
            Heading = session.Heading
        },
        TurnOrScale = 39.6f,
        UnknownField3 = 2,
        ActorStates =
        {
            new ZoneActorStateInline { StateHash = 1803970572u, EntityId = session.EntityId, SlotType = 2u, LifeMode = 2 },
            new ZoneActorStateInline { StateHash = 1883608798u, EntityId = session.EntityId, SlotType = 4u, LifeMode = 4 },
            new ZoneActorStateInline { StateHash = 1883534806u, EntityId = session.EntityId, SlotType = 4u, LifeMode = 6 },
            new ZoneActorStateInline { StateHash = 1881173758u, EntityId = session.EntityId, SlotType = 6u, LifeMode = 8 }
        },
        AppearanceBlob = ByteString.CopyFrom(session.AppearanceBlob),
        MoveSpeed = session.MoveSpeed,
        UnknownField17 = 4,
        UnknownField28 = 2,
        UnknownField30 = 1,
        UnknownField38 = new ZoneSlotTabEntry { TabId = 1 },
        MapInstanceId = 0x2826000000000000UL | session.ZoneId,
        WorldCode = session.WorldCode,
        UnknownField49 = 261,
        UnknownField50 =
        {
            new ZoneSlotTabEntry(),
            new ZoneSlotTabEntry { TabId = 1 }
        },
        UnknownField54 = 261,
        ServerTime = timestamp ?? new GateTimestamp { Seconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds() },
        Flags = new ZoneAppearanceFlags
        {
            UnknownField1 = 5,
            UnknownField4 = 128,
            UnknownField5 = 128
        }
    };

    private static byte[] BuildBitfield(int length, params (int Index, byte Value)[] overrides)
    {
        byte[] bytes = new byte[length];
        foreach ((int index, byte value) in overrides)
        {
            if (index >= 0 && index < length)
            {
                bytes[index] = value;
            }
        }

        return bytes;
    }

    private static ZoneUnlockedPresetsInfo BuildUnlockedPresetsInfo() => new()
    {
        UnknownField1 = 1,
        Entries =
        {
            new ZoneSlotTabEntry { TabId = 1 },
            new ZoneSlotTabEntry { TabId = 2 },
            new ZoneSlotTabEntry { TabId = 3 },
            new ZoneSlotTabEntry { TabId = 100 },
            new ZoneSlotTabEntry { TabId = 101 },
            new ZoneSlotTabEntry { TabId = 102 }
        }
    };

    private static ZoneWorldTimeScheduleNotify BuildWorldTimeSchedule(long nowSec) => new()
    {
        Group1 =
        {
            new ZoneWorldTimeWindow { WindowId = 110114208UL, Flag2 = 214, Value3 = 22428, StartTime = new GateTimestamp { Seconds = nowSec - 1800 }, EndTime = new GateTimestamp { Seconds = nowSec + 5400 } },
            new ZoneWorldTimeWindow { WindowId = 109852176UL, Flag2 = 216, Value3 = 22436, StartTime = new GateTimestamp { Seconds = nowSec - 3600 }, EndTime = new GateTimestamp { Seconds = nowSec + 3600 } }
        },
        Group2 =
        {
            new ZoneWorldTimeWindow { WindowId = 111031728UL, Flag2 = 214, Value3 = 22434, StartTime = new GateTimestamp { Seconds = nowSec - 1800 }, EndTime = new GateTimestamp { Seconds = nowSec + 5400 } },
            new ZoneWorldTimeWindow { WindowId = 110769696UL, Flag2 = 216, Value3 = 22422, StartTime = new GateTimestamp { Seconds = nowSec - 3600 }, EndTime = new GateTimestamp { Seconds = nowSec + 3600 } }
        },
        Group3 =
        {
            new ZoneWorldTimeWindow { WindowId = 111949248UL, Flag2 = 214, Value3 = 22438, StartTime = new GateTimestamp { Seconds = nowSec - 1800 }, EndTime = new GateTimestamp { Seconds = nowSec + 5400 } },
            new ZoneWorldTimeWindow { WindowId = 111687216UL, Flag2 = 216, Value3 = 22426, StartTime = new GateTimestamp { Seconds = nowSec - 3600 }, EndTime = new GateTimestamp { Seconds = nowSec + 3600 } }
        }
    };

    private static ZoneMoveSyncBroadcast BuildMoveSync(WorldSessionState session) => new()
    {
        EntityId = session.EntityId,
        State = new ZoneMoveState
        {
            Position = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
            Velocity = new ZoneMoveVector { X = 0, Y = 0, Z = 0 },
            Heading = session.Heading
        },
        Speed = 1200,
        MoveMode = ++session.MoveSequence * 2,
        UnknownField6 = 1
    };


    private static ZoneSkillVariantTable BuildSkillVariantTable()
    {
        var table = new ZoneSkillVariantTable { UnknownField1 = 1 };
        foreach (StarterLoadoutSeed.SkillVariantSeed item in StarterLoadoutSeed.StarterSkillVariants)
        {
            table.Entries.Add(new ZoneSkillVariantEntry
            {
                SkillId = unchecked((uint)item.SkillId),
                PackedVariantIds = ByteString.CopyFrom(EncodePackedVarints(item.VariantIds.Select(v => unchecked((uint)v))))
            });
        }

        return table;
    }

    private static ZoneQuickslotBarPresetsNotify BuildQuickslotBarPresets()
    {
        var msg = new ZoneQuickslotBarPresetsNotify();
        for (int p = 1; p <= 3; p++)
        {
            var preset = new ZoneQuickslotBarPreset { PresetId = p };
            for (int s = 1; s <= 10; s++)
            {
                preset.PrimarySlots.Add(new ZoneQuickslotIndex { Index = s });
            }

            preset.SecondarySlots.Add(new ZoneQuickslotIndex());
            for (int t = 1; t <= 3; t++)
            {
                preset.SecondarySlots.Add(new ZoneQuickslotIndex { Index = t });
            }

            msg.Presets.Add(preset);
        }

        msg.BarPages.Add(new ZoneQuickslotIndex());
        for (int i = 1; i <= 10; i++)
        {
            msg.BarPages.Add(new ZoneQuickslotIndex { Index = i });
        }

        return msg;
    }

    private static ZoneGameplaySettingsNotify BuildGameplaySettings() => new()
    {
        Entries =
        {
            new ZoneGameplaySettingEntry { Value = 6 },
            new ZoneGameplaySettingEntry { SettingId = 1, Value = 20 },
            new ZoneGameplaySettingEntry { SettingId = 2 },
            new ZoneGameplaySettingEntry { SettingId = 3, Value = 2000 },
            new ZoneGameplaySettingEntry { SettingId = 4, Value = 2 },
            new ZoneGameplaySettingEntry { SettingId = 5, Value = 6 },
            new ZoneGameplaySettingEntry { SettingId = 6, Value = 6 },
            new ZoneGameplaySettingEntry { SettingId = 16, Value = 10 },
            new ZoneGameplaySettingEntry { SettingId = 17, Value = 2 },
            new ZoneGameplaySettingEntry { SettingId = 19, Value = 20 },
            new ZoneGameplaySettingEntry { SettingId = 20, Value = 60 }
        }
    };

    private static ZoneEquipmentLoadoutNotify BuildEquipmentLoadout(WorldSessionState session) =>
        EquipmentAndWeaponHandler.BuildEquipmentLoadout(session);

    private static ZoneEquipmentPresetTimersNotify BuildEquipmentPresetTimers(WorldSessionState session)
    {
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return new ZoneEquipmentPresetTimersNotify
        {
            Body = new ZoneEquipmentPresetTimersBody
            {
                PresetA = 17389023865811199199UL,
                PresetB = 17397187739600772926UL,
                T3 = new GateTimestamp { Seconds = ts - 86400 },
                T4 = new GateTimestamp { Seconds = ts + 86400 },
                T5 = new GateTimestamp { Seconds = ts - 86400 },
                T6 = new GateTimestamp { Seconds = ts + 86400 },
                T7 = new GateTimestamp { Seconds = ts - 86400 },
                T8 = new GateTimestamp { Seconds = ts + 86400 }
            }
        };
    }

    public static ZoneSkillListNotify BuildSkillList(WorldSessionState session)
    {
        var msg = new ZoneSkillListNotify();
        foreach (CharacterSkillEntity sk in session.Skills)
        {
            msg.Skills.Add(new ZoneSkillRankEntry
            {
                SkillId = unchecked((uint)sk.SkillId),
                Level = sk.SkillLevel,
                UnknownField4 = 1,
                UnknownField6 = 1
            });
        }

        return msg;
    }

    public static ZoneSkillSummaryListNotify BuildSkillSummaryList(WorldSessionState session)
    {
        var msg = new ZoneSkillSummaryListNotify();
        foreach (CharacterSkillEntity sk in session.Skills)
        {
            msg.Skills.Add(new ZoneSkillIdEntry { SkillId = unchecked((uint)sk.SkillId) });
        }

        return msg;
    }


    private ZoneActiveSkillBarNotify BuildActiveSkillBar(WorldSessionState session, bool unlockAll = false, bool hotbarOnly = false) =>
        _equipmentHandler.BuildActiveSkillBar(session, unlockAll, hotbarOnly);

    private static ZoneTutorialFeatureUnlockNotify BuildFeatureCooldownSnapshot(
        WorldSessionState session,
        int[] featureIds,
        DateTimeOffset now) =>
        EquipmentAndWeaponHandler.BuildFeatureCooldownSnapshot(session, featureIds, now);

    private static ZoneMovementParamsNotify BuildMovementParams()
    {
        ZoneMovementParamEntry Make(uint id, float p2b, float p4b, float p5a, float p5b, float p2a = 1.0f) => new()
        {
            ParamId = id,
            Block = new ZoneMovementParamBlock
            {
                BaseSpeed = 650.0f,
                Pair2 = new ZoneMovementFloatPair { Value1 = p2a, Value2 = p2b },
                Pair3 = new ZoneMovementFloatPair { Value1 = p2a, Value2 = p2b },
                Pair4 = new ZoneMovementFloatPair { Value2 = p4b },
                Pair5 = new ZoneMovementFloatPair { Value1 = p5a, Value2 = p5b }
            }
        };

        return new ZoneMovementParamsNotify
        {
            Entries =
            {
                Make(1892580586u, 0.537f, 3.85f, 1.0f, 0.7f),
                Make(1892655840u, 0.537f, 3.85f, 1.0f, 0.7f),
                Make(1897243744u, 6.2f, 9.0f, 1.8f, 1.0f, p2a: 8.0f),
                Make(1931873524u, 0.537f, 9.0f, 1.0f, 0.7f)
            }
        };
    }

    private static ZoneEntityCombatStateNotify BuildCombatState(WorldSessionState session, GateTimestamp timestamp) => new()
    {
        EntityId = session.EntityId,
        Sequence = 34,
        StateHash = 1891038500u,
        TimerA = 4000,
        TimerB = 2000,
        Transform = new WorldTransform
        {
            Position = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
            Heading = session.Heading
        },
        PositionOnly = new WorldTransform
        {
            Position = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z }
        },
        OwnerOrFlag = 1UL,
        AliveFlag = 1,
        ServerTime = timestamp
    };

    private static ZoneActorStateNotify BuildActorControllerState(
        WorldSessionState session,
        uint stateHash,
        uint slotType,
        ulong targetEntityId,
        int lifeMode,
        int sequence,
        bool includeTransform = true,
        int stateFlagA = 1,
        int stateFlagB = 1)
    {
        var msg = new ZoneActorStateNotify
        {
            StateHash = stateHash,
            EntityId = session.EntityId,
            SlotType = slotType,
            TargetEntityId = targetEntityId,
            StateFlagA = stateFlagA,
            StateFlagB = stateFlagB,
            LifeMode = lifeMode,
            ActorFlags = 2
        };

        if (sequence > 0)
        {
            msg.Sequence = sequence;
        }

        if (includeTransform)
        {
            msg.Transform = new WorldTransform
            {
                Position = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
                Heading = session.Heading
            };
        }

        return msg;
    }

    private static ZoneActorAttrTimerNotify BuildActorAttrTimer(
        WorldSessionState session,
        uint attrHash,
        int slotType,
        long valueA,
        long valueB,
        int seqA,
        int seqB) => new()
    {
        AttrHash = attrHash,
        EntityId = session.EntityId,
        SlotType = slotType,
        TargetEntityId = session.EntityId,
        ValueA = valueA,
        ValueB = valueB,
        Flag10 = 2,
        SeqA = seqA,
        SeqB = seqB,
        Flag17 = 2
    };

    private static ZoneReadyStatsReply BuildWeaponSwapStatsReply(WorldSessionState session, int activeWeaponSlot)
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

        if (isSecondary)
        {
            reply.Flag5 = 2;
        }
        else
        {
            reply.Flag6 = 2;
        }

        return reply;
    }

    private static ZoneScheduleTimersNotify BuildScheduleTimers()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return new ZoneScheduleTimersNotify
        {
            Body = new ZoneScheduleTimersBody
            {
                Id = 1UL,
                T2 = new GateTimestamp { Seconds = now - 86400 },
                T3 = new GateTimestamp { Seconds = now + 86400 },
                T4 = new GateTimestamp { Seconds = now - 86400 },
                T5 = new GateTimestamp { Seconds = now + 86400 },
                T6 = new GateTimestamp { Seconds = now - 86400 },
                Flag7 = 1,
                Id8 = 1UL,
                T9 = new GateTimestamp { Seconds = now + 86400 }
            }
        };
    }

    private static ZoneTutorialFeatureUnlockNotify BuildFeatureUnlocks(IEnumerable<int> ids)
    {
        var msg = new ZoneTutorialFeatureUnlockNotify();
        foreach (int id in ids)
        {
            msg.Entries.Add(new ZoneFeatureUnlockEntry { FeatureId = id });
        }

        return msg;
    }

    private static byte[] EncodePackedVarints(IEnumerable<uint> values)
    {
        using var ms = new MemoryStream();
        var cos = new CodedOutputStream(ms);
        foreach (uint v in values)
        {
            cos.WriteUInt32(v);
        }

        cos.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodePackedVarints(IEnumerable<ulong> values)
    {
        using var ms = new MemoryStream();
        var cos = new CodedOutputStream(ms);
        foreach (ulong v in values)
        {
            cos.WriteUInt64(v);
        }

        cos.Flush();
        return ms.ToArray();
    }

    /// <summary>
    /// <c>ZoneNpcSpawnNotify.NpcTemplateId</c> and <c>ZoneNpcId</c> are Protobuf <c>sint32</c>
    /// (ZigZag-encoded <c>catalogId &lt;&lt; 1</c>) on the wire. Retail PCAP spawns from
    /// <c>world_npcs.json</c> are already wire-encoded, whereas catalog UIDs from <c>npcs.json</c>
    /// must be ZigZag-encoded so <c>TL.exe</c> resolves and renders the NPC model.
    /// </summary>
    public static int ResolveWireNpcTemplateId(NpcRuntimeState npc)
    {
        if (npc.IsWireEncodedNpcId || npc.NpcTemplateId <= 0)
        {
            return npc.NpcTemplateId;
        }

        return npc.NpcTemplateId switch
        {
            2020016 or 2020018 or 2020020 or 2020046 or 2020048 or 2020050
                or 20060008 or 20060016
                or 4020130 or 4020134 or 4020202 or 4020204 or 4020222 or 20280360 => npc.NpcTemplateId,
            _ => unchecked(npc.NpcTemplateId << 1)
        };
    }

    public static ZoneNpcSpawnNotify BuildNpcSpawnNotify(NpcRuntimeState npc)
    {
        int wireNpcId = ResolveWireNpcTemplateId(npc);
        return new()
        {
            EntityGuidA = 2404139430977010000UL + (npc.EntityId % 100_000UL),
            EntityGuidB = 2332081824104462924UL,
            EntityId = npc.EntityId,
            NpcTemplateId = wireNpcId,
            Group6 = new ZoneSlotTabEntry { TabId = npc.MaxHp > 0 ? npc.MaxHp : 2600 },
            Group7 = new ZoneSlotTabEntry { TabId = npc.CurrentHp > 0 ? npc.CurrentHp : (npc.MaxHp > 0 ? npc.MaxHp : 2600) },
            Empty9 = ByteString.Empty,
            Flag10 = new ZoneSlotTabEntry { TabId = 2 },
            Transform = new WorldTransform
            {
                // Verified 110200.pcapng [36]: Boss 1 (2020018) engages in the open clearing at (-856186.81, 630580.62, -51090.0);
                // spawning further back at (-856244.6, 630745.3, -51118.74) places it behind/below the floor mesh and causes
                // UE4's "Target is out of line of sight" on frame 0.
                Position = new WorldVector3
                {
                    X = npc.NpcTemplateId == 2020018 ? -856186.81f : npc.X,
                    Y = npc.NpcTemplateId == 2020018 ? 630580.62f : npc.Y,
                    Z = npc.NpcTemplateId == 2020018 ? -51090.0f : npc.Z
                },
                Heading = npc.Heading
            },
            ScaleOrYaw = 80.0f,
            CurrentHp = npc.CurrentHp,
            Sub18 = new ZoneNpcSpawnSub18 { Flag1 = 2, Flag4 = 1 },
            Flag21 = new ZoneSlotTabEntry { TabId = 1 },
            UnknownField22 = 148,
            UnknownField26 = 1,
            Level = npc.Level > 0 ? npc.Level : 18,
            UnknownField29 = 1,
            UnknownField30 = 1,
            ZoneNpcId = wireNpcId,
            Flag46 = 1,
            HpPercent = npc.MaxHp > 0 ? Math.Clamp((npc.CurrentHp * 100) / npc.MaxHp, 0, 100) : 100
        };
    }
}
