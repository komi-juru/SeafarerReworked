using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace Silksong.SeafarerReworked.Patches;

/// <summary>
/// 위/아래 훅의 Hooked 진입을 바닐라 방식 그대로 완성한다 (신규 config 없음).
///
/// Vanilla forward hooks work because every piece exists: slash FSM trigger →
/// SF Hook setup → stopper objects → Hook To Enemy H rush → stopper trigger →
/// Bump/Snap → Hooked → Tear Antic → Tear. The up/down paths were left
/// unfinished in vanilla data: no trigger FSM on plain UpSlash/Downstab, no
/// SF Hook Stopper U/V/D objects in the prefab (only the forward Stopper), no
/// Tear Antic Anim assignment, and SF Hook Down has no incoming transition.
///
/// Completion here only supplies the missing pieces, then lets the vanilla
/// FSM run everything else untouched:
/// - Sender patch sends SF HOOK UP / SF HOOK DOWN on first hit (the trigger
///   FSMs forward slashes already have, added for up/down) and wires the one
///   missing down transition.
/// - This patch creates the missing stopper anchor objects U/D and the shared
///   trigger stopper V under Attacks/Seafarer (see EnsureStoppers in the sender
///   patch), so vanilla SF Hook Up/Down positioning and Hook To Enemy V's
///   Trigger2dEvent fire HOOK into Hooked exactly as designed.
/// - Rush movement is vanilla rigidbody velocity, applied at physics time
///   (the FSM's every-frame SetVelocity2d would otherwise overwrite Y with 0
///   before integration), at the same 50 u/s magnitude as the vanilla forward
///   rush (Hook To Enemy H).
/// - Tear Antic Anim is held at the normal-attack clip ("Slash Tear Antic") —
///   no dedicated up/down antic clip exists in the Seafarer anim lib.
/// - Tear velocity is vanilla: the Tear state's SetVelocityByScale applies the
///   preset Tear Velocity (forward X ±35; up Y −35; down Y +35) with
///   DecelerateV2 (×0.9 per physics step) — a reverse lunge opposite the rush
///   direction, exactly like forward tears (whose rush is −50 vs tear +35).
///   Nothing is overridden.
/// Lethal hits never start a hook at all (vanilla routes them to the lethal
/// event), matching the forward slash-hook FSM.
/// Directional tear: while Hooked/Drop/Tear Antic (any hook, incl. vanilla
/// forward), holding Down/Up arms the downward/upward tear motion set
/// (anim + damager + Y velocity) for the upcoming Tear; no vertical input
/// leaves the entry-path tear untouched.
/// With Hook/AttachOnLethal on, lethal Die() calls against the hooked enemy
/// are deferred until the attach ends (death motion plays afterwards), and a
/// target destroyed outright mid-attach is swapped to a corpse anchor
/// (vanilla HP checks are disabled by the same toggle).
/// Attach protection is vanilla's too: Hooked/Tear Antic enemy DamageHero
/// cooldowns once Hooked is reached, same as forward hooks. No added timer.
/// </summary>
[HarmonyPatch(typeof(HeroController), "Update")]
internal static class SeafarerHookEntryPatch
{
    /// <summary>Set by SeafarerUpDownHookPatch when an UpSlash hit sends SF HOOK UP.</summary>
    internal static bool UpHookActive;

    private static FsmString? _tearAnticAnimVar;
    private static FsmString? _tearAnimVar;
    private static FsmBool? _isAltVar;
    private static FsmGameObject? _slashTearCrtVar;
    private static FsmGameObject? _heavyCrtVar;
    private static FsmGameObject? _heavyDamagerVar;
    private static FsmFloat? _tearVelXVar;
    private static FsmFloat? _tearVelYVar;
    private static PlayMakerFSM? _varsFsm;
    private static HeroController? _damagerHero;
    private static GameObject? _downTearDamager;
    private static GameObject? _upTearDamager;
    private static GameObject? _slashTearDamager;
    private static readonly Dictionary<DamageEnemies, float> _origDamagerDirs = new();
    private static FieldInfo? _inputHandlerField;
    private static PropertyInfo? _inputActionsProp;
    private static FieldInfo? _inputActionsField;
    private static object? _inputActionsHandler;
    private static object? _inputActions;
    private static int _latchedVertical;
    private static bool _hookFlowActive;
    private static int _heldAtHit;
    private static int _latchedHorizontal;
    private static float? _tearMotionAngle;

    private sealed class RendFollower
    {
        public GameObject Instance = null!;
        public Transform Target = null!;
        public Vector3 Offset;
    }

    private static readonly List<RendFollower> _rendFollowers = new();
    private static int _heldAtHitHorizontal;
    private static GameObject? _corpseAnchor;
    private static GameObject? _dyingTarget;

    private struct PendingDeath
    {
        public HealthManager Health;
        public float? AttackDirection;
        public AttackTypes AttackType;
        public NailElements NailElement;
        public GameObject DamageSource;
        public bool IgnoreEvasion;
        public float CorpseFlingMultiplier;
        public bool OverrideSpecialDeath;
        public bool DisallowDropFling;
    }

    private static readonly List<PendingDeath> _pendingDeaths = new();
    private static int _pendingSilkBonus;
    private static bool _releasingDeaths;
    private static HealthManager? _frozenHealth;
    private static Rigidbody2D? _frozenRb;
    private static RigidbodyConstraints2D _frozenConstraints;
    private static readonly List<(Behaviour Component, bool WasEnabled)> _frozenBehaviours = new();
    private static readonly List<FsmStateAction> _frozenListenActions = new();
    private static Transform? _frozenRoot;
    private static Vector3 _frozenPos;
    private static Quaternion _frozenRot;
    private static Vector3 _lastHookTargetPos;
    private static bool _hasLastTargetPos;

