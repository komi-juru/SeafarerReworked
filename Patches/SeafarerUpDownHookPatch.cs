using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace Silksong.SeafarerReworked.Patches;

/// <summary>
/// 윗평타 첫타에 훅이 걸리게 한다 (신규 config 없음 — Seafarer 장착 시 항상 동작).
/// 아래평타는 건드리지 않는다: 바닐라 SF Downstab의 포고/다운스파이크 동작 그대로
/// (down-hook 시도는 사용자 요청으로 완전 철회).
///
/// Vanilla gap found in the crest_attacks FSM (see ANALYSIS.md §7):
/// - Forward/Alt/Wall/Dash plain slashes carry a `seafarer_slash_hook` FSM that sends
///   SF HOOK / SF HOOK ALT / SF HOOK WALL / SF HOOK DASH to crest_attacks on hit.
///   Plain UpSlash has no such FSM, so `SF HOOK UP` (Idle → SF Hook Up, fully wired)
///   is never sent and up attacks never engage the hook.
///
/// Fix, touching nothing else:
/// - UpSlash plain damager deals damage → send `SF HOOK UP` to crestAttacksFSM
///   (existing Idle transition does the rest: sweep, allowance check, Hook Start).
/// Tear damagers ("UpSlash Tear") are excluded by exact name; they already route
/// through their own SF HOOK dealt-damage event.
///
/// 2-hit tear follow-up: SF Hook Up never sets the FSM string variable
/// `Tear Antic Anim` (forward setups set "Slash Tear Antic" etc.), and no
/// dedicated up tear-antic clip exists in the Seafarer anim lib. Without it,
/// Tear Antic plays an empty clip and never finishes — the player sticks in
/// the antic and the tear never fires. Before sending SF HOOK UP we therefore
/// point that variable at the existing "Slash Tear Antic" clip (≈0.09s); the rest
/// of the tear sequence (Tear Type? pip consume → Tear Regular/Heavy with the
/// up Tear Anim + velocities the hook state already sets) runs vanilla.
/// </summary>
[HarmonyPatch]
internal static class SeafarerUpDownHookPatch
{
    private static bool _loggedUp;
    private static bool _loggedTearAnticVar;
    private static PlayMakerFSM? _verticalFixedFsm;
    private static readonly Dictionary<PlayMakerFSM, string> _origLethalEventNames = new();

