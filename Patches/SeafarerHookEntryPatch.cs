using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using HutongGames.PlayMaker;
using InControl;
using UnityEngine;

namespace Silksong.SeafarerReworked.Patches;

/// <summary>
/// 위/아래 훅의 Hooked 진입과 방향성 찢기(Directional Tear), 치명타 달라붙기(AttachOnLethal)를 처리한다.
/// </summary>
[HarmonyPatch]
internal static class SeafarerHookEntryPatch
{
    [HarmonyPostfix]
    [HarmonyPatch(typeof(HeroController), "Update")]
    private static void UpdatePostfix(HeroController __instance)
    {
        Helpers.OnHeroUpdate(__instance);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(HeroController), "FixedUpdate")]
    private static void FixedUpdatePostfix(HeroController __instance)
    {
        Helpers.OnHeroFixedUpdate(__instance);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(HealthManager), "Die", new Type[]
    {
        typeof(float?), typeof(AttackTypes), typeof(NailElements), typeof(GameObject),
        typeof(bool), typeof(float), typeof(bool), typeof(bool),
    })]
    private static bool DiePrefix(
        HealthManager __instance,
        float? attackDirection, AttackTypes attackType, NailElements nailElement,
        GameObject? damageSource, bool ignoreEvasion, float corpseFlingMultiplier,
        bool overrideSpecialDeath, bool disallowDropFling)
    {
        return Helpers.OnHealthManagerDie(
            __instance, attackDirection, attackType, nailElement,
            damageSource, ignoreEvasion, corpseFlingMultiplier,
            overrideSpecialDeath, disallowDropFling);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(ObjectPool), "Spawn", new Type[]
    {
        typeof(GameObject), typeof(Transform), typeof(Vector3), typeof(Quaternion), typeof(bool),
    })]
    private static void ObjectPoolSpawnPostfix(GameObject prefab, GameObject __result)
    {
        Helpers.OnRendGoutSpawned(prefab, __result);
    }

    internal static class Helpers
    {
        /// <summary>Set by SeafarerUpDownHookPatch when an UpSlash hit sends SF HOOK UP.</summary>
        internal static bool UpHookActive;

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

        private static bool _entrySnapshotTaken;
        private static string? _entryTearAnim;
        private static GameObject? _entrySlashTearCrt;
        private static bool _entryIsAlt;
        private static float _entryTearVelX;
        private static float _entryTearVelY;
        private static bool _entryFacingRight;

        private static readonly Dictionary<DamageEnemies, float> _origDamagerDirs = new();
        private static readonly Dictionary<GameObject, Quaternion> _origDamagerRots = new();
        private static readonly Dictionary<GameObject, Vector3> _origDamagerPoss = new();
        private static readonly Dictionary<GameObject, Vector3> _origDamagerScales = new();

        private static readonly FieldInfo? _inputHandlerField = typeof(HeroController).GetField(
            "inputHandler", BindingFlags.NonPublic | BindingFlags.Instance);

        private static int _latchedVertical;
        private static bool _hookFlowActive;
        private static int _heldAtHit;
        private static int _latchedHorizontal;
        private static int _latchFrame;
        private static int _latchedVerticalFrame;
        private static int _latchedHorizontalFrame;
        private static int _heldAtHitHorizontal;
        private static float? _tearMotionAngle;
        private static bool _rushCooldownApplied;

        private sealed class RendFollower
        {
            public GameObject Instance = null!;
            public Transform Target = null!;
            public Vector3 Offset;
        }

        private sealed class RendGoutBaseline
        {
            public Vector3 RootScale;
            public Transform? Blast;
            public Vector3 BlastLocalPos;
        }

        private static readonly List<RendFollower> _rendFollowers = new();
        private static readonly Dictionary<GameObject, RendGoutBaseline> _rendBaselines = new();

        private static GameObject? _corpseAnchor;
        private static Vector3 _lastHookTargetPos;
        private static bool _hasLastTargetPos;

        private struct PendingDeath
        {
            public HealthManager Health;
            public float? AttackDirection;
            public AttackTypes AttackType;
            public NailElements NailElement;
            public GameObject? DamageSource;
            public bool IgnoreEvasion;
            public float CorpseFlingMultiplier;
            public bool OverrideSpecialDeath;
            public bool DisallowDropFling;
        }

        private sealed class FrozenEnemy
        {
            public HealthManager Health = null!;
            public Rigidbody2D? Rb;
            public RigidbodyConstraints2D OriginalConstraints;
            public Transform Root = null!;
            public Vector3 Pos;
            public Quaternion Rot;
            public readonly List<(Behaviour Component, bool WasEnabled)> Behaviours = new();
        }

        private static readonly List<PendingDeath> _pendingDeaths = new();
        private static readonly List<FrozenEnemy> _frozenEnemies = new();
        private static readonly List<FsmStateAction> _frozenListenActions = new();
        private static bool _releasingDeaths;

        public static void OnHeroUpdate(HeroController hero)
        {
            PlayMakerFSM? fsmComp = hero.crestAttacksFSM;
            string? state = fsmComp?.Fsm?.ActiveStateName;

            // rend_gout enemy-tracking disabled (vanilla spawn stands).
            /*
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
            */

            // Latch direction pressed after the first hit (hook flow:
            // setups/rush/prep), so tapping a direction during the approach or
            // prep and releasing still selects the tear direction.
            if (_hookFlowActive && state != null && state != "Idle" && state != "End" && state != "Cancel")
            {
                _latchFrame++;
                int heldSign = HeldVerticalSign(hero);
                if (heldSign == 0)
                {
                    _heldAtHit = 0;
                }

                int heldSignH = HeldHorizontalSign(hero);
                if (heldSignH == 0)
                {
                    _heldAtHitHorizontal = 0;
                }

                bool latchVertical = heldSign != 0 && heldSign != _heldAtHit;
                bool latchHorizontal = heldSignH != 0 && heldSignH != _heldAtHitHorizontal;
                if (latchVertical && latchHorizontal)
                {
                    if (Mathf.Abs(HeldVerticalRaw(hero)) >= Mathf.Abs(HeldHorizontalRaw(hero)))
                    {
                        latchHorizontal = false;
                    }
                    else
                    {
                        latchVertical = false;
                    }
                }

                if (latchVertical)
                {
                    _latchedVertical = heldSign;
                    _latchedVerticalFrame = _latchFrame;
                }

                if (latchHorizontal)
                {
                    _latchedHorizontal = heldSignH;
                    _latchedHorizontalFrame = _latchFrame;
                }
            }
            else if (state == null || state == "Idle" || state == "End" || state == "Cancel")
            {
                _hookFlowActive = false;
                _latchedVertical = 0;
                _latchedHorizontal = 0;
                _latchedVerticalFrame = 0;
                _latchedHorizontalFrame = 0;
                _heldAtHit = 0;
                _heldAtHitHorizontal = 0;
                _entrySnapshotTaken = false;
                _tearMotionAngle = null;
                RestoreDamagerDirs();
                _origDamagerPoss.Clear();

                foreach (FsmStateAction action in _frozenListenActions)
                {
                    if (action != null)
                    {
                        action.Enabled = true;
                    }
                }

                _frozenListenActions.Clear();
            }

            // Rush contact-damage protection for Hook To Enemy V (mirrors
            // Hook To Enemy H's SetDamageHeroCooldown(0.25)).
            if (state == "Hook To Enemy V")
            {
                if (!_rushCooldownApplied)
                {
                    _rushCooldownApplied = true;
                    GameObject? target = fsmComp?.Fsm?.Variables?.FindFsmGameObject("Hooked Target")?.Value;
                    if (target != null)
                    {
                        ApplyEnemyDamageCooldown(target, 0.25f);
                    }
                }
            }
            else
            {
                _rushCooldownApplied = false;
            }

            // Maintain attachment after the target is destroyed mid-attach.
            MaintainAttachOnDeadTarget(fsmComp, state);

            // Deferred-death enemies: freeze while attached, replay Die() once attach ends.
            if (_pendingDeaths.Count > 0)
            {
                bool attachEnded = state == null || !IsAttachActiveState(state);
                if (attachEnded)
                {
                    UnfreezeHookedEnemies();
                    ReleasePendingDeaths();
                }
                else if (SeafarerReworkedPlugin.AttachOnLethal?.Value == true)
                {
                    EnsureHookedEnemiesFrozen(fsmComp);
                    foreach (FrozenEnemy frozen in _frozenEnemies)
                    {
                        if (frozen.Rb != null)
                        {
                            frozen.Rb.linearVelocity = Vector2.zero;
                        }
                    }
                }
            }

            // If target was destroyed outright and swapped to _corpseAnchor, drop cleanly.
            if (SeafarerReworkedPlugin.AttachOnLethal?.Value == true
                && _corpseAnchor != null
                && state == "Hooked"
                && fsmComp?.Fsm?.Variables != null
                && fsmComp.Fsm.Variables.FindFsmGameObject("Hooked Target")?.Value == _corpseAnchor)
            {
                fsmComp.SendEvent("DROP");
            }

            // Directional tear selection while attached/dropping/antic.
            if (state == "Hooked" || state == "Drop" || state == "Tear Antic")
            {
                ApplyDirectionalTear(hero, fsmComp, allowFlip: state == "Tear Antic");
            }

            if (!UpHookActive)
            {
                return;
            }

            if (!SeafarerUtil.IsAnySeafarerEquipped || state == null || !IsUpHookWindowState(state))
            {
                UpHookActive = false;
                _latchedVertical = 0;
                _latchedHorizontal = 0;
                return;
            }

            if (fsmComp?.Fsm?.Variables != null)
            {
                FsmString? tearAnticAnimVar = fsmComp.Fsm.Variables.FindFsmString("Tear Antic Anim");
                if (tearAnticAnimVar != null && tearAnticAnimVar.Value != "Slash Tear Antic")
                {
                    tearAnticAnimVar.Value = "Slash Tear Antic";
                }
            }
        }

        public static void OnHeroFixedUpdate(HeroController hero)
        {
            foreach (FrozenEnemy frozen in _frozenEnemies)
            {
                if (frozen.Root != null)
                {
                    frozen.Root.position = frozen.Pos;
                    frozen.Root.rotation = frozen.Rot;
                    if (frozen.Rb != null)
                    {
                        frozen.Rb.linearVelocity = Vector2.zero;
                    }
                }
            }

            if (!UpHookActive || hero.Body == null)
            {
                return;
            }

            PlayMakerFSM? fsmComp = hero.crestAttacksFSM;
            if (fsmComp?.Fsm?.ActiveStateName != "Hook To Enemy V")
            {
                return;
            }

            GameObject? target = fsmComp.Fsm.Variables?.FindFsmGameObject("Hooked Target")?.Value;
            if (target == null)
            {
                return;
            }

            Rigidbody2D? targetRb = target.GetComponent<Rigidbody2D>() ?? target.GetComponentInParent<Rigidbody2D>();
            const float speed = 50f;
            hero.Body.linearVelocity = new Vector2(
                targetRb != null ? targetRb.linearVelocity.x : 0f,
                speed);
        }

        private static void ApplyEnemyDamageCooldown(GameObject target, float seconds)
        {
            foreach (DamageHero damager in target.GetComponentsInChildren<DamageHero>(true))
            {
                if (damager.gameObject.layer == 11 || damager.GetComponent<DamageHeroCooldownTarget>() != null)
                {
                    damager.SetCooldown(seconds, allowShorter: true);
                }
            }
        }

        private static void MaintainAttachOnDeadTarget(PlayMakerFSM? fsmComp, string? state)
        {
            if (state == null)
            {
                return;
            }

            bool inWindow = state == "Hooked" || state == "Drop" || state == "Snap To Box?"
                || state.Contains("Hook To Enemy") || state.StartsWith("Tear") || state.StartsWith("Bump");
            if (!inWindow)
            {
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
                _lastHookTargetPos = target.transform.position;
                _hasLastTargetPos = true;
            }
            else if (target == null && _hasLastTargetPos)
            {
                SwapTargetsToAnchor(hookedTargetVar, attackTargetVar);
            }
        }

        private static void SwapTargetsToAnchor(FsmGameObject? hookedTargetVar, FsmGameObject? attackTargetVar)
        {
            if (_corpseAnchor == null)
            {
                _corpseAnchor = new GameObject("SF Corpse Anchor (SeafarerReworked)");
                Rigidbody2D anchorBody = _corpseAnchor.AddComponent<Rigidbody2D>();
                anchorBody.bodyType = RigidbodyType2D.Kinematic;
                BoxCollider2D anchorCol = _corpseAnchor.AddComponent<BoxCollider2D>();
                anchorCol.isTrigger = true;
                anchorCol.size = new Vector2(2f, 2f);
            }

            _corpseAnchor.transform.position = _lastHookTargetPos;

            if (hookedTargetVar != null && hookedTargetVar.Value != _corpseAnchor)
            {
                hookedTargetVar.Value = _corpseAnchor;
            }

            if (attackTargetVar != null && attackTargetVar.Value != _corpseAnchor)
            {
                attackTargetVar.Value = _corpseAnchor;
            }
        }

        private static void EnsureFsmVarsCached(HeroController hero, PlayMakerFSM fsmComp)
        {
            if (_varsFsm != fsmComp)
            {
                _varsFsm = fsmComp;
                FsmVariables vars = fsmComp.Fsm.Variables;
                _tearAnimVar = vars.FindFsmString("Tear Anim");
                _isAltVar = vars.FindFsmBool("Is Alt");
                _slashTearCrtVar = vars.FindFsmGameObject("Slash Tear Crt");
                _heavyCrtVar = vars.FindFsmGameObject("Slash Tear Heavy Crt");
                _heavyDamagerVar = vars.FindFsmGameObject("Slash Tear Heavy Damager");
                _tearVelXVar = vars.FindFsmFloat("Tear Velocity X");
                _tearVelYVar = vars.FindFsmFloat("Tear Velocity Y");
                _entrySnapshotTaken = false;
            }

            if (_damagerHero != hero)
            {
                _damagerHero = hero;
                _downTearDamager = hero.transform.Find("Attacks/Seafarer/Downstab Tear")?.gameObject;
                _upTearDamager = hero.transform.Find("Attacks/Seafarer/UpSlash Tear")?.gameObject;
                _slashTearDamager = hero.transform.Find("Attacks/Seafarer/Slash Tear")?.gameObject;
            }
        }

        private static void SnapshotEntryTearState(HeroController hero)
        {
            if (_entrySnapshotTaken)
            {
                return;
            }

            _entrySnapshotTaken = true;
            _entryTearAnim = _tearAnimVar?.Value;
            _entrySlashTearCrt = _slashTearCrtVar?.Value;
            _entryIsAlt = _isAltVar?.Value ?? false;
            _entryTearVelX = _tearVelXVar?.Value ?? 0f;
            _entryTearVelY = _tearVelYVar?.Value ?? 0f;
            _entryFacingRight = hero.cState.facingRight;
        }

        private static void RestoreEntryTearState(HeroController hero)
        {
            if (!_entrySnapshotTaken)
            {
                return;
            }

            if (_tearAnimVar != null && _entryTearAnim != null)
            {
                _tearAnimVar.Value = _entryTearAnim;
            }

            if (_slashTearCrtVar != null)
            {
                _slashTearCrtVar.Value = _entrySlashTearCrt;
            }

            if (_isAltVar != null)
            {
                _isAltVar.Value = _entryIsAlt;
            }

            if (_tearVelXVar != null)
            {
                _tearVelXVar.Value = _entryTearVelX;
            }

            if (_tearVelYVar != null)
            {
                _tearVelYVar.Value = _entryTearVelY;
            }

            if (hero.cState.facingRight != _entryFacingRight)
            {
                hero.FlipSprite();
            }
        }

        private static void ApplyDirectionalTear(HeroController hero, PlayMakerFSM? fsmComp, bool allowFlip)
        {
            if (fsmComp?.Fsm?.Variables == null)
            {
                return;
            }

            EnsureFsmVarsCached(hero, fsmComp);
            SnapshotEntryTearState(hero);

            float heroScaleSign = hero.transform.localScale.x < 0f ? -1f : 1f;
            float offsetDirSign = hero.cState.facingRight ? 1f : -1f;

            bool downHeld = IsDirectionHeld(hero, "Down") || IsDirectionHeld(hero, "RsDown", rawThresholdOnly: true);
            bool upHeld = IsDirectionHeld(hero, "Up") || IsDirectionHeld(hero, "RsUp", rawThresholdOnly: true);
            bool leftHeld = IsDirectionHeld(hero, "Left") || IsDirectionHeld(hero, "RsLeft", rawThresholdOnly: true);
            bool rightHeld = IsDirectionHeld(hero, "Right") || IsDirectionHeld(hero, "RsRight", rawThresholdOnly: true);
            bool verticalHeld = downHeld != upHeld;
            bool horizontalHeld = leftHeld != rightHeld;
            if (!verticalHeld && !horizontalHeld && (_latchedVertical != 0 || _latchedHorizontal != 0))
            {
                if (_latchedHorizontal != 0 && _latchedHorizontalFrame >= _latchedVerticalFrame)
                {
                    rightHeld = _latchedHorizontal > 0;
                    leftHeld = _latchedHorizontal < 0;
                    horizontalHeld = true;
                }
                else
                {
                    downHeld = _latchedVertical < 0;
                    upHeld = _latchedVertical > 0;
                    verticalHeld = true;
                }
            }

            if (!verticalHeld && !horizontalHeld)
            {
                RestoreDamagerDirs();
                _origDamagerPoss.Clear();
                RestoreEntryTearState(hero);
                return;
            }

            if (downHeld)
            {
                RestoreDamager(_slashTearDamager);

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

                // _tearMotionAngle = 270f;
                SetKnockbackOpposite(_heavyDamagerVar?.Value, 270f);
                SetDamagerRotation(_heavyCrtVar?.Value, 90f * heroScaleSign);
                SetDamagerOffset(_heavyCrtVar?.Value, 0.75f * offsetDirSign, heroScaleSign, heroScaleSign < 0f ? -1.5f : 0f);
                SetDamagerMirrorX(_heavyCrtVar?.Value, heroScaleSign > 0f);
                SetDamagerMirrorY(_heavyCrtVar?.Value, heroScaleSign > 0f);
            }
            else if (upHeld)
            {
                RestoreDamager(_slashTearDamager);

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

                // _tearMotionAngle = 90f;
                SetKnockbackOpposite(_heavyDamagerVar?.Value, 90f);
                SetDamagerRotation(_heavyCrtVar?.Value, -90f * heroScaleSign);
                SetDamagerOffset(_heavyCrtVar?.Value, 0.75f * offsetDirSign, heroScaleSign, heroScaleSign < 0f ? -1.5f : 0f);
                SetDamagerMirrorX(_heavyCrtVar?.Value, heroScaleSign > 0f);
                SetDamagerMirrorY(_heavyCrtVar?.Value, heroScaleSign < 0f);
            }
            else
            {
                RestoreDamager(_heavyCrtVar?.Value);
                RestoreDamager(_heavyDamagerVar?.Value);

                if (_tearAnimVar != null && _tearAnimVar.Value != "Slash Tear")
                {
                    _tearAnimVar.Value = "Slash Tear";
                }

                if (_slashTearCrtVar != null && _slashTearDamager != null && _slashTearCrtVar.Value != _slashTearDamager)
                {
                    _slashTearCrtVar.Value = _slashTearDamager;
                }

                if (_tearVelYVar != null)
                {
                    _tearVelYVar.Value = 15f;
                }

                float desiredWorldSign = rightHeld ? 1f : -1f;
                if (allowFlip)
                {
                    float facingWorldSign = hero.cState.facingRight ? 1f : -1f;
                    if (desiredWorldSign == facingWorldSign)
                    {
                        hero.FlipSprite();
                    }
                }

                float scaleSign = hero.transform.localScale.x >= 0f ? 1f : -1f;
                if (_tearVelXVar != null)
                {
                    _tearVelXVar.Value = desiredWorldSign * scaleSign * 35f;
                }

                // _tearMotionAngle = null;
                float recoilAngle = rightHeld ? 180f : 0f;
                SetKnockbackOpposite(_slashTearCrtVar?.Value, recoilAngle);
            }
        }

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

        private static void RestoreDamager(GameObject? damagerGo)
        {
            if (damagerGo == null)
            {
                return;
            }

            DamageEnemies? damager = damagerGo.GetComponent<DamageEnemies>();
            if (damager != null && _origDamagerDirs.TryGetValue(damager, out float origDir))
            {
                damager.SetDirection(origDir);
            }

            if (_origDamagerRots.TryGetValue(damagerGo, out Quaternion origRot))
            {
                damagerGo.transform.localRotation = origRot;
            }

            if (_origDamagerPoss.TryGetValue(damagerGo, out Vector3 origPos))
            {
                damagerGo.transform.localPosition = origPos;
            }

            if (_origDamagerScales.TryGetValue(damagerGo, out Vector3 origScale))
            {
                damagerGo.transform.localScale = origScale;
            }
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

        public static void NoteHookFirstHit(HeroController hero)
        {
            if (_hookFlowActive)
            {
                return;
            }

            _hookFlowActive = true;
            _heldAtHit = HeldVerticalSign(hero);
            _heldAtHitHorizontal = HeldHorizontalSign(hero);
            _latchedVertical = 0;
            _latchedHorizontal = 0;
            _latchedVerticalFrame = 0;
            _latchedHorizontalFrame = 0;
        }

        private static int HeldVerticalSign(HeroController hero)
        {
            bool downHeld = IsDirectionHeld(hero, "Down") || IsDirectionHeld(hero, "RsDown", rawThresholdOnly: true);
            bool upHeld = IsDirectionHeld(hero, "Up") || IsDirectionHeld(hero, "RsUp", rawThresholdOnly: true);
            return downHeld != upHeld ? (downHeld ? -1 : 1) : 0;
        }

        private static int HeldHorizontalSign(HeroController hero)
        {
            bool leftHeld = IsDirectionHeld(hero, "Left") || IsDirectionHeld(hero, "RsLeft", rawThresholdOnly: true);
            bool rightHeld = IsDirectionHeld(hero, "Right") || IsDirectionHeld(hero, "RsRight", rawThresholdOnly: true);
            return leftHeld != rightHeld ? (rightHeld ? 1 : -1) : 0;
        }

        private static HeroActions? GetHeroActions(HeroController hero)
        {
            if (_inputHandlerField?.GetValue(hero) is InputHandler handler)
            {
                return handler.inputActions;
            }

            return InputHandler.Instance?.inputActions;
        }

        private static PlayerAction? GetNamedAction(HeroActions actions, string actionName) => actionName switch
        {
            "Up" => actions.Up,
            "Down" => actions.Down,
            "Left" => actions.Left,
            "Right" => actions.Right,
            "RsUp" => actions.RsUp,
            "RsDown" => actions.RsDown,
            "RsLeft" => actions.RsLeft,
            "RsRight" => actions.RsRight,
            _ => null,
        };

        private static bool IsDirectionHeld(HeroController hero, string actionName, bool rawThresholdOnly = false)
        {
            HeroActions? actions = GetHeroActions(hero);
            if (actions == null)
            {
                return false;
            }

            PlayerAction? action = GetNamedAction(actions, actionName);
            if (action == null)
            {
                return false;
            }

            if (!rawThresholdOnly && action.IsPressed)
            {
                return true;
            }

            return action.RawValue > 0.5f;
        }

        private static float HeldVerticalRaw(HeroController hero)
        {
            HeroActions? actions = GetHeroActions(hero);
            if (actions == null)
            {
                return 0f;
            }

            float up = Mathf.Max(actions.Up.IsPressed ? Mathf.Max(actions.Up.RawValue, 0.5f) : 0f, actions.RsUp.RawValue);
            float down = Mathf.Max(actions.Down.IsPressed ? Mathf.Max(actions.Down.RawValue, 0.5f) : 0f, actions.RsDown.RawValue);
            return up - down;
        }

        private static float HeldHorizontalRaw(HeroController hero)
        {
            HeroActions? actions = GetHeroActions(hero);
            if (actions == null)
            {
                return 0f;
            }

            float right = Mathf.Max(actions.Right.IsPressed ? Mathf.Max(actions.Right.RawValue, 0.5f) : 0f, actions.RsRight.RawValue);
            float left = Mathf.Max(actions.Left.IsPressed ? Mathf.Max(actions.Left.RawValue, 0.5f) : 0f, actions.RsLeft.RawValue);
            return right - left;
        }

        public static bool OnHealthManagerDie(
            HealthManager health,
            float? attackDirection, AttackTypes attackType, NailElements nailElement,
            GameObject? damageSource, bool ignoreEvasion, float corpseFlingMultiplier,
            bool overrideSpecialDeath, bool disallowDropFling)
        {
            if (_releasingDeaths || health == null || health.isDead
                || !SeafarerUtil.IsAnySeafarerEquipped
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

            GameObject? hookTarget = null;
            try
            {
                hookTarget = health.GetHookTarget();
            }
            catch
            {
                // Fall through to direct gameObject comparison below.
            }

            GameObject? damagerHookTarget = null;
            try
            {
                damagerHookTarget = damageSource != null
                    ? damageSource.GetComponent<DamageEnemies>()?.GetLastHookTarget()
                    : null;
            }
            catch
            {
                // Fall through to FSM var comparison below.
            }

            bool damagerMatches = damagerHookTarget != null
                && (damagerHookTarget == health.gameObject || damagerHookTarget == hookTarget)
                && damageSource != null && damageSource.name != "Downstab";

            bool inHookFlow = UpHookActive || damagerMatches || IsAttachActiveState(state);
            if (!inHookFlow)
            {
                return true;
            }

            GameObject? hookedTarget = fsmComp.Fsm.Variables.FindFsmGameObject("Hooked Target")?.Value;
            GameObject? attackTarget = fsmComp.Fsm.Variables.FindFsmGameObject("Attack Target")?.Value;

            bool isHookedEnemy = (hookedTarget != null && (hookedTarget == health.gameObject || hookedTarget == hookTarget))
                || (attackTarget != null && (attackTarget == health.gameObject || attackTarget == hookTarget))
                || damagerMatches;
            if (!isHookedEnemy)
            {
                return true;
            }

            bool alreadyPending = false;
            foreach (PendingDeath pending in _pendingDeaths)
            {
                if (pending.Health == health)
                {
                    alreadyPending = true;
                    break;
                }
            }

            if (!alreadyPending)
            {
                _pendingDeaths.Add(new PendingDeath
                {
                    Health = health,
                    AttackDirection = attackDirection,
                    AttackType = attackType,
                    NailElement = nailElement,
                    DamageSource = damageSource,
                    IgnoreEvasion = ignoreEvasion,
                    CorpseFlingMultiplier = corpseFlingMultiplier,
                    OverrideSpecialDeath = overrideSpecialDeath,
                    DisallowDropFling = disallowDropFling,
                });
            }

            DisableHookListenActions(fsmComp);
            return false;
        }

        private static void EnsureHookedEnemiesFrozen(PlayMakerFSM? fsmComp)
        {
            if (_pendingDeaths.Count == 0)
            {
                return;
            }

            foreach (PendingDeath pending in _pendingDeaths)
            {
                HealthManager? health = pending.Health;
                if (health == null || IsAlreadyFrozen(health))
                {
                    continue;
                }

                Rigidbody2D? rb = health.GetComponent<Rigidbody2D>() ?? health.GetComponentInParent<Rigidbody2D>();
                var frozen = new FrozenEnemy
                {
                    Health = health,
                    Rb = rb,
                    Root = health.transform,
                    Pos = health.transform.position,
                    Rot = health.transform.rotation,
                };

                if (rb != null)
                {
                    frozen.OriginalConstraints = rb.constraints;
                    rb.constraints = RigidbodyConstraints2D.FreezeAll;
                    rb.linearVelocity = Vector2.zero;
                }

                // Freeze FSMs and animators on the enemy's own hierarchy (not
                // ancestor scene/arena managers above the enemy's Rigidbody2D root).
                foreach (PlayMakerFSM fsm in health.GetComponentsInChildren<PlayMakerFSM>(true))
                {
                    FreezeBehaviour(frozen, fsm);
                }

                if (rb != null && rb.gameObject != health.gameObject)
                {
                    foreach (PlayMakerFSM fsm in rb.GetComponents<PlayMakerFSM>())
                    {
                        FreezeBehaviour(frozen, fsm);
                    }
                }

                foreach (Behaviour behaviour in health.GetComponentsInChildren<Behaviour>(true))
                {
                    if (behaviour.GetType().Name == "tk2dSpriteAnimator")
                    {
                        FreezeBehaviour(frozen, behaviour);
                    }
                }

                _frozenEnemies.Add(frozen);
            }

            DisableHookListenActions(fsmComp);
        }

        private static bool IsAlreadyFrozen(HealthManager health)
        {
            foreach (FrozenEnemy frozen in _frozenEnemies)
            {
                if (frozen.Health == health)
                {
                    return true;
                }
            }

            return false;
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

        private static void FreezeBehaviour(FrozenEnemy frozen, Behaviour behaviour)
        {
            if (behaviour == null)
            {
                return;
            }

            foreach ((Behaviour component, bool _) in frozen.Behaviours)
            {
                if (component == behaviour)
                {
                    return;
                }
            }

            frozen.Behaviours.Add((behaviour, behaviour.enabled));
            behaviour.enabled = false;
        }

        private static void UnfreezeHookedEnemies()
        {
            foreach (FrozenEnemy frozen in _frozenEnemies)
            {
                if (frozen.Rb != null)
                {
                    frozen.Rb.constraints = frozen.OriginalConstraints;
                }

                foreach ((Behaviour component, bool wasEnabled) in frozen.Behaviours)
                {
                    if (component != null)
                    {
                        component.enabled = wasEnabled;
                    }
                }
            }

            _frozenEnemies.Clear();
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

        public static void OnRendGoutSpawned(GameObject? prefab, GameObject? result)
        {
            // rend_gout particle modifications disabled (vanilla spawn stands).
            /*
            try
            {
                if (prefab == null || result == null || prefab.name != "rend_gout")
                {
                    return;
                }

                if (!_rendBaselines.TryGetValue(result, out RendGoutBaseline? baseline))
                {
                    Transform? blast = FindBlastChild(result);
                    baseline = new RendGoutBaseline
                    {
                        RootScale = result.transform.localScale,
                        Blast = blast,
                        BlastLocalPos = blast != null ? blast.localPosition : Vector3.zero,
                    };
                    _rendBaselines[result] = baseline;
                }

                // Always reset pooled instance state so recycled rend_gout instances
                // never leak scale flips or Blast offsets into later tears.
                result.transform.localScale = baseline.RootScale;
                if (baseline.Blast != null)
                {
                    baseline.Blast.localPosition = baseline.BlastLocalPos;
                    _rendFollowers.RemoveAll(f => f.Instance == baseline.Blast.gameObject);
                }

                _rendFollowers.RemoveAll(f => f.Instance == result);

                if (_tearMotionAngle == null)
                {
                    return;
                }

                if (_tearMotionAngle is float ang)
                {
                    result.transform.rotation = Quaternion.Euler(0f, 0f, ang + 180f);
                }

                float mirror = _tearMotionAngle == 90f ? -1f : 1f;
                Vector3 sc = result.transform.localScale;
                float baseX = prefab.transform.localScale.x;
                float targetX = baseX != 0f ? baseX * mirror : sc.x * mirror;
                result.transform.localScale = new Vector3(targetX, sc.y, sc.z);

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
                    foreach (HealthManager hm in UnityEngine.Object.FindObjectsByType<HealthManager>(FindObjectsSortMode.None))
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
                    GameObject followGo = baseline.Blast != null ? baseline.Blast.gameObject : result;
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
            */
        }

        private static Transform? FindBlastChild(GameObject root)
        {
            Transform? blast = root.transform.Find("pivot/Blast");
            if (blast != null)
            {
                return blast;
            }

            foreach (Transform child in root.GetComponentsInChildren<Transform>(true))
            {
                if (child.name == "Blast")
                {
                    return child;
                }
            }

            return null;
        }

        private static bool IsAttachActiveState(string state)
        {
            return state == "SF Hook"
                || state == "SF Alt Hook"
                || state == "SF Hook Wall"
                || state == "SF Hook Dash"
                || state == "SF Hook Forwards"
                || state == "SF Hook Up"
                || state == "Hook Start"
                || state == "Bump Off Ground"
                || state == "Bump To Enemy  Y?"
                || state == "Bump Up"
                || state == "Hook To Enemy H"
                || state == "Bump Up To Corner?"
                || state == "Snap To Box?"
                || state == "Hook To Enemy V"
                || state == "Hooked"
                || state.StartsWith("Tear");
        }

        private static bool IsUpHookWindowState(string state)
        {
            return IsAttachActiveState(state)
                || state == "Drop"
                || state == "Drop Dir"
                || state == "Flip Drop Dir"
                || state == "Drop Down";
        }
    }
}