    [HarmonyPostfix]
    private static void Postfix(HeroController __instance)
    {
        PlayMakerFSM? fsmComp = __instance.crestAttacksFSM;
        string? state = fsmComp?.Fsm?.ActiveStateName;

        // rend_gout bursts track their enemy (spawn offset preserved).
        for (int i = _rendFollowers.Count - 1; i >= 0; i--)
        {
            RendFollower follower = _rendFollowers[i];
            if (follower.Instance == null || follower.Target == null || !follower.Instance.activeInHierarchy)
            {
                _rendFollowers.RemoveAt(i);
                continue;
            }

            follower.Instance.transform.position = follower.Target.position + follower.Offset;
        }

        // Latch vertical direction pressed after the first hit (hook flow:
        // setups/rush/prep), so tapping a direction during the approach or
        // prep and releasing still selects the tear direction. The direction
        // already held at the hit moment (e.g. Up for an up attack) is the
        // baseline and never latches: no post-hit key = vanilla default tear.
        if (_hookFlowActive && state != null
            && (IsHookWindowState(state) || state.StartsWith("SF Hook") || state.Contains("Hook To Enemy")))
        {
            int heldSign = HeldVerticalSign(__instance);
            if (heldSign != 0 && heldSign != _heldAtHit)
            {
                _latchedVertical = heldSign;
            }

            int heldSignH = HeldHorizontalSign(__instance);
            if (heldSignH != 0 && heldSignH != _heldAtHitHorizontal)
            {
                _latchedHorizontal = heldSignH;
            }
        }
        else if (state == null || state == "Idle" || state == "End" || state == "Cancel")
        {
            _hookFlowActive = false;
            _latchedVertical = 0;
            _latchedHorizontal = 0;
            _heldAtHit = 0;
            _latchedHorizontal = 0;
            _heldAtHitHorizontal = 0;
        }

        // Maintain attachment after the target dies (AttachOnLethal on):
        // swap Hooked/Attack Target to a corpse anchor at the death spot.
        MaintainAttachOnDeadTarget(fsmComp, state);

        // Deferred-death enemy: freeze it while attached (it must not move
        // until its death motion plays), and replay the death once the
        // attach ends (Drop entry or any non-hook state).
        if (_pendingDeaths.Count > 0)
        {
            bool attachEnded = state == null || state == "Drop"
                || (!IsHookWindowState(state) && !state.StartsWith("SF Hook") && !state.Contains("Hook To Enemy"));
            if (attachEnded)
            {
                UnfreezeHookedEnemy();
                ReleasePendingDeaths();
            }
            else if (SeafarerReworkedPlugin.AttachOnLethal?.Value == true)
            {
                EnsureHookedEnemyFrozen(fsmComp);
                if (_frozenRb != null)
                {
                    _frozenRb.linearVelocity = Vector2.zero;
                }
            }
        }

        // Lethal-attach silk bonus — DISABLED (commented out per user request):
        // granted once the hero has detached (attach fully over:
        // End/Idle/Cancel), not at the death moment.
        // if (_pendingSilkBonus > 0 && (state == "End" || state == "Idle" || state == "Cancel"))
        // {
        //     int bonus = _pendingSilkBonus;
        //     _pendingSilkBonus = 0;
        //     __instance.AddSilk(bonus, heroEffect: false);
        // }

        // Hold the attach for the enemy's death motion: while on the corpse
        // anchor with the dying target still alive (death anim playing), keep
        // Hooked Timer at 0 so the auto-DROP never fires; once the dying
        // target is destroyed (death motion finished), DROP normally.
        if (SeafarerReworkedPlugin.AttachOnLethal?.Value == true
            && _corpseAnchor != null
            && state == "Hooked"
            && fsmComp?.Fsm?.Variables != null
            && fsmComp.Fsm.Variables.FindFsmGameObject("Hooked Target")?.Value == _corpseAnchor)
        {
            if (_dyingTarget == null)
            {
                fsmComp.SendEvent("DROP");
            }
            else
            {
                FsmFloat? hookedTimer = fsmComp.Fsm.Variables.FindFsmFloat("Hooked Timer");
                if (hookedTimer != null)
                {
                    hookedTimer.Value = 0f;
                }
            }
        }

        // Directional tear selection for every hook (including vanilla forward):
        // while attached (Hooked/Drop/Tear Antic), holding Down selects the down
        // tear and holding Up selects the up tear for the upcoming Tear state.
        if (state == "Hooked" || state == "Drop" || state == "Tear Antic")
        {
            ApplyDirectionalTear(__instance, fsmComp);
        }

        if (!UpHookActive)
        {
            return;
        }

        if (!SeafarerUtil.IsAnySeafarerEquipped)
        {
            UpHookActive = false;
            _latchedVertical = 0;
            _latchedHorizontal = 0;
            return;
        }

        if (state == null || !IsHookWindowState(state))
        {
            UpHookActive = false;
            _latchedVertical = 0;
            _latchedHorizontal = 0;
            return;
        }

        if (fsmComp?.Fsm?.Variables == null)
        {
            return;
        }

        if (_varsFsm != fsmComp)
        {
            _varsFsm = fsmComp;
            _tearAnticAnimVar = fsmComp.Fsm.Variables.FindFsmString("Tear Antic Anim");
        }

        // Normal-attack tear antic clip for the whole hook window (no dedicated
        // up/down antic clip exists; see class summary).
        if (_tearAnticAnimVar != null && _tearAnticAnimVar.Value != "Slash Tear Antic")
        {
            _tearAnticAnimVar.Value = "Slash Tear Antic";
        }

    }


    /// <summary>Rush velocity at physics time (see class summary). Mirrors Hook To
    /// Enemy V's own velocity writes: x = target vx, y = rush speed toward the
    /// target along Y (judged on Y only, like SF Hook Up/Down's GetYDistance;
    /// forward hooks judge on X in Hook To Enemy H).</summary>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(HeroController), "FixedUpdate")]
    private static void FixedUpdatePostfix(HeroController __instance)
    {
        // Frozen deferred-death enemy: clamp its transform every physics step
        // so no movement driver (FSM/script/physics) can displace it.
        if (_frozenRoot != null)
        {
            _frozenRoot.position = _frozenPos;
            _frozenRoot.rotation = _frozenRot;
            if (_frozenRb != null)
            {
                _frozenRb.linearVelocity = Vector2.zero;
            }
        }

        if (!UpHookActive || __instance.Body == null)
        {
            return;
        }

        PlayMakerFSM? fsmComp = __instance.crestAttacksFSM;
        if (fsmComp?.Fsm?.ActiveStateName != "Hook To Enemy V")
        {
            return;
        }

        GameObject? target = fsmComp.Fsm.Variables?.FindFsmGameObject("Hooked Target")?.Value;
        if (target == null)
        {
            return;
        }

        Rigidbody2D? targetRb = target.GetComponent<Rigidbody2D>();
        // Same rush magnitude as vanilla forward hooks (Hook To Enemy H uses
        // SetVelocityByScale speed -50); 50 u/s also covers max reach 2.0
        // (~7.8 units) well inside the 0.25s Wait window.
        float speed = 50f;
        __instance.Body.linearVelocity = new Vector2(
            targetRb != null ? targetRb.linearVelocity.x : 0f,
            speed);
    }

