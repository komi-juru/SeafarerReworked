using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace Silksong.SeafarerReworked.Patches;

/// <summary>
/// [Hook] ReachMultiplier: the vanilla "일정거리" is not an FSM constant at all — it is
/// the reach of Seafarer's plain-slash PolygonCollider2D hitboxes (Slash polygon local
/// x −4.65..+0.33 at scale 0.83 ≈ 3.9 world units forward). Swing from within that
/// reach, the first hit connects, and the vanilla crest_attacks FSM does the rest
/// (Hook Start teleport/lunge onto the target, Hooked follow, Tear branches).
///
/// This patch touches ONLY those polygon points: on Seafarer crest activation it
/// rebuilds each plain-slash polygon from its pristine snapshot, scaling the
/// attack-axis coordinate (local X for Slash/AltSlash/WallSlash/UpSlash/Dash Stab;
/// Downstab's hitbox is deliberately untouched — vanilla down attack/pogo).
/// Damage judgement, hook teleport, HookCondition and follow
/// all stay 100% vanilla FSM — only how far the first hit can connect changes.
/// Multiplier 1.0 re-applies the pristine points (no-op).
/// Tear damagers are deliberately untouched: Tear only runs from Hooked state,
/// where the hero is already on the target.
/// </summary>
[HarmonyPatch]
internal static class SeafarerSlashReachPatch
{
    private static readonly HashSet<string> ReachSlashNames = new()
    {
        "Slash",
        "AltSlash",
        "WallSlash",
        "UpSlash",
        "Dash Stab",
    };

    private static readonly Dictionary<PolygonCollider2D, Vector2[][]> Pristines = new();
    private static string? _appliedCrestId;
    private static float _appliedMultiplier = 1f;
    private static HeroController? _appliedHero;
    private static Transform? _seafarerRoot;

    [HarmonyPostfix]
    [HarmonyPatch(typeof(HeroController), "SetConfigGroup")]
    private static void Postfix(HeroController __instance)
    {
        Helpers.ApplyIfEquipped(__instance, forceCheck: false);
    }

    internal static class Helpers
    {
        public static void ApplyIfEquipped(HeroController hero, bool forceCheck)
        {
            float mult = SeafarerReworkedPlugin.HookReachMultiplier?.Value ?? 1f;
            string crestId;
            try
            {
                crestId = PlayerData.instance?.CurrentCrestID ?? "<null>";
            }
            catch
            {
                return;
            }

            if (!SeafarerUtil.IsAnySeafarerEquipped)
            {
                _appliedCrestId = crestId;
                _appliedHero = hero;
                return;
            }

            // SetConfigGroup also runs on every plain attack (via UpdateConfig);
            // only re-apply when the crest, hero, or multiplier actually changed.
            if (!forceCheck
                && _appliedCrestId == crestId && _appliedHero == hero
                && Math.Abs(_appliedMultiplier - mult) < 0.0001f && _seafarerRoot != null)
            {
                return;
            }

            if (_appliedHero != hero)
            {
                PruneDestroyedPristines();
            }

            _appliedCrestId = crestId;
            _appliedHero = hero;
            _appliedMultiplier = mult;
            Apply(hero, mult);
        }

        public static Transform? FindSeafarerRoot(HeroController hero)
        {
            if (_seafarerRoot != null && _seafarerRoot.IsChildOf(hero.transform))
            {
                return _seafarerRoot;
            }

            foreach (Transform t in hero.GetComponentsInChildren<Transform>(true))
            {
                if (t.name == "Seafarer" && t.parent != null && t.parent.name == "Attacks")
                {
                    _seafarerRoot = t;
                    return t;
                }
            }

            return null;
        }

        private static void PruneDestroyedPristines()
        {
            var dead = new List<PolygonCollider2D>();
            foreach (PolygonCollider2D col in Pristines.Keys)
            {
                if (col == null)
                {
                    dead.Add(col!);
                }
            }

            foreach (PolygonCollider2D col in dead)
            {
                Pristines.Remove(col);
            }
        }

        private static void Apply(HeroController hero, float mult)
        {
            Transform? root = FindSeafarerRoot(hero);
            if (root == null)
            {
                SeafarerReworkedPlugin.Log?.LogWarning(
                    "[SeafarerDiag] SlashReach: Attacks/Seafarer root not found under hero; skipped.");
                return;
            }

            int scaled = 0;
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                if (!ReachSlashNames.Contains(t.name))
                {
                    continue;
                }

                PolygonCollider2D? col = t.GetComponent<PolygonCollider2D>();
                if (col == null)
                {
                    continue;
                }

                if (!Pristines.TryGetValue(col, out Vector2[][]? pristine))
                {
                    pristine = new Vector2[col.pathCount][];
                    for (int p = 0; p < col.pathCount; p++)
                    {
                        pristine[p] = col.GetPath(p);
                    }

                    Pristines[col] = pristine;
                }

                for (int p = 0; p < pristine.Length; p++)
                {
                    var points = new Vector2[pristine[p].Length];
                    for (int i = 0; i < points.Length; i++)
                    {
                        Vector2 v = pristine[p][i];
                        points[i] = new Vector2(v.x * mult, v.y);
                    }

                    col.SetPath(p, points);
                }

                scaled++;
            }

            SeafarerReworkedPlugin.Log?.LogInfo(
                $"[SeafarerDiag] SlashReach applied x{mult} to {scaled} Seafarer slash polygon(s) "
                + $"(crest={_appliedCrestId})");
        }
    }
}
