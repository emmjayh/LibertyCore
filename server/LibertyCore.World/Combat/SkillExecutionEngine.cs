using System.Numerics;
using System.Text.Json;
using LibertyCore.Shared.Persistence;
using LibertyCore.Shared.Protocol;
using LibertyCore.World.Combat;
using LibertyCore.World.Simulation;

namespace LibertyCore.World.Networking;

/// <summary>
/// Data-driven skill execution parameters resolved from <c>data/server_data/*.json</c>
/// (<c>skills.json</c>, <c>skill_effects.json</c>, <c>skill_sets.json</c>, <c>skillset_combos.json</c>).
/// </summary>
public readonly record struct ResolvedSkillExecution(
    int MpCost,
    int StaminaCost,
    int MinRangeCm,
    int MaxRangeCm,
    int CooldownMs,
    int WeaponSlot,
    string EffectType,
    string TargetType,
    float DamageMultiplier,
    int DashDistanceCm,
    int StopOffsetCm,
    int TimerAMs = 0,
    int HitTimeMs = 0,
    int HitFrameMs = 0,
    int GlobalCooldownMs = 400,
    bool CatalogHit = false,
    string TimingSource = "FallbackProfile",
    int CastTimeMs = 0,
    int AnimationDurationMs = 0)
{
    public bool IsDash => string.Equals(EffectType, "dash", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Data-driven skill execution and dash/charge movement engine backed by PostgreSQL
/// <c>skill_templates</c>, <c>skill_effects</c>, and <c>skill_sets</c>.
/// </summary>
public static class SkillExecutionEngine
{
    public static ResolvedSkillExecution Resolve(
        WorldSessionState session,
        IGameDataRepository? gameDataRepository,
        uint skillHash,
        uint parentSkillId,
        int fallbackMpCost,
        int fallbackStaminaCost,
        int fallbackRangeCm,
        int fallbackCooldownMs,
        int fallbackWeaponSlot)
    {
        WorldTemplateCatalog? catalog = gameDataRepository?.CachedCatalog;
        SkillTemplateEntity? tpl = null;
        SkillEffectEntity? effect = null;
        if (catalog is not null)
        {
            SkillCatalogResolver.TryResolveTemplate(catalog, skillHash, parentSkillId, out tpl);
            SkillCatalogResolver.TryResolveEffect(catalog, skillHash, parentSkillId, out effect);
        }

        if (tpl is null && session.SkillTemplates.Count > 0)
        {
            tpl = LookupByWireOrHalfId(session.SkillTemplates, skillHash, parentSkillId);
        }

        SkillSetComboMetadata? comboMeta = null;
        if (catalog?.SkillSetCombos is { Count: > 0 } combos)
        {
            if (!combos.TryGetValue(parentSkillId, out comboMeta))
            {
                combos.TryGetValue(skillHash, out comboMeta);
            }
        }

        int dbMp = effect is { MpCost: > 0 } ? effect.MpCost : (tpl?.ManaCost ?? 0);
        bool isBasic = comboMeta is { IsBasicAttack: true } || fallbackMpCost == 0;
        int rawMpCost = isBasic
            ? 0
            : (dbMp > 0 ? (dbMp > 500 ? dbMp / 10 : dbMp) : fallbackMpCost);
        int mpCost = rawMpCost > 0 && session.MaxMp > 0 && session.MaxMp < 3000
            ? Math.Clamp((int)Math.Round(rawMpCost * (session.MaxMp / 3000.0)), 6, 20)
            : rawMpCost;

        int staminaCost = effect is { StaminaCost: > 0 } ? effect.StaminaCost : fallbackStaminaCost;
        int minRangeCm = effect?.MinRangeCm ?? 0;
        int dbRange = effect is { MaxRangeCm: > 0 } ? effect.MaxRangeCm : (tpl?.RangeCm ?? 0);
        int maxRangeCm = dbRange > 0
            ? (dbRange <= 50 ? dbRange * 100 : dbRange)
            : fallbackRangeCm;
        int catalogCooldownMs = effect is { CooldownMs: > 0 }
            ? effect.CooldownMs
            : (tpl is { CooldownMs: > 0 } ? tpl.CooldownMs : 0);
        // tools/data/skills.json + skill_effects.json resolve real level-1 cooldowns from TLFormulaParameterNew
        // (e.g. SW2_MainAttack_CoolDown=9000ms, SW2_StunAttack_CoolDown=24000ms); fall back to the profile only when absent.
        int cooldownMs = catalogCooldownMs > 0 ? catalogCooldownMs : fallbackCooldownMs;

        int weaponSlot = fallbackWeaponSlot;
        string weaponType = !string.IsNullOrWhiteSpace(tpl?.WeaponType)
            ? tpl.WeaponType
            : (comboMeta?.WeaponType ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(weaponType))
        {
            string slot0Cat = ResolveEquippedSlotCategory(session, catalog, equipSlot: 7, fallback: "Greatsword");
            string slot1Cat = ResolveEquippedSlotCategory(session, catalog, equipSlot: 8, fallback: "Longbow");
            weaponSlot = LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveWeaponSlotForType(
                weaponType,
                slot0Cat,
                slot1Cat,
                fallbackWeaponSlot);
        }

        string effectType = effect?.EffectType ?? "damage";
        string targetType = effect?.TargetType ?? "single_enemy";
        float damageMultiplier = effect is { DamageMultiplier: > 0f } ? effect.DamageMultiplier : 1.0f;
        int dashDistanceCm = effect?.DashDistanceCm ?? 0;
        int stopOffsetCm = effect is { StopOffsetCm: > 0 } ? effect.StopOffsetCm : 180;

        // Verified Precision Dash (1911937964 / parent 1898294348) always carries dash displacement.
        if (skillHash == 1911937964u || parentSkillId == 1898294348u)
        {
            effectType = "dash";
            if (dashDistanceCm <= 0)
            {
                dashDistanceCm = Math.Max(1050, maxRangeCm);
            }
        }

        // Resolve normalized millisecond timings from tools/data/skills.json & skill_effects.json.
        (int jsonTimerAMs, int jsonHitTimeMs, int jsonHitFrameMs, int jsonCastMs, int jsonAnimMs, bool timingHit, string timingSource) =
            ResolveUsmapTiming(effect, tpl);
        // Prefer typed catalog timing fields when RawPropertiesJson was not populated.
        if (!timingHit)
        {
            int typedTimerA = tpl is { TimerAMs: > 0 } ? tpl.TimerAMs : (effect?.CastTimeMs ?? 0);
            int typedHitTime = tpl is { HitTimeMs: > 0 } ? tpl.HitTimeMs : 0;
            int typedHitFrame = tpl is { HitFrameMs: > 0 } ? tpl.HitFrameMs : 0;
            int typedCast = tpl is { CastTimeMs: > 0 } ? tpl.CastTimeMs : (effect?.CastTimeMs ?? 0);
            int typedAnim = tpl is { AnimationDurationMs: > 0 } ? tpl.AnimationDurationMs : typedCast;
            if (typedTimerA > 0 || typedHitTime > 0 || typedHitFrame > 0 || typedCast > 0)
            {
                jsonTimerAMs = typedTimerA;
                jsonHitTimeMs = typedHitTime;
                jsonHitFrameMs = typedHitFrame;
                jsonCastMs = typedCast;
                jsonAnimMs = typedAnim;
                timingHit = true;
                timingSource = "LibertyCore.Data.typed_catalog";
            }
        }
        // Catalog global_cooldown_ms is 400ms for all verified skills; keep 750ms only when no catalog row exists.
        int globalCooldownMs = effect is { GlobalCooldownMs: > 0 } ? effect.GlobalCooldownMs : 750;
        bool catalogHit = timingHit || tpl is not null || effect is not null;

        return new ResolvedSkillExecution(
            mpCost,
            staminaCost,
            minRangeCm,
            maxRangeCm,
            cooldownMs,
            weaponSlot,
            effectType,
            targetType,
            damageMultiplier,
            dashDistanceCm,
            stopOffsetCm,
            jsonTimerAMs,
            jsonHitTimeMs,
            jsonHitFrameMs,
            globalCooldownMs,
            catalogHit,
            timingSource,
            jsonCastMs,
            jsonAnimMs);
    }

    private static (int TimerAMs, int HitTimeMs, int HitFrameMs, int CastTimeMs, int AnimationDurationMs, bool TimingHit, string Source) ResolveUsmapTiming(
        SkillEffectEntity? effect,
        SkillTemplateEntity? tpl)
    {
        bool hasEffect = TryReadNormalizedTiming(effect?.RawPropertiesJson, out var eTiming);
        bool hasSkill = TryReadNormalizedTiming(tpl?.RawPropertiesJson, out var tTiming);

        if (!hasEffect && !hasSkill)
        {
            return (0, 0, 0, 0, 0, false, "FallbackProfile");
        }

        // Merge non-zero timing fields from both skill_effects.json and skills.json so a 0ms field
        // in one table never shadows a valid millisecond value in the other.
        int timerAMs = eTiming.TimerAMs > 0 ? eTiming.TimerAMs : tTiming.TimerAMs;
        int hitTimeMs = eTiming.HitTimeMs > 0 ? eTiming.HitTimeMs : tTiming.HitTimeMs;
        int hitFrameMs = eTiming.HitFrameMs > 0 ? eTiming.HitFrameMs : tTiming.HitFrameMs;
        int castTimeMs = eTiming.CastTimeMs > 0 ? eTiming.CastTimeMs : tTiming.CastTimeMs;
        int animDurationMs = eTiming.AnimationDurationMs > 0 ? eTiming.AnimationDurationMs : tTiming.AnimationDurationMs;

        string source = (hasEffect && hasSkill)
            ? "LibertyCore.Data.skills.json+skill_effects.json"
            : hasEffect
                ? "LibertyCore.Data.skill_effects.json"
                : "LibertyCore.Data.skills.json";

        return (timerAMs, hitTimeMs, hitFrameMs, castTimeMs, animDurationMs, true, source);
    }

    private static bool TryReadNormalizedTiming(
        string? rawJson,
        out (int TimerAMs, int HitTimeMs, int HitFrameMs, int CastTimeMs, int AnimationDurationMs) timing)
    {
        timing = default;
        if (string.IsNullOrWhiteSpace(rawJson) || rawJson.Length < 4)
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            float skillDelaySec = root.TryGetProperty("skill_delay", out JsonElement sd) && sd.ValueKind == JsonValueKind.Number && sd.TryGetSingle(out float sVal) ? sVal : 0f;
            float hitDelaySec = root.TryGetProperty("hit_delay", out JsonElement hd) && hd.ValueKind == JsonValueKind.Number && hd.TryGetSingle(out float hVal) ? hVal : 0f;
            int explicitTimerA = root.TryGetProperty("timer_a_ms", out JsonElement ta) && ta.ValueKind == JsonValueKind.Number && ta.TryGetInt32(out int taVal) ? taVal : 0;
            int explicitHitTime = root.TryGetProperty("hit_time_ms", out JsonElement ht) && ht.ValueKind == JsonValueKind.Number && ht.TryGetInt32(out int htVal) ? htVal : 0;
            int explicitHitFrame = root.TryGetProperty("hit_frame_ms", out JsonElement hf) && hf.ValueKind == JsonValueKind.Number && hf.TryGetInt32(out int hfVal) ? hfVal : 0;
            int explicitCast = root.TryGetProperty("cast_time_ms", out JsonElement ct) && ct.ValueKind == JsonValueKind.Number && ct.TryGetInt32(out int ctVal) ? ctVal : 0;
            int explicitAnim = root.TryGetProperty("animation_duration_ms", out JsonElement ad) && ad.ValueKind == JsonValueKind.Number && ad.TryGetInt32(out int adVal) ? adVal : 0;

            if (skillDelaySec <= 0f && hitDelaySec <= 0f && explicitTimerA <= 0 && explicitHitTime <= 0 && explicitHitFrame <= 0 && explicitCast <= 0)
            {
                return false;
            }

            (int castMs, int hitFrameMs, int animMs, int timerAMs, int hitTimeMs) =
                LibertyCore.Shared.World.SkillTimingNormalizer.NormalizeSkillTimings(
                    skillDelaySec,
                    hitDelaySec,
                    explicitCast,
                    explicitHitFrame,
                    explicitAnim,
                    explicitTimerA,
                    explicitHitTime);

            timing = (timerAMs, hitTimeMs, hitFrameMs, castMs, animMs);
            return timerAMs > 0 || hitTimeMs > 0 || hitFrameMs > 0 || castMs > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Computes the floor-clamped dash destination toward the target (or facing direction),
    /// updates the player's server-authoritative position &amp; dash grace window, and returns
    /// the verified <see cref="ZoneDashMotion"/> payload for <c>0x12344474 #10</c>.
    /// </summary>
    public static (float DestX, float DestY, float DestZ, ZoneDashMotion DashMotion) ApplyDashMovement(
        WorldSessionState session,
        ResolvedSkillExecution spec,
        float startX,
        float startY,
        float startZ,
        uint heading,
        NpcRuntimeState? targetNpc,
        Func<WorldSessionState, float, float, float, float> floorZResolver,
        DateTimeOffset now,
        FloorElevationGrid? floorGrid = null,
        WorldVector3? clientAimDestination = null)
    {
        float maxDashCm = spec.DashDistanceCm > 0
            ? spec.DashDistanceCm
            : (spec.MaxRangeCm > 0 ? spec.MaxRangeCm : 1050.0f);
        float collisionStopCm = targetNpc is not null ? MathF.Max(150.0f, targetNpc.CollisionRadiusCm + 110.0f) : 150.0f;
        float stopOffsetCm = MathF.Max(collisionStopCm, spec.StopOffsetCm);

        float destX = startX;
        float destY = startY;
        float fallbackZ = startZ;
        bool hasClientDestination = false;

        if (clientAimDestination is not null)
        {
            float ax = clientAimDestination.X - startX;
            float ay = clientAimDestination.Y - startY;
            float aimDist = MathF.Sqrt((ax * ax) + (ay * ay));
            if (float.IsFinite(aimDist) && aimDist > 1.0f)
            {
                // Verified live C2S 0x12344473 #8: on dash casts the client sends the dash destination/aim point.
                // Use it as the destination, capped to the skill's dash distance so it can never warp.
                float travel = MathF.Min(aimDist, maxDashCm);
                float ratio = travel / aimDist;
                destX = startX + (ax * ratio);
                destY = startY + (ay * ratio);
                fallbackZ = float.IsFinite(clientAimDestination.Z) ? clientAimDestination.Z : startZ;
                hasClientDestination = true;
            }
        }

        if (!hasClientDestination && targetNpc is not null)
        {
            float dx = targetNpc.X - startX;
            float dy = targetNpc.Y - startY;
            float dist2D = MathF.Sqrt((dx * dx) + (dy * dy));
            if (dist2D > stopOffsetCm && dist2D > 1.0f)
            {
                // Never travel farther than the skill's dash distance (previously !HasPlaintextPosition
                // teleported all the way to the target standoff, warping the player from far away).
                float travel = MathF.Min(dist2D - stopOffsetCm, maxDashCm);
                float ratio = travel / dist2D;
                destX = startX + (dx * ratio);
                destY = startY + (dy * ratio);
            }
            else
            {
                destX = startX;
                destY = startY;
            }

            fallbackZ = targetNpc.Z;
        }
        else if (!hasClientDestination)
        {
            double rad = (heading * Math.PI) / 65536.0;
            float travel = MathF.Min(maxDashCm, 1050.0f);
            destX = startX + (MathF.Cos((float)rad) * travel);
            destY = startY + (MathF.Sin((float)rad) * travel);
            fallbackZ = startZ;
        }

        float destZ;
        bool abortDash = false;
        bool hasFloorCoverage = floorGrid is not null && floorGrid.TotalCellCount > 0 &&
                                floorGrid.HasCoverageNear(session.ZoneId, startX, startY);
        if (hasFloorCoverage)
        {
            // Project every step along the dash path onto walkable floor nodes (<= 150cm from a valid node)
            // so Precision Dash never clips through cave walls or launches off the map.
            if (floorGrid!.TryClampDashPath(session.ZoneId, startX, startY, startZ, destX, destY, 150.0f, out float cx, out float cy, out float cz))
            {
                destX = cx;
                destY = cy;
                destZ = cz;
            }
            else if (floorGrid.IsOnWalkableFloor(session.ZoneId, destX, destY, 280.0f, out float navDestZ))
            {
                destZ = navDestZ;
            }
            else
            {
                // Blocked path (or destination off-navmesh): refuse to warp; stay at the start position.
                destX = startX;
                destY = startY;
                destZ = startZ;
                abortDash = true;
            }
        }
        else
        {
            // Unmapped area (no floor-grid coverage near the caster, e.g. open-world wilderness): travel is
            // already capped at maxDashCm (<= 1050cm), so let the dash move instead of playing in place.
            // Z resolves from the nearest known anchor / target instead of aborting on encrypted movement.
            destZ = floorZResolver(session, destX, destY, fallbackZ);
        }

        if (abortDash)
        {
            // Do not mutate session position and emit no 0x12344474 #10 DashMotion: the cast still plays in place.
            return (startX, startY, startZ, null!);
        }

        lock (session.SyncRoot)
        {
            session.X = destX;
            session.Y = destY;
            session.Z = destZ;
            session.AnchorX = destX;
            session.AnchorY = destY;
            session.AnchorZ = destZ;
            session.Heading = heading;
            session.DashGraceUntilUtc = now.AddSeconds(2);
            session.EncryptedMoveCreditCm = 0.0f;
            session.EncryptedStepsWithoutCast = 0;
        }

        // Verified in 231357.pcapng frames [646]/[974]/[2073]: Precision Dash uses 270ms duration + destination transform.
        var motion = new ZoneDashMotion
        {
            DurationMs = 270,
            Destination = new WorldTransform
            {
                Position = new WorldVector3 { X = destX, Y = destY, Z = destZ },
                Heading = heading
            }
        };

        return (destX, destY, destZ, motion);
    }

    private static T? LookupByWireOrHalfId<T>(
        IReadOnlyDictionary<int, T>? map,
        uint skillHash,
        uint parentSkillId)
        where T : class
    {
        if (map is not { Count: > 0 })
        {
            return null;
        }

        if (map.TryGetValue(unchecked((int)skillHash), out T? found))
        {
            return found;
        }

        if (map.TryGetValue(unchecked((int)(skillHash >> 1)), out found))
        {
            return found;
        }

        if (parentSkillId != 0 && map.TryGetValue(unchecked((int)parentSkillId), out found))
        {
            return found;
        }

        if (parentSkillId != 0 && map.TryGetValue(unchecked((int)(parentSkillId >> 1)), out found))
        {
            return found;
        }

        return null;
    }

    private static string ResolveEquippedSlotCategory(
        WorldSessionState session,
        WorldTemplateCatalog? catalog,
        int equipSlot,
        string fallback)
    {
        int templateId = session.Equipment.FirstOrDefault(e => e.EquipSlot == equipSlot)?.ItemTemplateId
            ?? (equipSlot == 8 ? 20024002 : 20084002);
        if (catalog?.Items is { Count: > 0 } items &&
            items.TryGetValue(templateId, out ItemTemplateEntity? item) &&
            !string.IsNullOrWhiteSpace(item.WeaponType))
        {
            return item.WeaponType;
        }

        return fallback;
    }
}