    /// <summary>Keep the attached state after the target dies (only with
    /// Hook/AttachOnLethal on; HP<=1 checks are already disabled then, and
    /// lethal Die() calls are deferred by DiePrefix until the attach ends).
    /// While the target is merely dying (HP<=0) it stays the real enemy; only
    /// if it is destroyed outright mid-attach do the Hooked/Attack Target vars
    /// point at a persistent corpse anchor (kinematic body + trigger box on
    /// the target's layer) at the last position, and the caller holds Hooked
    /// Timer at 0 / DROPs once settled. Off = vanilla.</summary>
    private static void MaintainAttachOnDeadTarget(PlayMakerFSM? fsmComp, string? state)
    {
        if (state == null)
        {
            _dyingTarget = null;
            return;
        }

        bool inWindow = state == "Hooked" || state == "Drop" || state == "Snap To Box?"
            || state.Contains("Hook To Enemy") || state.StartsWith("Tear") || state.StartsWith("Bump");
        if (!inWindow)
        {
            _dyingTarget = null;
            return;
        }

        if (!(SeafarerReworkedPlugin.AttachOnLethal?.Value ?? false)
            || fsmComp?.Fsm?.Variables == null)
        {
            return;
        }

        FsmVariables vars = fsmComp.Fsm.Variables;
        FsmGameObject? hookedTargetVar = vars.FindFsmGameObject("Hooked Target");
        FsmGameObject? attackTargetVar = vars.FindFsmGameObject("Attack Target");
        GameObject? target = hookedTargetVar?.Value;
        if (target != null && target != _corpseAnchor)
        {
            // Alive target (including HP<=0 with death deferred by the Die
            // prefix): no anchor swap — follow/stopper keep using the real
            // enemy until its death motion is replayed after the attach.
            _lastHookTargetPos = target.transform.position;
            _hasLastTargetPos = true;
            return;
        }
        else if (target == null && _hasLastTargetPos)
        {
            SwapTargetsToAnchor(hookedTargetVar, attackTargetVar, null);
        }
    }

    private static void SwapTargetsToAnchor(FsmGameObject? hookedTargetVar, FsmGameObject? attackTargetVar, GameObject? dyingTarget)
    {
        _dyingTarget = dyingTarget;

        if (_corpseAnchor == null)
        {
            _corpseAnchor = new GameObject("SF Corpse Anchor (SeafarerReworked)");
            Rigidbody2D anchorBody = _corpseAnchor.AddComponent<Rigidbody2D>();
            anchorBody.bodyType = RigidbodyType2D.Kinematic;
            BoxCollider2D anchorCol = _corpseAnchor.AddComponent<BoxCollider2D>();
            anchorCol.isTrigger = true;
            anchorCol.size = new Vector2(2f, 2f);
        }

        _corpseAnchor.transform.position = dyingTarget != null ? dyingTarget.transform.position : _lastHookTargetPos;
        if (dyingTarget != null)
        {
            _corpseAnchor.layer = dyingTarget.layer;
        }

        if (hookedTargetVar != null && hookedTargetVar.Value != _corpseAnchor)
        {
            hookedTargetVar.Value = _corpseAnchor;
        }

        if (attackTargetVar != null && attackTargetVar.Value != _corpseAnchor)
        {
            attackTargetVar.Value = _corpseAnchor;
        }
    }

