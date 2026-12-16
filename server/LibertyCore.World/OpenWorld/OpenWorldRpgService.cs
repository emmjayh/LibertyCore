using System.Threading.Channels;
using Google.Protobuf;
using LibertyCore.Shared.Packets;
using LibertyCore.Shared.Persistence;
using LibertyCore.Shared.Protocol;
using LibertyCore.World.Networking;

namespace LibertyCore.World.OpenWorld;

public sealed record ShopPurchaseResult(
    bool Ok,
    string Message,
    int ShopId = 0,
    int ItemTemplateId = 0,
    int BagSlot = -1,
    int Quantity = 0,
    long TotalCost = 0,
    long RemainingSollant = 0,
    CharacterInventoryEntity? GrantedEntity = null);

public sealed record ShopSellResult(
    bool Ok,
    string Message,
    int BagSlot = -1,
    int SoldQuantity = 0,
    long CreditSollant = 0,
    long RemainingSollant = 0);

public sealed record QuestActionResult(
    bool Ok,
    string Message,
    int QuestId = 0,
    int Progress = 0,
    int Goal = 0,
    bool Completed = false,
    long ExpAwarded = 0,
    long SollantAwarded = 0);

public sealed record CraftResult(
    bool Ok,
    string Message,
    int CraftId = 0,
    int ItemTemplateId = 0,
    int BagSlot = -1,
    int Count = 0,
    long FeeSollant = 0,
    long RemainingSollant = 0,
    CharacterInventoryEntity? GrantedEntity = null);

public sealed record AchievementActionResult(
    bool Ok,
    string Message,
    int AchievementId = 0,
    int Progress = 0,
    int GoalPoint = 0,
    bool Completed = false,
    long ExpAwarded = 0,
    long SollantAwarded = 0);

public sealed record SocialActionResult(
    bool Ok,
    string Message,
    int SocialId = 0,
    string NameKey = "",
    int DurationMs = 0);

public sealed record EquipWeaponResult(
    bool Ok,
    string Message,
    int Slot = 0,
    int EquipSlot = 0,
    int ItemTemplateId = 0,
    string WeaponType = "",
    CharacterEquipmentEntity? EquippedEntity = null);

/// <summary>
/// Reusable catalog-driven Open-World RPG service for vendor shops (<c>shops.json</c>)
/// and quest/codex progression (<c>quests.json</c>). Caller holds <c>session.SyncRoot</c>.
/// </summary>
public static class OpenWorldRpgService
{
    public static ShopPurchaseResult TryBuyShopItem(
        WorldSessionState session,
        IGameDataRepository gameDataRepository,
        int shopId,
        int quantity = 1)
    {
        if (!gameDataRepository.Shops.TryGetValue(shopId, out ShopTemplateRecord? shop))
        {
            return new ShopPurchaseResult(false, $"Shop entry {shopId} not found in shops.json.");
        }

        ItemTemplateEntity? item = ResolveShopItemTemplate(gameDataRepository, shop);
        if (item is null)
        {
            return new ShopPurchaseResult(false, $"Shop entry {shopId} ({shop.NameKey}) has no matching item in items.json.");
        }

        int safeQty = Math.Max(1, quantity);
        long unitPrice = shop.Price > 0 ? shop.Price : 100L;
        long totalCost = unitPrice * safeQty;
        if (session.Sollant < totalCost)
        {
            return new ShopPurchaseResult(false, $"Insufficient Sollant: need {totalCost}, have {session.Sollant}.");
        }

        session.Sollant -= totalCost;
        CharacterInventoryEntity granted = session.GrantInventoryItem(item.ItemId, safeQty);
        return new ShopPurchaseResult(
            Ok: true,
            Message: $"Purchased {item.NameKey} x{safeQty} for {totalCost} Sollant.",
            ShopId: shopId,
            ItemTemplateId: item.ItemId,
            BagSlot: granted.BagSlot,
            Quantity: safeQty,
            TotalCost: totalCost,
            RemainingSollant: session.Sollant,
            GrantedEntity: granted);
    }

