using LibertyCore.Shared.World;
using LibertyCore.World.Networking;

namespace LibertyCore.World.Combat;

/// <summary>
/// Server-side cooldown policy and tracking for per-skill cooldowns, global cooldown, and radial hotbar feature timers.
/// </summary>
public static class SkillCooldownTracker
{
    public const int CheckToleranceMs = CombatMath.CheckToleranceMs;

    public static bool IsSkillReady(WorldSessionState session, uint skillHash, DateTimeOffset now, out double remainingMs)
    {
        if (session.NoCooldown || !session.SkillCooldownsUtc.TryGetValue(skillHash, out DateTimeOffset readyAt))
        {
            remainingMs = 0;
            return true;
        }

        if (CombatMath.CooldownReady(now, readyAt))
        {
            remainingMs = 0;
            return true;
        }

        remainingMs = (readyAt - now).TotalMilliseconds;
        return false;
    }

    public static bool IsGlobalCooldownReady(WorldSessionState session, DateTimeOffset now, out double remainingMs)
    {
        if (session.NoCooldown || CombatMath.CooldownReady(now, session.GlobalCooldownUntilUtc))
        {
            remainingMs = 0;
            return true;
        }

        remainingMs = (session.GlobalCooldownUntilUtc - now).TotalMilliseconds;
        return false;
    }

    public static void RecordCooldown(
        WorldSessionState session,
        uint skillHash,
        int cooldownMs,
        int cooldownFeatureId,
        int globalCooldownMs,
        bool isBasicAttack,
        bool isDefenseBlock,
        DateTimeOffset now)
    {
        int effectiveCd = session.NoCooldown ? 0 : Math.Max(0, cooldownMs);
        session.SkillCooldownsUtc[skillHash] = now.AddMilliseconds(effectiveCd);

        if (!isDefenseBlock && !isBasicAttack)
        {
            session.GlobalCooldownUntilUtc = now.AddMilliseconds(Math.Max(250, globalCooldownMs));
        }

        if (cooldownFeatureId > 0 && effectiveCd > 0)
        {
            session.ActiveFeatureCooldowns[cooldownFeatureId] = (effectiveCd, now.AddMilliseconds(effectiveCd));
        }
    }
}