    /// <summary>Directional tear selection: while Hooked (or Drop/Tear Antic),
    /// holding Down arms the down tear and holding Up arms the up tear by
    /// rewriting the same FSM variables the hook setup states set (Tear Anim,
    /// Slash Tear Crt damager, Tear Velocity): Down → downward tear motion
    /// (UpSlash Tear set, Y −35), Up → upward tear motion (Downstab Tear set,
    /// Y +35) — tear sets are named by entry attack, so keys map by motion
    /// direction, not name. Left/Right → entry tear with X velocity toward
    /// the pressed key (no input = vanilla reverse tear toward hero's side).
    /// No direction
    /// input = entry-path tear unchanged. Tear Antic Anim is left alone (no
    /// up/down antic clip exists; the normal antic plays regardless).
    /// Enhanced (Heavy) tears bypass Slash Tear Crt and use the separate
    /// Slash Tear Heavy Crt/Damager vars, so those are aligned the same way
    /// (direction + GO rotation, facing-compensated).</summary>
    private static void ApplyDirectionalTear(HeroController hero, PlayMakerFSM? fsmComp)
    {
        if (fsmComp?.Fsm?.Variables == null)
        {
            return;
        }

        // Parent (hero) scale.x sign mirrors local Z rotations in world
        // space: compensate so rotated damager sprites face the motion.
        float heroScaleSign = hero.transform.localScale.x < 0f ? -1f : 1f;

        // Heavy GO x-offset goes toward the facing/enemy side (world-right
        // when facing right, world-left when facing left).
        float offsetDirSign = hero.cState.facingRight ? 1f : -1f;

        bool downHeld = IsDirectionHeld(hero, "Down") || IsDirectionHeld(hero, "RsDown", rawThresholdOnly: true);
        bool upHeld = IsDirectionHeld(hero, "Up") || IsDirectionHeld(hero, "RsUp", rawThresholdOnly: true);
        bool leftHeld = IsDirectionHeld(hero, "Left") || IsDirectionHeld(hero, "RsLeft", rawThresholdOnly: true);
        bool rightHeld = IsDirectionHeld(hero, "Right") || IsDirectionHeld(hero, "RsRight", rawThresholdOnly: true);
        bool verticalHeld = downHeld != upHeld;
        bool horizontalHeld = leftHeld != rightHeld;
        if (!verticalHeld && !horizontalHeld && _latchedVertical != 0)
        {
            // No direction held right now: fall back to the vertical direction
            // tapped during the prep window. A held sideways key takes
            // precedence over the latch.
            downHeld = _latchedVertical < 0;
            upHeld = _latchedVertical > 0;
            verticalHeld = true;
        }

        if (!verticalHeld && !horizontalHeld && _latchedHorizontal != 0)
        {
            // Same post-hit latch for sideways taps during the approach.
            rightHeld = _latchedHorizontal > 0;
            leftHeld = _latchedHorizontal < 0;
            horizontalHeld = true;
        }

        if (downHeld && IsAttachedNearGround(hero, fsmComp))
        {
            // Attached at the ground: no downward tear (it would slam into
            // the floor). Falls through to horizontal/default below.
            downHeld = false;
            verticalHeld = downHeld != upHeld;
        }

        if (!verticalHeld && !horizontalHeld)
        {
            RestoreDamagerDirs();
            return;
        }

        FsmVariables vars = fsmComp.Fsm.Variables;
        if (_varsFsm != fsmComp)
        {
            _varsFsm = fsmComp;
            _tearAnticAnimVar = vars.FindFsmString("Tear Antic Anim");
            _tearAnimVar = vars.FindFsmString("Tear Anim");
            _isAltVar = vars.FindFsmBool("Is Alt");
            _slashTearCrtVar = vars.FindFsmGameObject("Slash Tear Crt");
            _heavyCrtVar = vars.FindFsmGameObject("Slash Tear Heavy Crt");
            _heavyDamagerVar = vars.FindFsmGameObject("Slash Tear Heavy Damager");
            _tearVelXVar = vars.FindFsmFloat("Tear Velocity X");
            _tearVelYVar = vars.FindFsmFloat("Tear Velocity Y");
        }

        if (_damagerHero != hero)
        {
            _damagerHero = hero;
            _downTearDamager = hero.transform.Find("Attacks/Seafarer/Downstab Tear")?.gameObject;
            _upTearDamager = hero.transform.Find("Attacks/Seafarer/UpSlash Tear")?.gameObject;
            _slashTearDamager = hero.transform.Find("Attacks/Seafarer/Slash Tear")?.gameObject;
        }

        if (downHeld)
        {
            // Downward tear motion = UpSlash Tear set (named by entry attack):
            // its anim slashes down and vanilla pairs it with Y −35 velocity.
            if (_tearAnimVar != null && _tearAnimVar.Value != "UpSlash Tear")
            {
                _tearAnimVar.Value = "UpSlash Tear";
            }

            if (_slashTearCrtVar != null && _upTearDamager != null && _slashTearCrtVar.Value != _upTearDamager)
            {
                _slashTearCrtVar.Value = _upTearDamager;
            }

            if (_tearVelXVar != null)
            {
                _tearVelXVar.Value = 0f;
            }

            if (_tearVelYVar != null)
            {
                _tearVelYVar.Value = -35f;
            }

            // Face slash/death particles with the tear motion (down = 270):
            // damager direction drives both cardinal particle orientation
            // and corpse fling (knockback follows the same direction here).
            // The damager GO's own slash sprite (enhanced/heavy tear) is
            // authored horizontal and reversed, so rotate the GO to the
            // motion plus a 180 flip (mirror X then Y).
            _tearMotionAngle = 270f;

            // Enhanced (Heavy) tears ignore Slash Tear Crt: they activate
            // Slash Tear Heavy Crt and damage via Slash Tear Heavy Damager.
            // Align both to the downward motion too. The heavy GO origin
            // sits off to the back side of the hero, so the downward slash
            // hangs away from the enemy: shift it toward the facing side.
            SetKnockbackOpposite(_heavyDamagerVar?.Value, 270f);
            SetDamagerRotation(_heavyCrtVar?.Value, 90f * heroScaleSign);
            SetDamagerOffset(_heavyCrtVar?.Value, 0.75f * offsetDirSign, heroScaleSign, heroScaleSign < 0f ? -1.5f : 0f);

            // Down tear enhanced sprite baseline (both facings confirmed
            // in-game): MirrorX and MirrorY both follow facing-left.
            SetDamagerMirrorX(_heavyCrtVar?.Value, heroScaleSign > 0f);
            SetDamagerMirrorY(_heavyCrtVar?.Value, heroScaleSign > 0f);
        }
        else if (upHeld)
        {
            // Upward tear motion = Downstab Tear set (named by entry attack):
            // its anim slashes up and vanilla pairs it with Y +35 velocity.
            if (_tearAnimVar != null && _tearAnimVar.Value != "Downstab Tear")
            {
                _tearAnimVar.Value = "Downstab Tear";
            }

            if (_slashTearCrtVar != null && _downTearDamager != null && _slashTearCrtVar.Value != _downTearDamager)
            {
                _slashTearCrtVar.Value = _downTearDamager;
            }

            if (_tearVelXVar != null)
            {
                _tearVelXVar.Value = 0f;
            }

            if (_tearVelYVar != null)
            {
                _tearVelYVar.Value = 35f;
            }

            // Face slash/death particles with the tear motion (up = 90;
            // GO sprite gets the same 180 flip as the down tear).
            _tearMotionAngle = 90f;

            // Enhanced (Heavy) tear damager/sprite: align upward (see above),
            // with the same world-right x-offset shift as the down tear.
            SetKnockbackOpposite(_heavyDamagerVar?.Value, 90f);
            SetDamagerRotation(_heavyCrtVar?.Value, -90f * heroScaleSign);
            SetDamagerOffset(_heavyCrtVar?.Value, 0.75f * offsetDirSign, heroScaleSign, heroScaleSign < 0f ? -1.5f : 0f);

            // Baseline mirrors confirmed in-game (facing right: X off/Y on;
            // facing left: X on/Y off), i.e. MirrorX = facing-left,
            // MirrorY = facing-right.
            SetDamagerMirrorX(_heavyCrtVar?.Value, heroScaleSign > 0f);
            SetDamagerMirrorY(_heavyCrtVar?.Value, heroScaleSign < 0f);
        }
        else
        {
            // Horizontal: become the normal plain-attack tear (Slash Tear
            // anim + damager, Y +15 like vanilla forward) with velocity toward
            // the pressed key (Left tears left, Right tears right — through
            // the enemy). With no sideways input the entry-path tear stands:
            // vanilla reverse tear exits toward the hero's own side.
            // SetVelocityByScale applies vx = speed * sign(scale.x).
            if (_tearAnimVar != null && _tearAnimVar.Value != "Slash Tear")
            {
                _tearAnimVar.Value = "Slash Tear";
            }

            if (_slashTearCrtVar != null && _slashTearDamager != null && _slashTearCrtVar.Value != _slashTearDamager)
            {
                _slashTearCrtVar.Value = _slashTearDamager;
            }

            if (_isAltVar != null)
            {
                _isAltVar.Value = false;
            }

            if (_tearVelYVar != null)
            {
                _tearVelYVar.Value = 15f;
            }
            float scaleSign = hero.transform.localScale.x >= 0f ? 1f : -1f;
            float desiredWorldSign = rightHeld ? 1f : -1f;
            if (_tearVelXVar != null)
            {
                _tearVelXVar.Value = desiredWorldSign * scaleSign * 35f;
            }

            // Sideways tears look opposite the movement while passing through
            // the enemy (front-stab anim mirrored: reverse strike over the
            // enemy, same look in both pressed directions). Facing is read
            // from cState.facingRight (scale.x sign is inverted vs facing in
            // this game: facing right = scale.x < 0, per the forward rush's
            // SetVelocityByScale speed of -50); FlipSprite keeps scale and
            // facingRight in sync. Velocity recomputes against the new sign
            // next poll; world velocity unchanged.
            float facingWorldSign = hero.cState.facingRight ? 1f : -1f;
            if (desiredWorldSign == facingWorldSign)
            {
                hero.FlipSprite();
            }

            // Sideways tear hits from the far side: enemy recoils opposite the
            // tear movement (rightward tear -> leftward recoil, and vice versa).
            _tearMotionAngle = null;
            SetKnockbackOpposite(_slashTearCrtVar?.Value, rightHeld ? 180f : 0f);

        }
    }