    public static ShopSellResult TrySellInventorySlot(
        WorldSessionState session,
        int bagSlot,
        int quantity = 1)
    {
        if (quantity <= 0)
        {
            return new ShopSellResult(false, "Sell quantity must be positive.");
        }

        List<CharacterInventoryEntity> list = session.Inventory as List<CharacterInventoryEntity> ?? [.. session.Inventory];
        CharacterInventoryEntity? item = list.FirstOrDefault(i => i.BagSlot == bagSlot);
        if (item is null)
        {
            return new ShopSellResult(false, $"No item in bag slot {bagSlot}.");
        }

        int sellQty = Math.Min(item.Quantity, quantity);
        long credit = sellQty * 50L;
        session.Sollant += credit;
        item.Quantity -= sellQty;
        if (item.Quantity <= 0)
        {
            list.Remove(item);
            session.DirtyInventorySlots.Remove(bagSlot);
        }
        else
        {
            session.DirtyInventorySlots.Add(bagSlot);
        }

        session.Inventory = list;
        return new ShopSellResult(
            Ok: true,
            Message: $"Sold {sellQty}x slot {bagSlot} for {credit} Sollant.",
            BagSlot: bagSlot,
            SoldQuantity: sellQty,
            CreditSollant: credit,
            RemainingSollant: session.Sollant);
    }

