using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Bootstrap;
using Reptile;
using UnityEngine;
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace BRCBMXAnims
{
    [BepInPlugin("com.desdezerotapes.brcbmxanims", "BRCBMXAnims", "1.7.7")]
    [BepInDependency("com.Dragsun.BunchOfEmotes", BepInDependency.DependencyFlags.SoftDependency)]
    public class BMXPlugin : BaseUnityPlugin
    {
        public static BMXPlugin Instance;
        public static ManualLogSource Log;

        public static ConfigEntry<bool> ModEnabled;
        public static ConfigEntry<bool> UnequipOnStairs;

        public static ConfigEntry<bool> UseVanillaRunning;
        public static ConfigEntry<string> TargetRunAnim;
        public static ConfigEntry<float> RunStartDelay;

        // Timers and state tracking
        private float _bmxRunTimer = 0f;
        private bool _wasLanding = false;
        private bool _wasTricking = false;
        private bool _wasGroundedLastFrame = true;

        // Controller caches
        public static RuntimeAnimatorController CachedVanillaBMXController;
        public static AnimatorOverrideController MergedBMXController;
        public static bool IsTransitioningEmote = false;

        public static class ReflectionUtility
        {
            public static Type GetTypeByName(string name)
            {
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type type = assembly.GetType(name);
                    if (type != null) return type;
                }
                return null;
            }
        }

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            ModEnabled = Config.Bind("1. General", "Enabled", true, "Enable or disable the mod.");
            UnequipOnStairs = Config.Bind("1. General", "UnequipOnStairs", true, "If true, unequips movestyle on stairs (vanilla behavior). If false, allows using movestyles on stairs.");

            UseVanillaRunning = Config.Bind("2. Running BMX", "UseVanillaRunning", false, "Enable to bypass custom running animations.");
            TargetRunAnim = Config.Bind("2. Running BMX", "AnimationName", "run", "Anim when moving. If set to 'run', behaves as vanilla.");
            RunStartDelay = Config.Bind("2. Running BMX", "StartDelay", 0.0f, "Seconds of movement before run triggers.");

            if (Chainloader.PluginInfos.ContainsKey("com.Dragsun.BunchOfEmotes"))
            {
                BunchOfEmotesSupport.Initialize();
            }

            Log.LogInfo("BRCBMXAnims: Running Lightweight Module (BMX Run Only).");

            Harmony harmony = new Harmony("com.desdezerotapes.brcbmxanims");
            harmony.PatchAll();
        }

        public static RuntimeAnimatorController GetProperCustomController(MoveStyle style)
        {
            RuntimeAnimatorController boeController = BunchOfEmotesSupport.GetController();
            if (boeController == null) return null;

            if (style == MoveStyle.BMX)
            {
                if (MergedBMXController != null) return MergedBMXController;

                if (CachedVanillaBMXController is AnimatorOverrideController bmxOverride)
                {
                    MergedBMXController = new AnimatorOverrideController(boeController);
                    var overrides = new List<KeyValuePair<AnimationClip, AnimationClip>>();
                    bmxOverride.GetOverrides(overrides);

                    var cleanOverrides = new List<KeyValuePair<AnimationClip, AnimationClip>>();
                    foreach (var pair in overrides)
                    {
                        if (pair.Key != null) cleanOverrides.Add(pair);
                    }

                    MergedBMXController.ApplyOverrides(cleanOverrides);
                    return MergedBMXController;
                }
            }

            return boeController;
        }

        public static void SwapAnimatorControllerSafely(Animator animator, RuntimeAnimatorController targetController, int? overrideLayer0Hash = null, float overrideLayer0Time = 0f)
        {
            if (animator == null || targetController == null || animator.runtimeAnimatorController == targetController)
                return;

            int layerCount = animator.layerCount;
            var layerStates = new AnimatorStateInfo[layerCount];
            var layerWeights = new float[layerCount];

            for (int i = 0; i < layerCount; i++)
            {
                layerStates[i] = animator.GetCurrentAnimatorStateInfo(i);
                if (i > 0) layerWeights[i] = animator.GetLayerWeight(i);
            }

            animator.runtimeAnimatorController = targetController;
            animator.Rebind();

            int layer0Hash = overrideLayer0Hash ?? layerStates[0].fullPathHash;
            float layer0Time = overrideLayer0Hash.HasValue ? overrideLayer0Time : layerStates[0].normalizedTime;

            if (animator.HasState(0, layer0Hash))
                animator.Play(layer0Hash, 0, layer0Time);
            else
                animator.Play(Animator.StringToHash("idle"), 0, 0f);

            for (int i = 1; i < animator.layerCount && i < layerCount; i++)
            {
                animator.SetLayerWeight(i, layerWeights[i]);
                if (animator.HasState(i, layerStates[i].fullPathHash))
                    animator.Play(layerStates[i].fullPathHash, i, layerStates[i].normalizedTime);
            }

            animator.Update(0f);
        }

        private void Update()
        {
            if (!ModEnabled.Value) return;
            Player player = WorldHandler.instance?.GetCurrentPlayer();
            if (player == null) return;

            MoveStyle style = (MoveStyle)GetMemberValue(player, "moveStyle");

            // Cache vanilla BMX controller
            object charVisCacheObj = GetMemberValue(player, "characterVisual");
            if (charVisCacheObj != null)
            {
                Animator cacheAnim = (Animator)GetMemberValue(charVisCacheObj, "anim");
                if (cacheAnim != null)
                {
                    RuntimeAnimatorController currentCtrl = cacheAnim.runtimeAnimatorController;
                    RuntimeAnimatorController baseBoE = BunchOfEmotesSupport.GetController();

                    if (currentCtrl != baseBoE && currentCtrl != MergedBMXController)
                    {
                        if (style == MoveStyle.BMX && CachedVanillaBMXController == null)
                        {
                            CachedVanillaBMXController = currentCtrl;
                            Log.LogInfo("[BRCBMXAnims] Cached Vanilla BMX Controller: " + currentCtrl.name);
                        }
                    }
                }
            }

            bool isLanding = false;
            object landingObj = GetMemberValue(player, "isLanding");
            if (landingObj is bool b) isLanding = b;

            bool isJumpPressed = false;
            object jumpObj = GetMemberValue(player, "jumpButtonNew");
            if (jumpObj is bool j) isJumpPressed = j;

            bool isSwitchPressed = false;
            object switchObj = GetMemberValue(player, "switchStyleButtonNew");
            if (switchObj is bool sw) isSwitchPressed = sw;

            bool isGrounded = IsPlayerGrounded(player);
            bool justLanded = !_wasGroundedLastFrame && isGrounded;
            _wasGroundedLastFrame = isGrounded;

            int curAnim = 0;
            object curAnimObj = GetMemberValue(player, "curAnim");
            if (curAnimObj is int c) curAnim = c;

            int targetAnim = 0;
            object targetAnimObj = GetMemberValue(player, "targetAnim");
            if (targetAnimObj is int t) targetAnim = t;

            int landRunHash = Animator.StringToHash("landRun");
            int landHash = Animator.StringToHash("land");
            bool isPlayingLandingAnim = (curAnim == landRunHash || curAnim == landHash || targetAnim == landRunHash || targetAnim == landHash);
            bool shouldBreak = (isLanding || justLanded || !isGrounded || isJumpPressed || isSwitchPressed || isPlayingLandingAnim);

            if (shouldBreak)
            {
                _bmxRunTimer = 0f;
                _wasTricking = false;

                object currentAb = GetMemberValue(player, "ability");
                if (currentAb is UnifiedEmoteAbility emoteAbility)
                {
                    emoteAbility.isBreakingOut = true;
                    player.StopCurrentAbility();
                }

                if (justLanded || isPlayingLandingAnim || isLanding) _wasLanding = true;
                else if (!isGrounded || isJumpPressed) _wasLanding = false;

                return;
            }

            Vector3 moveInput = (Vector3)GetMemberValue(player, "moveInput");
            bool isMoving = moveInput.sqrMagnitude > 0.01f;

            if (style == MoveStyle.BMX)
            {
                HandleBMXLogic(player, isMoving);
            }
            else
            {
                _bmxRunTimer = 0f;
                _wasTricking = false;
            }
        }

        private void HandleBMXLogic(Player player, bool isMoving)
        {
            object currentAbility = GetMemberValue(player, "ability");
            bool isCustomEmoteAbility = (currentAbility is UnifiedEmoteAbility);

            string abTypeName = currentAbility?.GetType().Name ?? "";
            bool isTrickAbility = abTypeName.Contains("TrickAbility");

            if (currentAbility == null || isCustomEmoteAbility)
            {
                bool isVanillaRun = string.Equals(TargetRunAnim.Value, "run", StringComparison.OrdinalIgnoreCase);

                if (isMoving)
                {
                    if (UseVanillaRunning.Value || isVanillaRun)
                    {
                        if (isCustomEmoteAbility) player.StopCurrentAbility();
                        _bmxRunTimer = 0f;
                    }
                    else
                    {
                        _bmxRunTimer += Time.deltaTime;

                        if (_bmxRunTimer >= RunStartDelay.Value)
                        {
                            float blend = 0.15f;
                            string startAnim = null;

                            if (_wasLanding) blend = 0.3f;
                            else if (_wasTricking) blend = 0.35f;

                            TriggerCustomEmote(player, TargetRunAnim.Value, startAnim, true, MoveStyle.BMX, blend);

                            _wasLanding = false;
                            _wasTricking = false;
                        }
                    }
                }
                else
                {
                    _bmxRunTimer = 0f;
                    if (isCustomEmoteAbility) player.StopCurrentAbility();
                }
            }
            else
            {
                if (isTrickAbility) _wasTricking = true;
                _bmxRunTimer = 0f;
            }
        }

        public static bool IsPlayerGrounded(Player p)
        {
            if (p.motor == null) return false;
            return p.motor.isGrounded;
        }

        private void TriggerCustomEmote(Player player, string animName, string startAnimName, bool isRunning, MoveStyle style, float blendTime = 0.15f)
        {
            object currentAbility = GetMemberValue(player, "ability");

            if (currentAbility is UnifiedEmoteAbility existing)
            {
                if (existing.animString == animName && existing.triggerStyle == style) return;
            }

            int targetHash = 0;
            if (!BunchOfEmotesSupport.TryGetGameAnimationForCustomAnimation(animName, out targetHash))
                targetHash = Animator.StringToHash(animName);

            int startHash = 0;
            bool hasStartAnim = !string.IsNullOrEmpty(startAnimName);

            if (hasStartAnim)
            {
                if (!BunchOfEmotesSupport.TryGetGameAnimationForCustomAnimation(startAnimName, out startHash))
                    startHash = Animator.StringToHash(startAnimName);
            }

            UnifiedEmoteAbility emoteAbility = new UnifiedEmoteAbility(player, isRunning, animName, style, blendTime);
            emoteAbility.targetAnimHash = targetHash;
            emoteAbility.targetStartAnimHash = startHash;
            emoteAbility.useStartAnim = hasStartAnim;

            IsTransitioningEmote = true;
            player.StopCurrentAbility();
            player.ActivateAbility(emoteAbility);
            IsTransitioningEmote = false;
        }

        public static object GetMemberValue(object obj, string memberName)
        {
            var type = obj.GetType();
            FieldInfo field = type.GetField(memberName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (field != null) return field.GetValue(obj);

            PropertyInfo prop = type.GetProperty(memberName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return prop?.GetValue(obj);
        }

        public static void SetMemberValue(object obj, string memberName, object value)
        {
            var type = obj.GetType();
            FieldInfo field = type.GetField(memberName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

            if (field != null)
            {
                field.SetValue(obj, value);
                return;
            }

            PropertyInfo prop = type.GetProperty(memberName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (prop != null && prop.CanWrite) prop.SetValue(obj, value);
        }
    }

    public class UnifiedEmoteAbility : Ability
    {
        public int targetAnimHash;
        public int targetStartAnimHash;
        public bool useStartAnim;
        public string animString;
        public MoveStyle triggerStyle;
        public bool isRunningMode;

        public float blendTime;
        public float startAnimDuration = 0f;
        public float startAnimToMainBlend = 0.25f;

        private RuntimeAnimatorController originalController;
        private RuntimeAnimatorController customController;
        private Animator abilityAnimator;

        private MonoBehaviour charVisComponent;
        private object charVisObj;

        private bool mainAnimationTriggered = false;
        private float abilityTimer = 0f;

        private bool originalFeetIK = true;
        private bool originalRootMotion = false;

        public bool isBreakingOut = false;
        public bool isTrickBridge = false;

        public UnifiedEmoteAbility(Player player, bool isRunning, string animName, MoveStyle style, float blend = 0.15f) : base(player)
        {
            this.isRunningMode = isRunning;
            this.animString = animName;
            this.triggerStyle = style;
            this.blendTime = blend;
            this.isTrickBridge = false;

            this.startAnimDuration = 0.35f;
            this.startAnimToMainBlend = 0.25f;

            this.normalMovement = true;
            this.normalRotation = true;
            this.allowNormalJump = true;
            this.normalAnimation = false;
            this.treatPlayerAsSortaGrounded = true;
            this.canStartGrind = true;
        }

        public override void OnStartAbility()
        {
            base.OnStartAbility();

            mainAnimationTriggered = false;
            abilityTimer = 0f;
            isBreakingOut = false;
            isTrickBridge = false;

            charVisObj = BMXPlugin.GetMemberValue(p, "characterVisual");

            if (charVisObj != null)
            {
                charVisComponent = charVisObj as MonoBehaviour;

                object ikObj = BMXPlugin.GetMemberValue(charVisObj, "feetIK");
                if (ikObj is bool b) originalFeetIK = b;
                BMXPlugin.SetMemberValue(charVisObj, "feetIK", false);

                abilityAnimator = (Animator)BMXPlugin.GetMemberValue(charVisObj, "anim");

                if (abilityAnimator != null)
                {
                    originalRootMotion = abilityAnimator.applyRootMotion;
                    abilityAnimator.applyRootMotion = false;

                    var currentController = abilityAnimator.runtimeAnimatorController;
                    RuntimeAnimatorController baseBoE = BunchOfEmotesSupport.GetController();

                    if (currentController != baseBoE && currentController != BMXPlugin.MergedBMXController)
                    {
                        originalController = currentController;
                        if (triggerStyle == MoveStyle.BMX) BMXPlugin.CachedVanillaBMXController = currentController;
                    }
                    else
                    {
                        originalController = BMXPlugin.CachedVanillaBMXController;
                    }

                    // Use BoE controller for custom clips; keep vanilla BMX controller for vanilla states
                    bool isCustomBoEAnim = BunchOfEmotesSupport.TryGetGameAnimationForCustomAnimation(animString, out _);

                    if (isCustomBoEAnim)
                    {
                        customController = BMXPlugin.GetProperCustomController(triggerStyle);
                    }
                    else
                    {
                        customController = originalController;
                    }

                    if (customController != null)
                    {
                        AnimatorStateInfo state = abilityAnimator.GetCurrentAnimatorStateInfo(0);

                        int currentShortHash = state.shortNameHash;
                        int hashToPlay = state.fullPathHash;
                        float initialNormalizedTime = state.normalizedTime;

                        if (triggerStyle == MoveStyle.BMX && isRunningMode)
                        {
                            bool isCustomRunningAnim = !string.Equals(animString, "run", StringComparison.OrdinalIgnoreCase);

                            if (isCustomRunningAnim)
                            {
                                int[] landRunBridgeHashes = { Animator.StringToHash("land"), Animator.StringToHash("landRun") };
                                int[] trickBridgeHashes = {
                                    Animator.StringToHash("groundTrick0"), Animator.StringToHash("groundTrick1"), Animator.StringToHash("groundTrick2"), Animator.StringToHash("groundTrick3"),
                                    Animator.StringToHash("groundBoostTrick0"), Animator.StringToHash("groundBoostTrick1"), Animator.StringToHash("groundBoostTrick2")
                                 };
                                int[] fallBridgeHashes = {
                                    Animator.StringToHash("fall"), Animator.StringToHash("jump"), Animator.StringToHash("airTrick0"),
                                    Animator.StringToHash("airTrick1"), Animator.StringToHash("airTrick2"), Animator.StringToHash("airTrick3"),
                                    Animator.StringToHash("airDash")
                                };

                                foreach (int h in landRunBridgeHashes)
                                {
                                    if (currentShortHash == h) { hashToPlay = Animator.StringToHash("land"); initialNormalizedTime = 0.40f; isTrickBridge = true; break; }
                                }

                                if (!isTrickBridge)
                                {
                                    foreach (int h in trickBridgeHashes)
                                    {
                                        if (currentShortHash == h) { hashToPlay = Animator.StringToHash("crouchingIdle"); initialNormalizedTime = 0.00f; isTrickBridge = true; break; }
                                    }
                                }

                                if (!isTrickBridge)
                                {
                                    foreach (int h in fallBridgeHashes)
                                    {
                                        if (currentShortHash == h) { hashToPlay = Animator.StringToHash("fall"); break; }
                                    }
                                }
                            }
                        }

                        BMXPlugin.SwapAnimatorControllerSafely(abilityAnimator, customController, hashToPlay, initialNormalizedTime);

                        if (useStartAnim)
                        {
                            if (targetStartAnimHash == Animator.StringToHash("halfStartRun"))
                            {
                                startAnimDuration = 0.35f;
                                startAnimToMainBlend = 0.20f;
                            }
                            else if (targetStartAnimHash == Animator.StringToHash("startRun"))
                            {
                                startAnimDuration = 0.22f;
                                startAnimToMainBlend = 0.15f;
                            }
                            abilityAnimator.CrossFade(targetStartAnimHash, blendTime, 0, 0f);
                        }
                        else if (isTrickBridge)
                        {
                            mainAnimationTriggered = false;
                            startAnimDuration = 0.04f;
                            startAnimToMainBlend = 0.10f;
                        }
                        else
                        {
                            abilityAnimator.CrossFade(targetAnimHash, blendTime, 0, 0f);
                            mainAnimationTriggered = true;
                        }
                    }
                }
            }
        }

        public override void FixedUpdateAbility()
        {
            base.FixedUpdateAbility();

            if (abilityAnimator != null && customController != null && abilityAnimator.runtimeAnimatorController != customController)
            {
                BMXPlugin.SwapAnimatorControllerSafely(abilityAnimator, customController);
            }

            abilityTimer += Time.deltaTime;

            MoveStyle currentStyle = (MoveStyle)BMXPlugin.GetMemberValue(p, "moveStyle");

            if (!p.motor.isGrounded || currentStyle != triggerStyle) { p.StopCurrentAbility(); return; }

            bool breakToJump = false;
            bool breakToTrick = false;
            bool breakToSlide = false;
            bool breakToBoost = false;
            bool breakToEquip = false;

            if (BMXPlugin.GetMemberValue(p, "jumpButtonNew") is bool jNew && jNew) breakToJump = true;
            if (BMXPlugin.GetMemberValue(p, "trick1ButtonNew") is bool t1 && t1) breakToTrick = true;
            if (BMXPlugin.GetMemberValue(p, "trick2ButtonNew") is bool t2 && t2) breakToTrick = true;
            if (BMXPlugin.GetMemberValue(p, "trick3ButtonNew") is bool t3 && t3) breakToTrick = true;
            if (BMXPlugin.GetMemberValue(p, "slideButtonNew") is bool sNew && sNew) breakToSlide = true;
            if (BMXPlugin.GetMemberValue(p, "boostButtonNew") is bool bNew && bNew) breakToBoost = true;
            if (BMXPlugin.GetMemberValue(p, "boostButtonHeld") is bool bHeld && bHeld) breakToBoost = true;
            if (BMXPlugin.GetMemberValue(p, "switchStyleButtonNew") is bool swNew && swNew) breakToEquip = true;

            if (breakToJump)
            {
                isBreakingOut = true;
                p.StopCurrentAbility(); return;
            }
            if (breakToEquip)
            {
                isBreakingOut = true;
                Ability switchAb = (Ability)BMXPlugin.GetMemberValue(p, "switchMoveStyleAbility") ?? (Ability)BMXPlugin.GetMemberValue(p, "switchStyleAbility");
                if (switchAb != null) p.ActivateAbility(switchAb);
                else p.StopCurrentAbility();
                return;
            }
            if (breakToTrick)
            {
                isBreakingOut = true;
                Ability trickAb = p.motor.isGrounded ?
                    (Ability)BMXPlugin.GetMemberValue(p, "groundTrickAbility") :
                    (Ability)BMXPlugin.GetMemberValue(p, "airTrickAbility");

                if (trickAb != null) p.ActivateAbility(trickAb);
                else p.StopCurrentAbility();
                return;
            }
            if (breakToSlide)
            {
                isBreakingOut = true;
                Ability slideAb = BMXPlugin.GetMemberValue(p, "slideAbility") as Ability;
                if (slideAb != null) p.ActivateAbility(slideAb);
                else p.StopCurrentAbility();
                return;
            }
            if (breakToBoost)
            {
                isBreakingOut = true;
                p.StopCurrentAbility(); return;
            }

            Vector3 moveInput = (Vector3)BMXPlugin.GetMemberValue(p, "moveInput");
            bool isMovingNow = moveInput.sqrMagnitude > 0.01f;

            if (isRunningMode && isMovingNow && p.motor.isGrounded)
            {
                Vector3 currentDir = Vector3.forward;

                object dirObj = BMXPlugin.GetMemberValue(p, "dir");
                if (dirObj is Vector3 d) currentDir = d;

                if (Vector3.Dot(currentDir, moveInput) <= -0.3f)
                {
                    isBreakingOut = true;
                    p.StopCurrentAbility();
                    return;
                }
            }

            if (isMovingNow)
            {
                BMXPlugin.SetMemberValue(p, "dir", moveInput.normalized);
                this.customTargetRot = moveInput;

                if (p.motor != null)
                {
                    Vector3 groundNormal = Vector3.up;
                    object normalObj = BMXPlugin.GetMemberValue(p.motor, "groundNormal");
                    if (normalObj is Vector3 n) groundNormal = n;

                    Vector3 forwardDir = p.motor.transform.forward;
                    Vector3 slopeForward = Vector3.ProjectOnPlane(forwardDir, groundNormal).normalized;
                    if (slopeForward == Vector3.zero) slopeForward = forwardDir;

                    Quaternion targetVisualRot = Quaternion.LookRotation(slopeForward, groundNormal);
                    p.SetVisualRot(targetVisualRot, false);
                }
            }

            if ((useStartAnim || isTrickBridge) && !mainAnimationTriggered)
            {
                if (abilityTimer >= startAnimDuration)
                {
                    if (abilityAnimator != null) abilityAnimator.CrossFade(targetAnimHash, startAnimToMainBlend, 0, 0f);
                    mainAnimationTriggered = true;
                }
            }

            if (isRunningMode != isMovingNow) p.StopCurrentAbility();
        }

        public override void OnStopAbility()
        {
            base.OnStopAbility();

            if (abilityAnimator != null && !BMXPlugin.IsTransitioningEmote)
            {
                try
                {
                    if (originalController != null && customController != null)
                    {
                        if (abilityAnimator.runtimeAnimatorController == customController)
                        {
                            if (!isBreakingOut)
                            {
                                Vector3 moveInput = (Vector3)BMXPlugin.GetMemberValue(p, "moveInput");
                                bool isMoving = moveInput.sqrMagnitude > 0.01f;
                                bool isGrounded = BMXPlugin.IsPlayerGrounded(p);

                                int targetHash = Animator.StringToHash("idle");
                                float stopBlendTime = 0.15f;

                                int bridgeHash = Animator.StringToHash("idle");
                                float bridgeTime = 0f;

                                int finalPlayerStateHash = Animator.StringToHash("idle");

                                if (!isGrounded)
                                {
                                    targetHash = Animator.StringToHash("fall");
                                    stopBlendTime = 0.05f;
                                    bridgeHash = targetHash;
                                    finalPlayerStateHash = targetHash;
                                }
                                else if (isMoving)
                                {
                                    targetHash = Animator.StringToHash("halfStartRun");
                                    stopBlendTime = 0.20f;

                                    bridgeHash = Animator.StringToHash("run");
                                    bridgeTime = abilityAnimator != null ? abilityAnimator.GetCurrentAnimatorStateInfo(0).normalizedTime % 1f : 0f;

                                    finalPlayerStateHash = Animator.StringToHash("landRun");
                                }
                                else
                                {
                                    targetHash = Animator.StringToHash("stopRun");
                                    stopBlendTime = 0.15f;

                                    bridgeHash = Animator.StringToHash("run");
                                    bridgeTime = abilityAnimator != null ? abilityAnimator.GetCurrentAnimatorStateInfo(0).normalizedTime % 1f : 0f;

                                    finalPlayerStateHash = targetHash;
                                }

                                BMXPlugin.SwapAnimatorControllerSafely(abilityAnimator, originalController, bridgeHash, bridgeTime);
                                abilityAnimator.applyRootMotion = originalRootMotion;

                                if (abilityAnimator.HasState(0, targetHash))
                                    abilityAnimator.CrossFade(targetHash, stopBlendTime, 0, 0f);
                                else
                                    abilityAnimator.Play(Animator.StringToHash("idle"), 0, 0f);

                                BMXPlugin.SetMemberValue(p, "curAnim", finalPlayerStateHash);
                                BMXPlugin.SetMemberValue(p, "targetAnim", finalPlayerStateHash);
                            }
                            else
                            {
                                int targetHashToPlay = Animator.StringToHash("idle");
                                object targetAnimObj = BMXPlugin.GetMemberValue(p, "targetAnim");

                                if (targetAnimObj is int targetHash && targetHash != 0)
                                {
                                    targetHashToPlay = targetHash;
                                }

                                BMXPlugin.SwapAnimatorControllerSafely(abilityAnimator, originalController, targetHashToPlay, 0f);
                                abilityAnimator.applyRootMotion = originalRootMotion;
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    BMXPlugin.Log.LogWarning("Failed to resync vanilla emote animations: " + e.Message);
                }
            }

            if (!BMXPlugin.IsTransitioningEmote)
            {
                if (charVisObj != null) BMXPlugin.SetMemberValue(charVisObj, "feetIK", originalFeetIK);
            }
        }
    }

    public static class BunchOfEmotesSupport
    {
        public static bool Installed { get; private set; } = false;

        private static object BoEPluginInstance = null;
        private static Type BoEPluginType = null;

        private static FieldInfo CustomAnimsField = null;
        private static FieldInfo ControllerField = null;

        private static bool Cached = false;

        private static Dictionary<string, int> GameAnimationByCustomAnimation = new();

        private static RuntimeAnimatorController CachedController = null;

        public static void Initialize()
        {
            Installed = true;

            BoEPluginInstance = Chainloader.PluginInfos["com.Dragsun.BunchOfEmotes"].Instance;
            BoEPluginType = BMXPlugin.ReflectionUtility.GetTypeByName("BunchOfEmotes.BunchOfEmotesPlugin");

            CustomAnimsField = BoEPluginType.GetField("myCustomAnims2") ?? BoEPluginType.GetField("myCustomAnims");
            ControllerField = BoEPluginType.GetField("myAnim", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
        }

        public static RuntimeAnimatorController GetController()
        {
            if (!Installed || ControllerField == null || BoEPluginInstance == null) return null;

            if (CachedController == null)
            {
                CachedController = ControllerField.GetValue(BoEPluginInstance) as RuntimeAnimatorController;
            }
            return CachedController;
        }

        public static void CacheAnimationsIfNecessary()
        {
            if (Cached) return;

            var boeDictionary = CustomAnimsField?.GetValue(BoEPluginInstance) as Dictionary<int, string>;
            if (boeDictionary != null && boeDictionary.Count > 0) Cached = true;
            else return;

            foreach (var customAnim in boeDictionary)
            {
                GameAnimationByCustomAnimation[customAnim.Value] = customAnim.Key;
            }
        }

        public static bool TryGetGameAnimationForCustomAnimation(string customAnim, out int gameAnim)
        {
            if (!Installed)
            {
                gameAnim = 0;
                return false;
            }

            CacheAnimationsIfNecessary();

            if (GameAnimationByCustomAnimation.TryGetValue(customAnim, out gameAnim)) return true;

            gameAnim = 0;
            return false;
        }
    }

    [HarmonyPatch(typeof(Player))]
    internal class PlayerStairsPatch
    {
        [HarmonyPatch("OnTriggerStay")]
        [HarmonyPostfix]
        private static void OnTriggerStay(Player __instance)
        {
            if (!BMXPlugin.UnequipOnStairs.Value)
            {
                object isAIObj = BMXPlugin.GetMemberValue(__instance, "isAI");
                bool isAI = isAIObj is bool b && b;

                if (!isAI)
                {
                    BMXPlugin.SetMemberValue(__instance, "inWalkZone", false);
                }
            }
        }
    }
}