    /// <summary>True when the hero is grounded or the hooked target sits within
    /// 1.5 units above a solid collider below (ground/platform): downward
    /// tear selection is suppressed there.</summary>
    private static bool IsAttachedNearGround(HeroController hero, PlayMakerFSM? fsmComp)
    {
        if (hero.cState.onGround)
        {
            return true;
        }

        GameObject? target = fsmComp?.Fsm?.Variables?.FindFsmGameObject("Hooked Target")?.Value;
        if (target == null)
        {
            return false;
        }

        foreach (RaycastHit2D hit in Physics2D.RaycastAll(target.transform.position, Vector2.down, 1.5f))
        {
            Collider2D col = hit.collider;
            if (col == null || col.isTrigger)
            {
                continue;
            }

            Transform t = col.transform;
            if (t.IsChildOf(hero.transform) || t.IsChildOf(target.transform))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    /// <summary>Points a tear damager's knockback opposite the tear movement
    /// (as if struck from the far side): rotates its local direction by the
    /// delta to the desired world angle, accounting for the damager's own
    /// flip-if-scale-negative handling via GetDirection(). Originals are
    /// cached and restored when no direction is held.</summary>
    private static void SetKnockbackOpposite(GameObject? damagerGo, float desiredWorldAngle)
    {
        DamageEnemies? damager = damagerGo != null ? damagerGo.GetComponent<DamageEnemies>() : null;
        if (damager == null)
        {
            return;
        }

        if (!_origDamagerDirs.ContainsKey(damager))
        {
            _origDamagerDirs[damager] = damager.direction;
        }

        float delta = Mathf.DeltaAngle(damager.GetDirection(), desiredWorldAngle);
        damager.SetDirection(damager.direction + delta);
    }

    private static readonly Dictionary<GameObject, Quaternion> _origDamagerRots = new();
    private static readonly Dictionary<GameObject, Vector3> _origDamagerPoss = new();

    /// <summary>Shifts a damager GO by a world-space X delta (facing-compensated
    /// via the hero scale sign). Original position cached for restore.</summary>
    private static void SetDamagerOffset(GameObject? damagerGo, float worldDx, float heroScaleSign, float worldDy = 0f)
    {
        if (damagerGo == null)
        {
            return;
        }

        if (!_origDamagerPoss.TryGetValue(damagerGo, out Vector3 origPos))
        {
            origPos = damagerGo.transform.localPosition;
            _origDamagerPoss[damagerGo] = origPos;
        }

        damagerGo.transform.localPosition = new Vector3(
            origPos.x + worldDx * heroScaleSign, origPos.y + worldDy, origPos.z);
    }

    private static readonly Dictionary<GameObject, Vector3> _origDamagerScales = new();

    private static void SetDamagerMirrorX(GameObject? damagerGo, bool mirror)
    {
        if (damagerGo == null)
        {
            return;
        }

        if (!_origDamagerScales.TryGetValue(damagerGo, out Vector3 orig))
        {
            orig = damagerGo.transform.localScale;
            _origDamagerScales[damagerGo] = orig;
        }

        damagerGo.transform.localScale = new Vector3(mirror ? -orig.x : orig.x, orig.y, orig.z);
    }

    private static void SetDamagerMirrorY(GameObject? damagerGo, bool mirror)
    {
        if (damagerGo == null)
        {
            return;
        }

        if (!_origDamagerScales.TryGetValue(damagerGo, out Vector3 orig))
        {
            orig = damagerGo.transform.localScale;
            _origDamagerScales[damagerGo] = orig;
        }

        Vector3 cur = damagerGo.transform.localScale;
        damagerGo.transform.localScale = new Vector3(cur.x, mirror ? -orig.y : orig.y, orig.z);
    }

    private static void SetDamagerRotation(GameObject? damagerGo, float zAngle)
    {
        if (damagerGo == null)
        {
            return;
        }

        if (!_origDamagerRots.ContainsKey(damagerGo))
        {
            _origDamagerRots[damagerGo] = damagerGo.transform.localRotation;
        }

        damagerGo.transform.localRotation = Quaternion.Euler(0f, 0f, zAngle);
    }

    private static void RestoreDamagerDirs()
    {
        _tearMotionAngle = null;
        foreach (KeyValuePair<DamageEnemies, float> entry in _origDamagerDirs)
        {
            if (entry.Key != null)
            {
                entry.Key.SetDirection(entry.Value);
            }
        }

        foreach (KeyValuePair<GameObject, Quaternion> entry in _origDamagerRots)
        {
            if (entry.Key != null)
            {
                entry.Key.transform.localRotation = entry.Value;
            }
        }

        foreach (KeyValuePair<GameObject, Vector3> entry in _origDamagerPoss)
        {
            if (entry.Key != null)
            {
                entry.Key.transform.localPosition = entry.Value;
            }
        }

        foreach (KeyValuePair<GameObject, Vector3> entry in _origDamagerScales)
        {
            if (entry.Key != null)
            {
                entry.Key.transform.localScale = entry.Value;
            }
        }
    }

    /// <summary>Current vertical direction sign from held keys: Down -1, Up +1,
    /// both/neither 0. Called by SeafarerUpDownHookPatch at first-hit time.</summary>
    internal static int HeldVerticalSign(HeroController hero)
    {
        bool downHeld = IsDirectionHeld(hero, "Down") || IsDirectionHeld(hero, "RsDown", rawThresholdOnly: true);
        bool upHeld = IsDirectionHeld(hero, "Up") || IsDirectionHeld(hero, "RsUp", rawThresholdOnly: true);
        return downHeld != upHeld ? (downHeld ? -1 : 1) : 0;
    }

    /// <summary>Marks hook-flow start at a plain-slash first hit: snapshots the
    /// direction held at that moment as baseline so the attack input itself
    /// (e.g. Up for an up attack) never latches as a tear-direction choice.</summary>
    internal static void NoteHookFirstHit(HeroController hero)
    {
        _hookFlowActive = true;
        _heldAtHit = HeldVerticalSign(hero);
        _heldAtHitHorizontal = HeldHorizontalSign(hero);
        _latchedVertical = 0;
        _latchedHorizontal = 0;
    }

    /// <summary>Current horizontal direction sign from held keys/sticks:
    /// Left -1, Right +1, both/neither 0. Right-stick Rs* actions are read
    /// raw-threshold-only (their IsPressed sticks true from neutral drift,
    /// which cancelled the vertical xor checks).</summary>
    internal static int HeldHorizontalSign(HeroController hero)
    {
        bool leftHeld = IsDirectionHeld(hero, "Left") || IsDirectionHeld(hero, "RsLeft", rawThresholdOnly: true);
        bool rightHeld = IsDirectionHeld(hero, "Right") || IsDirectionHeld(hero, "RsRight", rawThresholdOnly: true);
        return leftHeld != rightHeld ? (rightHeld ? 1 : -1) : 0;
    }

    /// <summary>Reads an InputAction's IsPressed via the hero's private
    /// InputHandler (same source the FSM ListenFor* actions use). Cached
    /// reflection; returns false on any failure (tear selection then no-ops).</summary>
    private static PropertyInfo? _rawValueProp;

    private static bool IsDirectionHeld(HeroController hero, string actionName, bool rawThresholdOnly = false)
    {
        try
        {
            _inputHandlerField ??= typeof(HeroController).GetField(
                "inputHandler", BindingFlags.NonPublic | BindingFlags.Instance);
            object? handler = _inputHandlerField?.GetValue(hero);
            if (handler == null)
            {
                return false;
            }

            if (!ReferenceEquals(_inputActionsHandler, handler) || _inputActions == null)
            {
                _inputActionsHandler = handler;
                _inputActionsProp ??= handler.GetType().GetProperty(
                    "inputActions", BindingFlags.Public | BindingFlags.Instance);
                _inputActionsField ??= handler.GetType().GetField(
                    "inputActions", BindingFlags.Public | BindingFlags.Instance);
                _inputActions = _inputActionsProp?.GetValue(handler) ?? _inputActionsField?.GetValue(handler);
            }

            if (_inputActions == null)
            {
                return false;
            }

            Type actionsType = _inputActions.GetType();
            object? action = actionsType.GetProperty(actionName, BindingFlags.Public | BindingFlags.Instance)?.GetValue(_inputActions)
                ?? actionsType.GetField(actionName, BindingFlags.Public | BindingFlags.Instance)?.GetValue(_inputActions);
            if (action == null)
            {
                return false;
            }

            if (!rawThresholdOnly)
            {
                object? pressed = action.GetType().GetProperty(
                    "IsPressed", BindingFlags.Public | BindingFlags.Instance)?.GetValue(action);
                if (pressed is bool held && held)
                {
                    return true;
                }
            }

            // Analog fallback (stick axes): the right-stick Rs* actions read
            // IsPressed=true from neutral drift, so they are read raw-only
            // above; discrete actions also accept a pushed axis this way.
            _rawValueProp ??= action.GetType().GetProperty(
                "RawValue", BindingFlags.Public | BindingFlags.Instance);
            object? raw = _rawValueProp?.GetValue(action);
            return raw is float rawValue && rawValue > 0.5f;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Defers lethal Die() calls against the hooked enemy while the
    /// attach is in progress (AttachOnLethal on): the death is captured and
    /// replayed by ReleasePendingDeaths once the attach ends, so the enemy's
    /// death motion plays after the attach instead of during it.</summary>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(HealthManager), "Die", new Type[]
    {
        typeof(float?), typeof(AttackTypes), typeof(NailElements), typeof(GameObject),
        typeof(bool), typeof(float), typeof(bool), typeof(bool),
    })]
    private static bool DiePrefix(
        HealthManager __instance,
        float? attackDirection, AttackTypes attackType, NailElements nailElement,
        GameObject damageSource, bool ignoreEvasion, float corpseFlingMultiplier,
        bool overrideSpecialDeath, bool disallowDropFling)
    {
        if (_releasingDeaths || __instance == null || __instance.isDead
            || !(SeafarerReworkedPlugin.AttachOnLethal?.Value ?? false))
        {
            return true;
        }

        HeroController? hero = HeroController.SilentInstance;
        PlayMakerFSM? fsmComp = hero?.crestAttacksFSM;
        string? state = fsmComp?.Fsm?.ActiveStateName;
        if (hero == null || fsmComp?.Fsm?.Variables == null || state == null)
        {
            return true;
        }

        bool inHookFlow = UpHookActive || IsHookWindowState(state)
            || state.StartsWith("SF Hook") || state.Contains("Hook To Enemy");
        if (!inHookFlow)
        {
            return true;
        }

        GameObject? hookedTarget = fsmComp.Fsm.Variables.FindFsmGameObject("Hooked Target")?.Value;
        GameObject? attackTarget = fsmComp.Fsm.Variables.FindFsmGameObject("Attack Target")?.Value;
        GameObject? hookTarget = null;
        try
        {
            hookTarget = __instance.GetHookTarget();
        }
        catch
        {
            // Fall through to direct gameObject comparison below.
        }

        bool isHookedEnemy = (hookedTarget != null && (hookedTarget == __instance.gameObject || hookedTarget == hookTarget))
            || (attackTarget != null && (attackTarget == __instance.gameObject || attackTarget == hookTarget));
        // Before Hook Start sets the vars (first-hit window), both are unset:
        // defer anyway while in the hook flow.
        if (!isHookedEnemy && (hookedTarget != null || attackTarget != null))
        {
            return true;
        }

        bool alreadyPending = false;
        foreach (PendingDeath pending in _pendingDeaths)
        {
            if (pending.Health == __instance)
            {
                alreadyPending = true;
                break;
            }
        }

        if (!alreadyPending)
        {
            _pendingDeaths.Add(new PendingDeath
            {
                Health = __instance,
                AttackDirection = attackDirection,
                AttackType = attackType,
                NailElement = nailElement,
                DamageSource = damageSource,
                IgnoreEvasion = ignoreEvasion,
                CorpseFlingMultiplier = corpseFlingMultiplier,
                OverrideSpecialDeath = overrideSpecialDeath,
                DisallowDropFling = disallowDropFling,
            });
            // _pendingSilkBonus++; // silk bonus disabled (see Postfix grant block)
        }

        // Block the tear combo against the dying enemy from this moment on.
        DisableHookListenActions(fsmComp);

        return false;
    }

    /// <summary>Completely freezes the deferred-death hooked enemy while
    /// attached: physics locked, every FSM and sprite animator in its
    /// hierarchy disabled, and its root transform clamped each physics step
    /// (see FixedUpdatePostfix), so it cannot move or animate until its death
    /// motion is replayed at attach end. Applied once per pending death;
    /// UnfreezeHookedEnemy restores everything.</summary>
    private static void EnsureHookedEnemyFrozen(PlayMakerFSM? fsmComp)
    {
        if (_frozenHealth != null || _pendingDeaths.Count == 0)
        {
            return;
        }

        HealthManager? health = null;
        GameObject? hookedTarget = fsmComp?.Fsm?.Variables?.FindFsmGameObject("Hooked Target")?.Value;
        GameObject? attackTarget = fsmComp?.Fsm?.Variables?.FindFsmGameObject("Attack Target")?.Value;
        foreach (PendingDeath pending in _pendingDeaths)
        {
            if (pending.Health == null)
            {
                continue;
            }

            GameObject? pendingHookTarget = null;
            try
            {
                pendingHookTarget = pending.Health.GetHookTarget();
            }
            catch
            {
                // Direct gameObject comparison below still applies.
            }

            if (hookedTarget == null && attackTarget == null
                || pending.Health.gameObject == hookedTarget || pending.Health.gameObject == attackTarget
                || pendingHookTarget == hookedTarget || pendingHookTarget == attackTarget)
            {
                health = pending.Health;
                break;
            }
        }

        health ??= _pendingDeaths[0].Health;
        if (health == null)
        {
            return;
        }

        _frozenHealth = health;
        _frozenRb = health.GetComponent<Rigidbody2D>() ?? health.GetComponentInParent<Rigidbody2D>();
        if (_frozenRb != null)
        {
            _frozenConstraints = _frozenRb.constraints;
            _frozenRb.constraints = RigidbodyConstraints2D.FreezeAll;
            _frozenRb.linearVelocity = Vector2.zero;
        }

        _frozenRoot = health.transform;
        _frozenPos = _frozenRoot.position;
        _frozenRot = _frozenRoot.rotation;

        foreach (PlayMakerFSM fsm in health.GetComponentsInParent<PlayMakerFSM>(true))
        {
            FreezeBehaviour(fsm);
        }

        foreach (PlayMakerFSM fsm in health.GetComponentsInChildren<PlayMakerFSM>(true))
        {
            FreezeBehaviour(fsm);
        }

        foreach (Behaviour behaviour in health.GetComponentsInChildren<Behaviour>(true))
        {
            if (behaviour.GetType().Name == "tk2dSpriteAnimator")
            {
                FreezeBehaviour(behaviour);
            }
        }

        // No tear combo against the dying enemy: ignore attack input in
        // Hooked/Drop while its death is deferred (restored on unfreeze).
        DisableHookListenActions(fsmComp);
    }

    private static void DisableHookListenActions(PlayMakerFSM? fsmComp)
    {
        if (fsmComp?.Fsm == null)
        {
            return;
        }

        foreach (string stateName in new[] { "Hooked", "Drop" })
        {
            FsmState? state = fsmComp.Fsm.GetState(stateName);
            if (state == null)
            {
                continue;
            }

            foreach (FsmStateAction action in state.Actions)
            {
                if (action != null && action.GetType().Name == "ListenForAttackV2" && action.Enabled)
                {
                    action.Enabled = false;
                    if (!_frozenListenActions.Contains(action))
                    {
                        _frozenListenActions.Add(action);
                    }
                }
            }
        }
    }

    private static void FreezeBehaviour(Behaviour behaviour)
    {
        if (behaviour == null)
        {
            return;
        }

        foreach ((Behaviour component, bool _) in _frozenBehaviours)
        {
            if (component == behaviour)
            {
                return;
            }
        }

        _frozenBehaviours.Add((behaviour, behaviour.enabled));
        behaviour.enabled = false;
    }

    private static void UnfreezeHookedEnemy()
    {
        if (_frozenRb != null)
        {
            _frozenRb.constraints = _frozenConstraints;
        }

        foreach ((Behaviour component, bool wasEnabled) in _frozenBehaviours)
        {
            if (component != null)
            {
                component.enabled = wasEnabled;
            }
        }

        _frozenBehaviours.Clear();

        foreach (FsmStateAction action in _frozenListenActions)
        {
            if (action != null)
            {
                action.Enabled = true;
            }
        }

        _frozenListenActions.Clear();
        _frozenHealth = null;
        _frozenRb = null;
        _frozenRoot = null;
    }

    private static void ReleasePendingDeaths()
    {
        if (_pendingDeaths.Count == 0)
        {
            return;
        }

        var pending = new List<PendingDeath>(_pendingDeaths);
        _pendingDeaths.Clear();
        _releasingDeaths = true;
        try
        {
            foreach (PendingDeath entry in pending)
            {
                if (entry.Health != null && !entry.Health.isDead)
                {
                    entry.Health.Die(
                        entry.AttackDirection, entry.AttackType, entry.NailElement,
                        entry.DamageSource, entry.IgnoreEvasion, entry.CorpseFlingMultiplier,
                        entry.OverrideSpecialDeath, entry.DisallowDropFling);
                }
            }
        }
        finally
        {
            _releasingDeaths = false;
        }
    }

    // rend_gout (enhanced tear hit burst at the enemy): rotate the instance
    // to the tear motion (+180 flip, same convention as the slash sprites)
    // for vertical tears, mirror X on up tears, and make it follow the enemy.
    [HarmonyPostfix]
    [HarmonyPatch(typeof(ObjectPoolExtensions), "Spawn", new Type[] { typeof(GameObject), typeof(Vector3), typeof(Quaternion) })]
    private static void RendGoutSpawnPostfix3(GameObject prefab, GameObject __result)
    {
        OnRendGoutSpawned(prefab, __result);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(ObjectPoolExtensions), "Spawn", new Type[] { typeof(GameObject), typeof(Vector3) })]
    private static void RendGoutSpawnPostfix2(GameObject prefab, GameObject __result)
    {
        OnRendGoutSpawned(prefab, __result);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(ObjectPoolExtensions), "Spawn", new Type[] { typeof(GameObject) })]
    private static void RendGoutSpawnPostfix1(GameObject prefab, GameObject __result)
    {
        OnRendGoutSpawned(prefab, __result);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(ObjectPoolExtensions), "Spawn", new Type[] { typeof(GameObject), typeof(Transform), typeof(Vector3), typeof(Quaternion) })]
    private static void RendGoutSpawnPostfix4p(GameObject prefab, GameObject __result)
    {
        OnRendGoutSpawned(prefab, __result);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(ObjectPoolExtensions), "Spawn", new Type[] { typeof(GameObject), typeof(Transform), typeof(Vector3) })]
    private static void RendGoutSpawnPostfix3p(GameObject prefab, GameObject __result)
    {
        OnRendGoutSpawned(prefab, __result);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(ObjectPoolExtensions), "Spawn", new Type[] { typeof(GameObject), typeof(Transform) })]
    private static void RendGoutSpawnPostfix2p(GameObject prefab, GameObject __result)
    {
        OnRendGoutSpawned(prefab, __result);
    }

    private static void OnRendGoutSpawned(GameObject? prefab, GameObject? result)
    {
        try
        {
            if (prefab == null || result == null || prefab.name != "rend_gout")
            {
                return;
            }

            // Horizontal/no-direction tears: vanilla rend_gout (no mods).
            if (_tearMotionAngle == null)
            {
                return;
            }

            if (_tearMotionAngle is float ang)
            {
                result.transform.rotation = Quaternion.Euler(0f, 0f, ang + 180f);
            }

            // Up tears: mirror X on top of the rotation (curve direction).
            // Set absolute from the prefab scale so pooled reuse cannot drift.
            float mirror = _tearMotionAngle == 90f ? -1f : 1f;
            Vector3 sc = result.transform.localScale;
            float baseX = prefab.transform.localScale.x;
            float targetX = baseX != 0f ? baseX * mirror : sc.x * mirror;
            result.transform.localScale = new Vector3(targetX, sc.y, sc.z);

            // Follow the enemy from the spawn point (hook target preferred).
            Transform? followTarget = null;
            FsmVariables? hookVars = HeroController.SilentInstance?.crestAttacksFSM?.Fsm?.Variables;
            GameObject? hooked = hookVars?.FindFsmGameObject("Hooked Target")?.Value;
            GameObject? attack = hookVars?.FindFsmGameObject("Attack Target")?.Value;
            GameObject? chosen = hooked != null && Vector3.Distance(hooked.transform.position, result.transform.position) <= 4f ? hooked : attack;
            if (chosen != null && Vector3.Distance(chosen.transform.position, result.transform.position) <= 4f)
            {
                followTarget = chosen.transform;
            }

            if (followTarget == null)
            {
                float best = 4f;
                foreach (HealthManager hm in UnityEngine.Object.FindObjectsOfType<HealthManager>())
                {
                    if (hm == null)
                    {
                        continue;
                    }

                    float d = Vector3.Distance(hm.transform.position, result.transform.position);
                    if (d < best)
                    {
                        best = d;
                        followTarget = hm.transform;
                    }
                }
            }

            if (followTarget != null)
            {
                // Only the Blast burst tracks the enemy; the silk strands
                // stay at the spawn point.
                Transform? blast = result.transform.Find("pivot/Blast");
                if (blast == null)
                {
                    foreach (Transform child in result.GetComponentsInChildren<Transform>(true))
                    {
                        if (child.name == "Blast")
                        {
                            blast = child;
                            break;
                        }
                    }
                }

                GameObject followGo = blast != null ? blast.gameObject : result;
                _rendFollowers.RemoveAll(f => f.Instance == followGo);
                _rendFollowers.Add(new RendFollower
                {
                    Instance = followGo,
                    Target = followTarget,
                    Offset = followGo.transform.position - followTarget.position,
                });
            }
        }
        catch
        {
            // Diagnostic only.
        }
    }

    private static bool IsHookWindowState(string state)
    {
        return state == "SF Hook Up"
            || state == "SF Hook Down"
            || state == "SF Downstab"
            || state == "Prevent Recoil"
            || state == "Shaman Downslash Bounce"
            || state == "Hook Start"
            || state == "Hook To Enemy V"
            || state == "Bump Off Ground"
            || state == "Bump Up To Corner?"
            || state == "Hooked"
            || state.StartsWith("Tear");
    }
}