    [HarmonyPostfix]
    [HarmonyPatch(typeof(DamageEnemies), "DoDamage", new Type[] { typeof(GameObject), typeof(bool) })]
    private static void DoDamagePostfix(DamageEnemies __instance, bool __result)
    {
        Helpers.OnDoDamage(__instance, __result);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(HeroController), "SetConfigGroup")]
    private static void SetConfigGroupPostfix(HeroController __instance)
    {
        Helpers.OnSetConfigGroup(__instance);
    }

    internal static class Helpers
    {
        private static readonly FieldInfo? _damageTargetsField = typeof(DamageEnemies).GetField(
            "damageTargets", BindingFlags.NonPublic | BindingFlags.Instance);

        private static readonly FieldInfo? _evasionField = typeof(HealthManager).GetField(
            "evasionByHitRemaining", BindingFlags.NonPublic | BindingFlags.Instance);

        private static readonly MethodInfo? _isImmuneMethod = typeof(HealthManager).GetMethod(
            "IsImmuneTo", BindingFlags.NonPublic | BindingFlags.Instance);

        private static Type? _damageTargetType;
        private static FieldInfo? _entryHookTargetField;
        private static FieldInfo? _entryHealthManagerField;
        private static FieldInfo? _entryHitField;

        public static void OnDoDamage(DamageEnemies damager, bool didHit)
        {
            if (!didHit || !SeafarerUtil.IsAnySeafarerEquipped)
            {
                return;
            }

            if (!IsUnderSeafarerAttacks(damager.transform))
            {
                return;
            }

            // Hook-flow start for directional tear latching (all hook-capable plain slashes):
            // inputs pressed after this hit latch; the direction held at the hit moment
            // is the baseline.
            string goName = damager.gameObject.name;
            bool isHookSlash = goName == "Slash" || goName == "AltSlash" || goName == "WallSlash"
                || goName == "UpSlash" || goName == "Dash Stab";
            if (!isHookSlash)
            {
                return;
            }

            HeroController? hero = damager.GetComponentInParent<HeroController>() ?? HeroController.SilentInstance;
            if (hero != null)
            {
                SeafarerHookEntryPatch.Helpers.NoteHookFirstHit(hero);
            }

            if (goName != "UpSlash")
            {
                return;
            }

            PlayMakerFSM? fsm = hero?.crestAttacksFSM;
            if (fsm == null || fsm.Fsm?.ActiveStateName != "Idle")
            {
                return;
            }

            GameObject? hookTarget = GetHookTargetSafe(damager);
            if (hookTarget == null)
            {
                return;
            }

            // Ensure this swing actually recorded a DamageTarget for hookTarget
            // (GetLastHookTarget returns stale targets from prior swings when
            // damageTargets is empty, e.g. hitting a prop/breakable).
            if (!TryGetQueuedTarget(damager, hookTarget, out HealthManager? queuedHealth, out HitInstance? queuedHit))
            {
                return;
            }

            HealthManager? targetHealth = queuedHealth ?? hookTarget.GetComponentInParent<HealthManager>();
            bool attachOnLethal = SeafarerReworkedPlugin.AttachOnLethal?.Value ?? false;
            if (!attachOnLethal && targetHealth != null)
            {
                bool willDie = targetHealth.isDead || targetHealth.hp <= 0
                    || (queuedHit != null && targetHealth.hp <= queuedHit.Value.DamageDealt);
                if (willDie)
                {
                    return;
                }
            }

            // Damage-0 gate (vanilla flag2): forward hooks only start when
            // the hit actually dealt damage; mirror that here.
            if (!damager.canWeakHit && (queuedHit == null || queuedHit.Value.DamageDealt <= 0))
            {
                return;
            }

            // No-HP-loss gate: targets whose HP cannot decrease from this
            // hit (already dead, evading, blocking this direction, or
            // immune to nail attacks) don't get hooked either.
            if (!HitWillReduceHp(queuedHit, targetHealth))
            {
                return;
            }

            SeafarerHookEntryPatch.Helpers.UpHookActive = true;
            EnsureStoppers(hero!);
            SetSlashCrtVariable(fsm, damager.gameObject);
            SetTearAnticAnimVariable(fsm);
            fsm.SendEvent("SF HOOK UP");
            if (!_loggedUp)
            {
                _loggedUp = true;
                SeafarerReworkedPlugin.Log?.LogInfo("[Seafarer Reworked] UpSlash first hit -> SF HOOK UP sent.");
            }
        }

        public static void OnSetConfigGroup(HeroController hero)
        {
            if (!SeafarerUtil.IsAnySeafarerEquipped)
            {
                return;
            }

            PlayMakerFSM? fsm = hero.crestAttacksFSM;
            if (fsm != null)
            {
                EnsureVerticalHookFix(fsm);
            }

            ApplyForwardLethalAttach(hero);
            ApplyAttachTime(hero);

            // Up-attack attach: no enemy recoil from the first hit. Zero the
            // UpSlash damager's knockback magnitude (damage itself is unchanged;
            // tear damagers keep their directional knockback).
            DamageEnemies? upDamager = hero.transform.Find("Attacks/Seafarer/UpSlash")?.GetComponent<DamageEnemies>();
            if (upDamager != null && upDamager.magnitudeMult != 0f)
            {
                upDamager.magnitudeMult = 0f;
                SeafarerReworkedPlugin.Log?.LogInfo(
                    "[Seafarer Reworked] UpSlash enemy recoil disabled (magnitudeMult = 0).");
            }

            EnsureStoppers(hero);
        }

        private static bool IsUnderSeafarerAttacks(Transform t)
        {
            for (Transform? cur = t.parent; cur != null; cur = cur.parent)
            {
                if (cur.name == "Seafarer" && cur.parent != null && cur.parent.name == "Attacks")
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Attach duration (Hook/AttachTimeSeconds, 0.35 vanilla .. 0.5):
        /// points the Hooked state's FloatCompare threshold (Hooked Timer vs a
        /// constant) at the configured seconds, and raises the enemy attack
        /// cooldowns by the same delta (Hooked 0.4 + delta, Tear Antic 0.5 +
        /// delta) so protection covers the longer attach. Applied on crest equip
        /// and on setting change; the config range forbids going below vanilla.</summary>
        public static void ApplyAttachTime(HeroController hero)
        {
            PlayMakerFSM? fsmComp = hero.crestAttacksFSM;
            if (fsmComp?.Fsm == null)
            {
                return;
            }

            float seconds = Mathf.Clamp(
                SeafarerReworkedPlugin.AttachTimeSeconds?.Value ?? 0.35f, 0.35f, 0.5f);
            float delta = seconds - 0.35f;

            FsmState? hooked = fsmComp.Fsm.GetState("Hooked");
            if (hooked != null)
            {
                foreach (FsmStateAction action in hooked.Actions)
                {
                    if (action == null || action.GetType().Name != "FloatCompare")
                    {
                        continue;
                    }

                    if (action.GetType().GetField("float1")?.GetValue(action) is not FsmFloat float1
                        || !float1.UseVariable || float1.Name != "Hooked Timer")
                    {
                        continue;
                    }

                    if (action.GetType().GetField("float2")?.GetValue(action) is FsmFloat float2)
                    {
                        float2.UseVariable = false;
                        float2.Value = seconds;
                    }
                }

                SetCooldownDuration(hooked, 0.4f + delta);
            }

            FsmState? tearAntic = fsmComp.Fsm.GetState("Tear Antic");
            if (tearAntic != null)
            {
                SetCooldownDuration(tearAntic, 0.5f + delta);
            }
        }

        private static void SetCooldownDuration(FsmState state, float seconds)
        {
            foreach (FsmStateAction action in state.Actions)
            {
                if (action == null || action.GetType().Name != "SetDamageHeroCooldown")
                {
                    continue;
                }

                if (action.GetType().GetField("Cooldown")?.GetValue(action) is FsmFloat cooldown)
                {
                    cooldown.UseVariable = false;
                    cooldown.Value = seconds;
                }
            }
        }

        /// <summary>Forward-hook lethal routing toggle (Hook/AttachOnLethal): vanilla
        /// seafarer_slash_hook FSMs route DEALT LETHAL DAMAGE to a Send Lethal Event
        /// state instead of hooking. When on, that state's SendEventByName event is
        /// pointed at the damager's own Hook Event (SF HOOK / ALT / WALL / DASH) so
        /// lethal first hits attach like non-lethal ones; when off, the original
        /// lethal event name is restored. The rush (Hook To Enemy H) and Hooked
        /// states also abort the hook when target HP <= 1 (GetHPEveryFrame +
        /// IntCompare), which would cancel a lethal attach even with the routing
        /// swapped — those IntCompare actions are disabled while on and restored
        /// while off. Up-hook lethal attach is gated in OnDoDamage by the
        /// same config value (Hook To Enemy V has no HP check).</summary>
        public static void ApplyForwardLethalAttach(HeroController hero)
        {
            bool on = SeafarerReworkedPlugin.AttachOnLethal?.Value ?? false;

            PlayMakerFSM? crestFsm = hero.crestAttacksFSM;
            if (crestFsm?.Fsm != null)
            {
                foreach (string stateName in new[] { "Hook To Enemy H", "Hooked" })
                {
                    FsmState? state = crestFsm.Fsm.GetState(stateName);
                    if (state == null)
                    {
                        continue;
                    }

                    foreach (FsmStateAction action in state.Actions)
                    {
                        if (action != null && action.GetType().Name == "IntCompare")
                        {
                            action.Enabled = !on;
                        }
                    }
                }
            }

            PruneDestroyedFsmKeys();
            foreach (string damagerName in new[] { "Slash", "AltSlash", "WallSlash", "Dash Stab" })
            {
                GameObject? damagerGo = hero.transform.Find($"Attacks/Seafarer/{damagerName}")?.gameObject;
                if (damagerGo == null)
                {
                    continue;
                }

                foreach (PlayMakerFSM fsmComp in damagerGo.GetComponents<PlayMakerFSM>())
                {
                    FsmState? lethalState = fsmComp.Fsm?.GetState("Send Lethal Event");
                    FsmString? hookEventVar = fsmComp.Fsm?.Variables?.FindFsmString("Hook Event");
                    if (lethalState == null || hookEventVar == null)
                    {
                        continue;
                    }

                    foreach (FsmStateAction action in lethalState.Actions)
                    {
                        if (action == null || action.GetType().Name != "SendEventByName")
                        {
                            continue;
                        }

                        if (action.GetType().GetField("sendEvent")?.GetValue(action) is not FsmString eventName)
                        {
                            continue;
                        }

                        if (!_origLethalEventNames.TryGetValue(fsmComp, out string? original))
                        {
                            original = eventName.Value;
                            _origLethalEventNames[fsmComp] = original;
                        }

                        eventName.UseVariable = false;
                        eventName.Value = on ? hookEventVar.Value : original;
                    }
                }
            }
        }

        private static void PruneDestroyedFsmKeys()
        {
            var dead = new List<PlayMakerFSM>();
            foreach (PlayMakerFSM fsm in _origLethalEventNames.Keys)
            {
                if (fsm == null)
                {
                    dead.Add(fsm!);
                }
            }

            foreach (PlayMakerFSM fsm in dead)
            {
                _origLethalEventNames.Remove(fsm);
            }
        }

        /// <summary>Disables the CheckTrackTriggerCountV2 action in Hook To Enemy V
        /// on the live FSM, once per FSM instance. That action sends Success/Fail
        /// every physics step (stopper trigger count vs 0): at V entry the count
        /// test immediately fires the FINISHED exit (SF Downstab End) before the
        /// rush/trigger can attach. Tracking the FSM reference rather than a global
        /// bool ensures save reloads re-apply it to the new HeroController.</summary>
        private static void EnsureVerticalHookFix(PlayMakerFSM fsmComp)
        {
            if (_verticalFixedFsm == fsmComp)
            {
                return;
            }

            FsmState? vertical = fsmComp.Fsm?.GetState("Hook To Enemy V");
            if (vertical == null)
            {
                return;
            }

            bool disabledAny = false;
            foreach (FsmStateAction action in vertical.Actions)
            {
                if (action != null && action.GetType().Name == "CheckTrackTriggerCountV2" && action.Enabled)
                {
                    action.Enabled = false;
                    disabledAny = true;
                }
            }

            _verticalFixedFsm = fsmComp;
            if (disabledAny)
            {
                SeafarerReworkedPlugin.Log?.LogInfo(
                    "[Seafarer Reworked] Disabled CheckTrackTriggerCountV2 in Hook To Enemy V (instant-exit fix).");
            }
        }

        /// <summary>Creates the vertical stopper objects vanilla references but never
        /// shipped in the prefab: anchors "SF Hook Stopper U"/"SF Hook Stopper D"
        /// (FindChild targets for the Point variable) and the shared trigger stopper
        /// "SF Hook Stopper V".</summary>
        private static void EnsureStoppers(HeroController hero)
        {
            Transform? root = SeafarerSlashReachPatch.Helpers.FindSeafarerRoot(hero);
            if (root == null)
            {
                return;
            }

            EnsureStopperChild(root, "SF Hook Stopper U", withCollider: false);
            EnsureStopperChild(root, "SF Hook Stopper D", withCollider: false);
            EnsureStopperChild(root, "SF Hook Stopper V", withCollider: true);
        }

        private static void EnsureStopperChild(Transform root, string childName, bool withCollider)
        {
            if (root.Find(childName) != null)
            {
                return;
            }

            var go = new GameObject(childName);
            go.transform.SetParent(root, false);
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            Transform? forwardStopper = root.Find("SF Hook Stopper");
            if (forwardStopper != null)
            {
                go.layer = forwardStopper.gameObject.layer;
            }

            if (withCollider)
            {
                var col = go.AddComponent<BoxCollider2D>();
                col.isTrigger = true;
                col.size = new Vector2(2f, 2f);
                col.offset = Vector2.zero;
            }

            SeafarerReworkedPlugin.Log?.LogInfo(
                $"[Seafarer Reworked] Created missing vertical stopper '{childName}' under Attacks/Seafarer.");
        }

        private static GameObject? GetHookTargetSafe(DamageEnemies damager)
        {
            try
            {
                return damager.GetLastHookTarget();
            }
            catch
            {
                return null;
            }
        }

        private static bool TryGetQueuedTarget(
            DamageEnemies damager,
            GameObject hookTarget,
            out HealthManager? healthManager,
            out HitInstance? hitInstance)
        {
            healthManager = null;
            hitInstance = null;
            try
            {
                if (_damageTargetsField?.GetValue(damager) is not IEnumerable targets)
                {
                    return false;
                }

                foreach (object entry in targets)
                {
                    if (_damageTargetType == null)
                    {
                        _damageTargetType = entry.GetType();
                        _entryHookTargetField = _damageTargetType.GetField("hookTarget");
                        _entryHealthManagerField = _damageTargetType.GetField("healthManager");
                        _entryHitField = _damageTargetType.GetField("hit");
                    }

                    if (_entryHookTargetField?.GetValue(entry) is not GameObject entryTarget
                        || entryTarget != hookTarget)
                    {
                        continue;
                    }

                    healthManager = _entryHealthManagerField?.GetValue(entry) as HealthManager;
                    hitInstance = _entryHitField?.GetValue(entry) is HitInstance hit ? hit : null;
                    return true;
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Predicts the queued hit from actually reducing HP, mirroring
        /// HealthManager.Hit's early-outs (already dead, evasion window,
        /// direction blocking, per-type immunity). Fails open (hook allowed) on
        /// any problem.</summary>
        private static bool HitWillReduceHp(HitInstance? queued, HealthManager? health)
        {
            try
            {
                if (health == null)
                {
                    return true;
                }

                if (health.isDead)
                {
                    return false;
                }

                if (_evasionField?.GetValue(health) is float evasion && evasion > 0f)
                {
                    return false;
                }

                if (queued == null)
                {
                    return true;
                }

                HitInstance hit = queued.Value;
                if (!hit.IgnoreBlock)
                {
                    int cardinal = DirectionUtils.GetCardinalDirection(
                        hit.GetActualDirection(health.transform, HitInstance.TargetType.Regular));
                    if (health.IsBlockingByDirection(cardinal, hit.AttackType, hit.SpecialType))
                    {
                        return false;
                    }
                }

                if (hit.AttackType == AttackTypes.Nail
                    && _isImmuneMethod?.Invoke(health, new object[] { hit, true }) is true)
                {
                    return false;
                }

                return true;
            }
            catch
            {
                return true;
            }
        }

        private static void SetSlashCrtVariable(PlayMakerFSM fsmComp, GameObject damager)
        {
            FsmGameObject? variable = fsmComp.Fsm?.Variables?.FindFsmGameObject("Slash Crt");
            if (variable != null)
            {
                variable.Value = damager;
            }
        }

        private static void SetTearAnticAnimVariable(PlayMakerFSM fsmComp)
        {
            FsmString? variable = fsmComp.Fsm?.Variables?.FindFsmString("Tear Antic Anim");
            if (variable == null)
            {
                return;
            }

            variable.Value = "Slash Tear Antic";
            if (!_loggedTearAnticVar)
            {
                _loggedTearAnticVar = true;
                SeafarerReworkedPlugin.Log?.LogInfo(
                    "[Seafarer Reworked] Tear Antic Anim variable -> \"Slash Tear Antic\" (up hook tear follow-up).");
            }
        }
    }
}
