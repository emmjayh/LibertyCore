using LibertyCore.Shared.World;
using LibertyCore.World.Networking;

namespace LibertyCore.World.Combat;

/// <summary>
/// Geometric multi-target area resolver for <see cref="SkillAreaSpec"/> shapes
/// (<c>SingleTarget</c>, <c>Circle</c>, <c>Arc</c>, <c>Rectangle</c>) with self-cast fallback reach.
/// </summary>
public static class SkillAreaResolver
{
    public static bool Contains(
        SkillAreaSpec area,
        float centreX,
        float centreY,
        double yawRadians,
        float pointX,
        float pointY,
        float targetRadiusCm = 50.0f)
    {
        float dx = pointX - centreX;
        float dy = pointY - centreY;
        float dist = MathF.Sqrt((dx * dx) + (dy * dy));
        float fx = (float)Math.Cos(yawRadians);
        float fy = (float)Math.Sin(yawRadians);
        float forward = (dx * fx) + (dy * fy);
        float lateral = (-dx * fy) + (dy * fx);

        return area.Shape switch
        {
            SkillAreaShape.Rectangle =>
                forward >= -targetRadiusCm &&
                forward <= area.RadiusOrLengthCm + targetRadiusCm &&
                MathF.Abs(lateral) <= (area.WidthOrAngle * 0.5f) + targetRadiusCm,

            SkillAreaShape.Arc =>
                dist <= area.RadiusOrLengthCm + targetRadiusCm &&
                (dist < 1.0f || area.WidthOrAngle >= 360.0f ||
                 Math.Abs(Math.Atan2(lateral, forward) * (180.0 / Math.PI)) <= area.WidthOrAngle * 0.5),

            SkillAreaShape.Circle =>
                dist <= area.RadiusOrLengthCm + targetRadiusCm,

            _ => dist <= area.RadiusOrLengthCm + targetRadiusCm
        };
    }

    /// <summary>
    /// Resolves the ordered list of living hostile NPCs hit by a ground-targeted (target-area) cast:
    /// all hostile NPCs inside the area shape around the cast ground point, nearest first.
    /// </summary>
    public static List<NpcRuntimeState> ResolveTargetsAtPoint(
        WorldSessionState session,
        SkillAreaSpec area,
        float centerX,
        float centerY)
    {
        int maxTargets = Math.Max(1, area.MaxTargets);
        return session.SpawnedNpcs.Values
            .Where(n => n.CurrentHp > 0 && n.IsHostile &&
                        Contains(area, centerX, centerY, 0.0, n.X, n.Y, n.CollisionRadiusCm))
            .OrderBy(n => ((n.X - centerX) * (n.X - centerX)) + ((n.Y - centerY) * (n.Y - centerY)))
            .Take(maxTargets)
            .ToList();
    }

    /// <summary>
    /// Resolves the ordered list of living hostile NPCs hit by a skill cast.
    /// </summary>
    public static List<NpcRuntimeState> ResolveTargets(
        WorldSessionState session,
        SkillAreaSpec area,
        NpcRuntimeState? mainTarget,
        float casterX,
        float casterY,
        uint casterWireHeading)
    {
        List<NpcRuntimeState> chosen = [];
        if (mainTarget is not null && mainTarget.CurrentHp > 0 && mainTarget.IsHostile)
        {
            chosen.Add(mainTarget);
        }
        else
        {
            float reachSq = CombatMath.SelfCastReachCm * CombatMath.SelfCastReachCm;
            NpcRuntimeState? nearest = session.SpawnedNpcs.Values
                .Where(n => n.CurrentHp > 0 && n.IsHostile &&
                            (((n.X - casterX) * (n.X - casterX)) + ((n.Y - casterY) * (n.Y - casterY))) <= reachSq)
                .OrderBy(n => ((n.X - casterX) * (n.X - casterX)) + ((n.Y - casterY) * (n.Y - casterY)))
                .FirstOrDefault();
            if (nearest is not null)
            {
                chosen.Add(nearest);
            }
        }

        if (!area.IsArea || chosen.Count == 0)
        {
            return chosen;
        }

        NpcRuntimeState primary = chosen[0];
        float centreX = area.OnTarget ? primary.X : casterX;
        float centreY = area.OnTarget ? primary.Y : casterY;
        double yawRad = area.OnTarget
            ? Math.Atan2(primary.Y - casterY, primary.X - casterX)
            : (casterWireHeading * Math.PI) / 65536.0;

        foreach (NpcRuntimeState candidate in session.SpawnedNpcs.Values
            .Where(n => n.EntityId != primary.EntityId && n.CurrentHp > 0 && n.IsHostile &&
                        Contains(area, centreX, centreY, yawRad, n.X, n.Y, n.CollisionRadiusCm))
            .OrderBy(n => ((n.X - centreX) * (n.X - centreX)) + ((n.Y - centreY) * (n.Y - centreY)))
            .Take(Math.Max(0, area.MaxTargets - 1)))
        {
            chosen.Add(candidate);
        }

        return chosen;
    }
}
