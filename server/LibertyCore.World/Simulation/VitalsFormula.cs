using LibertyCore.Shared.Persistence;

namespace LibertyCore.World.Networking;

/// <summary>
/// Retail-grounded player vitals formulas sourced from <c>TLPCLevelStat</c> (embedded via <c>levels.json</c>).
/// </summary>
public static class VitalsFormula
{
    /// <summary>Tutorial starts with the captured 450/450 mana pool instead of the open-world L1 table value.</summary>
    public const int TutorialMaxMp = 450;

    /// <summary>
    /// Level-scaled maximum mana. Uses retail <c>TLPCLevelStat.cost_max</c> (1500 at L1, +75/level:
    /// 5550 at L55, 5925 at L60). Level 1 keeps the captured tutorial value (450).
    /// </summary>
    public static int GetMaxMp(int level, IGameDataRepository? gameDataRepository = null)
    {
        if (level <= 1)
        {
            return TutorialMaxMp;
        }

        if (gameDataRepository is not null &&
            gameDataRepository.Levels.TryGetValue(level, out LevelProgressionRecord? record) &&
            record.CostMax > 0)
        {
            return record.CostMax;
        }

        return 1500 + ((level - 1) * 75);
    }

    /// <summary>
    /// Fraction of max mana regenerated per second while out of combat (full bar in 10s at any level).
    /// The retail <c>System_SafetyZone_CostRegen</c> formula (kAmountFromCostMax mul=500000) only covers
    /// the 0.5%/s safe-zone bonus; the client tables do not expose the open-world out-of-combat rate.
    /// </summary>
    // TODO: Unverified: server tuning value chosen so testing does not stall on an empty mana bar.
    private const double OutOfCombatManaRegenFraction = 0.10;

    /// <summary>
    /// Fraction of max mana regenerated per second while in combat (recent cast, damage, or pending hits).
    /// </summary>
    // TODO: Unverified: server tuning value; captured Mana Regen stat #29 = 630000 would be ~6.3 MP/s at L50.
    private const double InCombatManaRegenFraction = 0.02;

    /// <summary>
    /// Mana regenerated per second, scaled with max mana for every session (tutorial 450 as well as L55):
    /// out of combat = 10% of max mana/sec, in combat = 2% of max mana/sec
    /// (e.g. 555/s and 111/s at L55 with 5550 max mana; 45/s and 9/s at 450 max mana).
    /// </summary>
    public static int GetManaRegenPerSecond(WorldSessionState session, bool outOfCombat)
    {
        int maxMp = session.MaxMp > 0 ? session.MaxMp : TutorialMaxMp;
        double fraction = outOfCombat ? OutOfCombatManaRegenFraction : InCombatManaRegenFraction;
        return Math.Max(1, (int)Math.Round(maxMp * fraction));
    }
}