    public static int ApplyExperienceAndLevelUp(
        WorldSessionState session,
        IGameDataRepository? gameDataRepository,
        long expGain,
        ChannelWriter<RawPacketFrame>? outboundWriter = null)
    {
        session.Experience += Math.Max(0L, expGain);
        int prevLevel = session.Level;
        if (gameDataRepository is not null)
        {
            while (gameDataRepository.Levels.TryGetValue(session.Level, out LevelProgressionRecord? lvl) &&
                   lvl.ExpThreshold > 0 &&
                   session.Experience >= lvl.ExpThreshold &&
                   gameDataRepository.Levels.ContainsKey(session.Level + 1))
            {
                session.Level++;
            }
        }

        int levelsGained = session.Level - prevLevel;
        if (levelsGained > 0)
        {
            session.MaxHp = Math.Max(session.MaxHp, 5562) + (levelsGained * 200);
            session.MaxMp = VitalsFormula.GetMaxMp(session.Level, gameDataRepository);
            session.CurrentHp = session.MaxHp;
            session.CurrentMp = session.MaxMp;
            outboundWriter?.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZonePlayerStatsUpdateS2C,
                new ZonePlayerStatsUpdate
                {
                    Delta = new ZonePlayerStatsDelta
                    {
                        HpStateOrCurrent = new ZoneStatIntValue { Value = session.CurrentHp & ~1 },
                        CurrentHp = new ZoneStatIntValue { Value = session.CurrentHp & ~1 },
                        CurrentMp = new ZoneStatIntValue { Value = session.CurrentMp & ~1 }
                    }
                }.ToByteArray()));
        }

        return levelsGained;
    }

    public static QuestActionResult AcceptQuest(
        WorldSessionState session,
        IGameDataRepository gameDataRepository,
        int questId,
        int goal = 1,
        ChannelWriter<RawPacketFrame>? outboundWriter = null)
    {
        QuestTemplateEntity? template = null;
        gameDataRepository.CachedCatalog?.Quests.TryGetValue(questId, out template);
        if (template is null)
        {
            return new QuestActionResult(false, $"Quest {questId} not found in quests.json.");
        }

        int safeGoal = Math.Max(1, goal);
        if (!session.ActiveQuests.TryGetValue(questId, out ActiveQuestState? quest))
        {
            quest = new ActiveQuestState
            {
                QuestId = questId,
                NameKey = template.NameKey,
                Chapter = template.Chapter,
                Progress = 0,
                Goal = safeGoal,
                Completed = false,
                AcceptedAtUtc = DateTimeOffset.UtcNow
            };
            session.ActiveQuests[questId] = quest;
        }

        outboundWriter?.TryWrite(new RawPacketFrame(
            WorldOpcodes.ZoneQuestObjectiveProgressS2C,
            new ZoneQuestStepProgressNotify
            {
                ObjectiveId = (ulong)questId,
                Count = quest.Progress,
                QuestId = (ulong)questId
            }.ToByteArray()));

        return new QuestActionResult(
            Ok: true,
            Message: $"Accepted quest {questId} ({quest.NameKey}).",
            QuestId: questId,
            Progress: quest.Progress,
            Goal: quest.Goal,
            Completed: quest.Completed);
    }

    public static QuestActionResult AdvanceQuest(
        WorldSessionState session,
        IGameDataRepository? gameDataRepository,
        int questId,
        int delta = 1,
        ChannelWriter<RawPacketFrame>? outboundWriter = null)
    {
        if (!session.ActiveQuests.TryGetValue(questId, out ActiveQuestState? quest))
        {
            return new QuestActionResult(false, $"Quest {questId} is not active.");
        }

        if (quest.Completed)
        {
            return new QuestActionResult(true, $"Quest {questId} already completed.", questId, quest.Progress, quest.Goal, true);
        }

        quest.Progress = Math.Min(quest.Goal, quest.Progress + Math.Max(1, delta));
        outboundWriter?.TryWrite(new RawPacketFrame(
            WorldOpcodes.ZoneQuestObjectiveProgressS2C,
            new ZoneQuestStepProgressNotify
            {
                ObjectiveId = (ulong)questId,
                Count = quest.Progress,
                QuestId = (ulong)questId
            }.ToByteArray()));

        long expAwarded = 0;
        long sollantAwarded = 0;
        if (quest.Progress >= quest.Goal)
        {
            quest.Completed = true;
            expAwarded = 250L;
            sollantAwarded = 500L;
            session.Sollant += sollantAwarded;
            ApplyExperienceAndLevelUp(session, gameDataRepository, expAwarded, outboundWriter);

            outboundWriter?.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneQuestObjectiveDoneS2C,
                new ZoneQuestStepNotify
                {
                    ObjectiveId = (ulong)questId,
                    QuestId = (ulong)questId
                }.ToByteArray()));
        }

        return new QuestActionResult(
            Ok: true,
            Message: quest.Completed
                ? $"Completed quest {questId} (+{expAwarded} XP, +{sollantAwarded} Sollant)."
                : $"Quest {questId} progress {quest.Progress}/{quest.Goal}.",
            QuestId: questId,
            Progress: quest.Progress,
            Goal: quest.Goal,
            Completed: quest.Completed,
            ExpAwarded: expAwarded,
            SollantAwarded: sollantAwarded);
    }

    public static int AdvanceActiveQuestsOnOpenWorldKill(
        WorldSessionState session,
        IGameDataRepository? gameDataRepository,
        ChannelWriter<RawPacketFrame>? outboundWriter = null)
    {
        if (session.ActiveQuests.Count == 0)
        {
            return 0;
        }

        int advanced = 0;
        foreach (int questId in session.ActiveQuests.Keys.ToArray())
        {
            if (session.ActiveQuests.TryGetValue(questId, out ActiveQuestState? q) && !q.Completed)
            {
                AdvanceQuest(session, gameDataRepository, questId, 1, outboundWriter);
                advanced++;
            }
        }

        return advanced;
    }

    public static ItemTemplateEntity? ResolveShopItemTemplate(IGameDataRepository gameDataRepository, ShopTemplateRecord shop)
    {
        IReadOnlyDictionary<int, ItemTemplateEntity>? items = gameDataRepository.CachedCatalog?.Items;
        if (items is null || items.Count == 0 || string.IsNullOrWhiteSpace(shop.NameKey))
        {
            return null;
        }

        foreach (ItemTemplateEntity item in items.Values)
        {
            if (string.Equals(item.NameKey, shop.NameKey, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }

        return null;
    }

    public static ItemTemplateEntity? ResolveCraftResultItem(IGameDataRepository gameDataRepository, CraftRecipeRecord recipe)
    {
        IReadOnlyDictionary<int, ItemTemplateEntity>? items = gameDataRepository.CachedCatalog?.Items;
        if (items is null || items.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(recipe.ResultItem))
        {
            foreach (ItemTemplateEntity item in items.Values)
            {
                if (string.Equals(item.NameKey, recipe.ResultItem, StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(recipe.NameKey))
        {
            foreach (ItemTemplateEntity item in items.Values)
            {
                if (string.Equals(item.NameKey, recipe.NameKey, StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }
        }

        return null;
    }

    public static CraftResult TryCraftRecipe(
        WorldSessionState session,
        IGameDataRepository gameDataRepository,
        int craftId,
        int count = 1)
    {
        if (!gameDataRepository.Crafts.TryGetValue(craftId, out CraftRecipeRecord? recipe))
        {
            return new CraftResult(false, $"Craft recipe {craftId} not found in crafts.json.");
        }

        ItemTemplateEntity? item = ResolveCraftResultItem(gameDataRepository, recipe);
        if (item is null)
        {
            return new CraftResult(false, $"Craft recipe {craftId} ({recipe.NameKey}) has no matching result item in items.json.");
        }

        int safeCount = Math.Clamp(count, 1, Math.Max(1, recipe.MaxCount));
        long fee = 50L * safeCount;
        if (session.Sollant < fee)
        {
            return new CraftResult(false, $"Insufficient Sollant for craft fee: need {fee}, have {session.Sollant}.");
        }

        session.Sollant -= fee;
        CharacterInventoryEntity granted = session.GrantInventoryItem(item.ItemId, safeCount);
        return new CraftResult(
            Ok: true,
            Message: $"Crafted {item.NameKey} x{safeCount} (fee {fee} Sollant).",
            CraftId: craftId,
            ItemTemplateId: item.ItemId,
            BagSlot: granted.BagSlot,
            Count: safeCount,
            FeeSollant: fee,
            RemainingSollant: session.Sollant,
            GrantedEntity: granted);
    }

    public static AchievementActionResult AdvanceAchievement(
        WorldSessionState session,
        IGameDataRepository gameDataRepository,
        int achievementId,
        int delta = 1,
        ChannelWriter<RawPacketFrame>? outboundWriter = null)
    {
        if (!gameDataRepository.Achievements.TryGetValue(achievementId, out AchievementTemplateRecord? rec))
        {
            return new AchievementActionResult(false, $"Achievement {achievementId} not found in achievements.json.");
        }

        int goal = Math.Max(1, rec.GoalPoint);
        if (!session.Achievements.TryGetValue(achievementId, out AchievementProgressState? state))
        {
            state = new AchievementProgressState
            {
                AchievementId = achievementId,
                RewardKey = rec.RewardKey,
                Progress = 0,
                GoalPoint = goal,
                Completed = false
            };
            session.Achievements[achievementId] = state;
        }

        if (state.Completed)
        {
            return new AchievementActionResult(true, $"Achievement {achievementId} already completed.", achievementId, state.Progress, state.GoalPoint, true);
        }

        state.Progress = Math.Min(state.GoalPoint, state.Progress + Math.Max(1, delta));
        long expAwarded = 0;
        long sollantAwarded = 0;
        if (state.Progress >= state.GoalPoint)
        {
            state.Completed = true;
            state.CompletedAtUtc = DateTimeOffset.UtcNow;
            expAwarded = 100L;
            sollantAwarded = 200L;
            session.Sollant += sollantAwarded;
            ApplyExperienceAndLevelUp(session, gameDataRepository, expAwarded, outboundWriter);
        }

        return new AchievementActionResult(
            Ok: true,
            Message: state.Completed
                ? $"Achievement {achievementId} completed (+{expAwarded} XP, +{sollantAwarded} Sollant)."
                : $"Achievement {achievementId} progress {state.Progress}/{state.GoalPoint}.",
            AchievementId: achievementId,
            Progress: state.Progress,
            GoalPoint: state.GoalPoint,
            Completed: state.Completed,
            ExpAwarded: expAwarded,
            SollantAwarded: sollantAwarded);
    }

    public static SocialActionResult TriggerSocialAction(
        WorldSessionState session,
        IGameDataRepository gameDataRepository,
        int socialId,
        DateTimeOffset now)
    {
        if (!gameDataRepository.Social.TryGetValue(socialId, out SocialTemplateRecord? rec))
        {
            return new SocialActionResult(false, $"Social action {socialId} not found in social.json.");
        }

        session.LastSocialActionId = socialId;
        session.LastSocialActionUtc = now;
        return new SocialActionResult(
            Ok: true,
            Message: $"Triggered social '{rec.NameKey}' ({rec.Kind}, {rec.DurationMs}ms).",
            SocialId: socialId,
            NameKey: rec.NameKey,
            DurationMs: rec.DurationMs);
    }

    public static bool TryResolveNearestSafeWaypoint(
        IGameDataRepository? gameDataRepository,
        float x,
        float y,
        float fallbackX,
        float fallbackY,
        float fallbackZ,
        out TeleportTemplateRecord? nearest)
    {
        nearest = null;
        if (gameDataRepository is null || gameDataRepository.Teleports.Count == 0)
        {
            return false;
        }

        double bestDistSq = DistSq2D(x, y, fallbackX, fallbackY);
        TeleportTemplateRecord? best = null;
        foreach (TeleportTemplateRecord t in gameDataRepository.Teleports.Values)
        {
            if (t.MapId != 10000 || (t.PosX == 0f && t.PosY == 0f) || IsExcludedSafeWaypoint(t.NameKey))
            {
                continue;
            }

            double dSq = DistSq2D(x, y, t.PosX, t.PosY);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                best = t;
            }
        }

        _ = fallbackZ;
        nearest = best;
        return best is not null;
    }

    private static double DistSq2D(float ax, float ay, float bx, float by)
    {
        double dx = (double)ax - bx;
        double dy = (double)ay - by;
        return (dx * dx) + (dy * dy);
    }

    private static bool IsExcludedSafeWaypoint(string nameKey) =>
        nameKey.Contains("ViewPoint", StringComparison.OrdinalIgnoreCase) ||
        nameKey.Contains("WorldImpact", StringComparison.OrdinalIgnoreCase) ||
        nameKey.Contains("Gigantrite", StringComparison.OrdinalIgnoreCase) ||
        nameKey.Contains("Dungeon", StringComparison.OrdinalIgnoreCase) ||
        nameKey.Contains("Boss", StringComparison.OrdinalIgnoreCase) ||
        nameKey.Contains("Event", StringComparison.OrdinalIgnoreCase);

    public static EquipWeaponResult TryEquipWeapon(
        WorldSessionState session,
        IGameDataRepository gameDataRepository,
        int slot,
        int itemTemplateId)
    {
        if (slot is not (0 or 1))
        {
            return new EquipWeaponResult(false, "Weapon slot must be 0 (Primary) or 1 (Secondary).");
        }

        ItemTemplateEntity? item = null;
        gameDataRepository.CachedCatalog?.Items.TryGetValue(itemTemplateId, out item);
        if (item is null || string.IsNullOrWhiteSpace(item.WeaponType))
        {
            return new EquipWeaponResult(false, $"Item {itemTemplateId} is not a recognized weapon in items.json.");
        }

        int equipSlot = slot == 0 ? 7 : 8;
        List<CharacterEquipmentEntity> list = session.Equipment as List<CharacterEquipmentEntity> ?? [.. session.Equipment];
        CharacterEquipmentEntity? existing = list.FirstOrDefault(e => e.EquipSlot == equipSlot);
        long itemGuid = existing?.ItemGuid is > 0
            ? existing.ItemGuid
            : 2_892_951_727_577_600_000L + (Math.Abs(unchecked((long)session.CharacterId)) % 1_000_000L) + equipSlot;

        if (existing is not null)
        {
            existing.ItemTemplateId = itemTemplateId;
            existing.ItemGuid = itemGuid;
        }
        else
        {
            existing = new CharacterEquipmentEntity
            {
                CharacterId = unchecked((long)session.CharacterId),
                EquipSlot = equipSlot,
                ItemTemplateId = itemTemplateId,
                ItemGuid = itemGuid,
                EnhancementLevel = 0
            };
            list.Add(existing);
        }

        session.Equipment = list;
        return new EquipWeaponResult(
            Ok: true,
            Message: $"Equipped {item.NameKey} ({item.WeaponType}) in slot {slot} (EquipSlot={equipSlot}).",
            Slot: slot,
            EquipSlot: equipSlot,
            ItemTemplateId: itemTemplateId,
            WeaponType: item.WeaponType,
            EquippedEntity: existing);
    }

    public static int ResolveWeaponSlotForType(
        string weaponType,
        string slot0Category,
        string slot1Category,
        int fallbackSlot)
    {
        if (string.IsNullOrWhiteSpace(weaponType))
        {
            return fallbackSlot;
        }

        static string Canonical(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

            string s = raw.Trim();
            if (s.Equals("Sword2h", StringComparison.OrdinalIgnoreCase) || s.Equals("SW2", StringComparison.OrdinalIgnoreCase))
            {
                return "Greatsword";
            }

            if (s.Equals("Bow", StringComparison.OrdinalIgnoreCase) || s.Equals("BO", StringComparison.OrdinalIgnoreCase))
            {
                return "Longbow";
            }

            return s;
        }

        string wanted = Canonical(weaponType);
        string slot0 = Canonical(slot0Category);
        string slot1 = Canonical(slot1Category);
        // Exact canonical compare first: substring checks confuse Sword with Greatsword (and Bow with Crossbow).
        if (slot0.Length > 0 && string.Equals(wanted, slot0, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (slot1.Length > 0 && string.Equals(wanted, slot1, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (slot0.Length > 0 &&
            (wanted.Contains(slot0, StringComparison.OrdinalIgnoreCase) ||
             slot0.Contains(wanted, StringComparison.OrdinalIgnoreCase)))
        {
            return 0;
        }

        if (slot1.Length > 0 &&
            (wanted.Contains(slot1, StringComparison.OrdinalIgnoreCase) ||
             slot1.Contains(wanted, StringComparison.OrdinalIgnoreCase)))
        {
            return 1;
        }

        if (weaponType.Contains("Dagger", StringComparison.OrdinalIgnoreCase) ||
            weaponType.Contains("Bow", StringComparison.OrdinalIgnoreCase) ||
            weaponType.Contains("Crossbow", StringComparison.OrdinalIgnoreCase) ||
            weaponType.Contains("Staff", StringComparison.OrdinalIgnoreCase) ||
            weaponType.Contains("Wand", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (weaponType.Contains("Sword", StringComparison.OrdinalIgnoreCase) ||
            weaponType.Contains("Greatsword", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return fallbackSlot;
    }

    public static string ResolveNpcRole(string nameKey)
    {
        if (string.IsNullOrWhiteSpace(nameKey))
        {
            return "TownNpc";
        }

        if (nameKey.Contains("Merchant", StringComparison.OrdinalIgnoreCase) ||
            nameKey.Contains("Vendor", StringComparison.OrdinalIgnoreCase) ||
            nameKey.Contains("Shop", StringComparison.OrdinalIgnoreCase))
        {
            return "Vendor";
        }

        if (nameKey.Contains("Storage", StringComparison.OrdinalIgnoreCase))
        {
            return "Storage";
        }

        if (nameKey.Contains("Repair", StringComparison.OrdinalIgnoreCase) ||
            nameKey.Contains("Craft", StringComparison.OrdinalIgnoreCase) ||
            nameKey.Contains("Blacksmith", StringComparison.OrdinalIgnoreCase))
        {
            return "Crafter";
        }

        if (nameKey.Contains("Resistance", StringComparison.OrdinalIgnoreCase) ||
            nameKey.Contains("Guard", StringComparison.OrdinalIgnoreCase))
        {
            return "QuestGiver";
        }

        return "TownNpc";
    }
}
