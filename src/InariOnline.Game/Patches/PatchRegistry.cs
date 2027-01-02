using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using InariOnline.Game.Coop;

namespace InariOnline.Game.Patches
{
    public sealed class PatchStatus
    {
        public string Name { get; internal set; }
        public Type PatchType { get; internal set; }
        public bool Applied { get; internal set; }
        public int PatchedMethodCount { get; internal set; }
        public string Error { get; internal set; }
        public bool Required { get; internal set; }
    }

    public sealed class PatchReport
    {
        private readonly List<PatchStatus> _entries = new List<PatchStatus>();
        public IReadOnlyList<PatchStatus> Entries => _entries;
        public int RequiredCount => _entries.Count(e => e.Required);
        public int RequiredAppliedCount => _entries.Count(e => e.Required && e.Applied);
        public bool AllRequiredApplied => RequiredCount > 0 && RequiredAppliedCount == RequiredCount;
        public int AppliedCount => _entries.Count(e => e.Applied);
        internal void Add(PatchStatus status) => _entries.Add(status);
    }

    /// <summary>
    /// 所有游戏侧补丁的登记处。逐个应用并检查目标是否存在；游戏更新导致某个补丁点消失时，
    /// 记录为失败而不是抛异常破坏游戏启动，由上层决定是否禁用联机入口（版本门禁/补丁健康检查）。
    /// </summary>
    public static class PatchRegistry
    {
        private sealed class Descriptor
        {
            public string Name;
            public Type PatchType;
            public bool Required;
            public bool BossChallenge;
        }

        private static readonly Descriptor[] Descriptors =
        {
            new Descriptor { Name = "EnemyShuriken.RequestShuriken (mark ownership)", PatchType = typeof(Patch_EnemyShuriken_RequestShuriken), Required = true },
            new Descriptor { Name = "BossShuriken.RequestShuriken (mark ownership)", PatchType = typeof(Patch_BossShuriken_RequestShuriken), Required = true },
            new Descriptor { Name = "EnemyWeakPoint.ResetWeakPoint (mark reset)", PatchType = typeof(Patch_EnemyWeakPoint_Reset), Required = true },
            new Descriptor { Name = "WeakPointComponent.RequestWeakPoint (shared mark cap)", PatchType = typeof(Patch_EnemyWeakPoint_Request), Required = true },
            new Descriptor { Name = "DamageReceiver.ResolvedWeakPoint (mark damage eligibility)", PatchType = typeof(Patch_DamageReceiver_ResolvedWeakPoint), Required = true },
            new Descriptor { Name = "DamageReactionModule.TriggerWeakPointExplosion (detonation eligibility)", PatchType = typeof(Patch_DamageReaction_TriggerWeakPointExplosion), Required = true },
            new Descriptor { Name = "InGameEntity.RequestDamage (guest attribution)", PatchType = typeof(Patch_InGameEntity_RequestDamage_CoopAttribution), Required = true },
            new Descriptor { Name = "DamageReactionModule.IsCommonAttackWeakPointAllowed (guest attack)", PatchType = typeof(Patch_DamageReaction_CommonAttackWeakPoint), Required = true },
            new Descriptor { Name = "TimelineModulePlayer.Play (all-player cutscene sync, optional)", PatchType = typeof(Patch_TimelineModulePlayer_Play), Required = false },
            new Descriptor { Name = "PlayerInputController attack mouse hijack (optional)", PatchType = typeof(Patch_PlayerInputController_AttackMouseHijack), Required = false },
            new Descriptor { Name = "PlayerInputController throw mouse hijack (optional)", PatchType = typeof(Patch_PlayerInputController_ThrowMouseHijack), Required = false },
            new Descriptor { Name = "InputManager input event hijack (optional)", PatchType = typeof(Patch_InputManager_PublishInputEventHijack), Required = false },
            new Descriptor { Name = "CustomUIInputModule mouse buttons hijack (optional)", PatchType = typeof(Patch_CustomUIInputModule_MouseButtonsHijack), Required = false },
            new Descriptor { Name = "CustomUIInputModule scroll hijack (optional)", PatchType = typeof(Patch_CustomUIInputModule_ScrollHijack), Required = false },
            new Descriptor { Name = "InputSystemUIInputModule process hijack (optional)", PatchType = typeof(Patch_InputSystemUIInputModule_ProcessHijack), Required = false },
            new Descriptor { Name = "PlayerStateMachine InputActionEvent hijack (optional)", PatchType = typeof(Patch_PlayerStateMachine_InputActionEventHijack), Required = false },
            new Descriptor { Name = "Game action dispatch text input hijack (optional)", PatchType = typeof(Patch_InputActionState_GameTextInput), Required = false },
            new Descriptor { Name = "InputSystemUIInputModule text navigation hijack (optional)", PatchType = typeof(Patch_InputSystemUIInputModule_TextNavigation), Required = false },
            new Descriptor { Name = "UIManager pause text input hijack (optional)", PatchType = typeof(Patch_UIManager_TextPause), Required = false },
            new Descriptor { Name = "ActionPressReader text input hijack (optional)", PatchType = typeof(Patch_ActionPressReader_TextInput), Required = false },
            new Descriptor { Name = "ShopUIController Escape text input hijack (optional)", PatchType = typeof(Patch_ShopUIController_TextInput), Required = false },
            new Descriptor { Name = "ShopInspectBubble Enter text input hijack (optional)", PatchType = typeof(Patch_ShopInspectBubble_TextInput), Required = false },
            new Descriptor { Name = "EnemyInGameEntity.Initialize coop balance (optional)", PatchType = typeof(Patch_EnemyInGameEntity_Initialize_CoopBalance), Required = false },
            new Descriptor { Name = "BossInGameEntity.Initialize coop balance (optional)", PatchType = typeof(Patch_BossInGameEntity_Initialize_CoopBalance), Required = false },
            new Descriptor { Name = "PlayerDeadState.Enter coop death rules (optional)", PatchType = typeof(Patch_PlayerDeadState_Enter_CoopDeathRules), Required = false },
            new Descriptor { Name = "SaveTriggerAction respawn point event (optional)", PatchType = typeof(Patch_SaveTriggerAction_CoopRespawnPoint), Required = false },
            new Descriptor { Name = "TimelineSaveMoudle respawn point event (optional)", PatchType = typeof(Patch_TimelineSaveMoudle_CoopRespawnPoint), Required = false },
            new Descriptor { Name = "HitActiveObservers.Notify coop combat (optional)", PatchType = typeof(Patch_HitActiveObservers_Notify_CoopCombat), Required = false },
            new Descriptor { Name = "UIManager.CanOpenPauseMenu coop spectate pause (optional)", PatchType = typeof(Patch_UIManager_CanOpenPauseMenu_CoopSpectate), Required = false },
            new Descriptor { Name = "PlayerShurikenModule.CreateShuriken coop fx (optional)", PatchType = typeof(Patch_PlayerShurikenModule_CreateShuriken_CoopFx), Required = false },
            new Descriptor { Name = "ShurikenObject.Shoot coop fx (optional)", PatchType = typeof(Patch_ShurikenObject_Shoot_CoopFx), Required = false },
            new Descriptor { Name = "ShurikenObject.OnHit coop fx (optional)", PatchType = typeof(Patch_ShurikenObject_OnHit_CoopFx), Required = false },
            new Descriptor { Name = "ShurikenObject.FixedUpdate coop puppet hit (optional)", PatchType = typeof(Patch_ShurikenObject_FixedUpdate_CoopPuppetHit), Required = false },
            new Descriptor { Name = "ShurikenObject.DetachFromWorld coop fx (optional)", PatchType = typeof(Patch_ShurikenObject_DetachFromWorld_CoopFx), Required = false },
            new Descriptor { Name = "ShurikenObject.OnDisable coop fx (optional)", PatchType = typeof(Patch_ShurikenObject_OnDisable_CoopFx), Required = false },
            new Descriptor { Name = "PlayerShurikenModule.ShurikenTeleport coop fx (optional)", PatchType = typeof(Patch_PlayerShurikenModule_ShurikenTeleport_CoopFx), Required = false },
            new Descriptor { Name = "BossChallengeSelectUI.StartSelected", PatchType = typeof(Patch_BossChallenge_Select), BossChallenge = true },
            new Descriptor { Name = "GameManager.BossChallengeScene", PatchType = typeof(Patch_BossChallenge_Entry), BossChallenge = true },
            new Descriptor { Name = "GameManager.MoveScene2NextStage (challenge)", PatchType = typeof(Patch_BossChallenge_Advance), BossChallenge = true },
            new Descriptor { Name = "SceneMoveTrigger.OnTriggerEnter2D (challenge)", PatchType = typeof(Patch_BossChallenge_TravelTrigger), BossChallenge = true },
            new Descriptor { Name = "BossBlackboard.PlayIntroCutSceneAndBoss (challenge)", PatchType = typeof(Patch_BossChallenge_Intro), BossChallenge = true },
            new Descriptor { Name = "BossBlackboard.CommitBossStart (challenge)", PatchType = typeof(Patch_BossChallenge_Start), BossChallenge = true },
            new Descriptor { Name = "CustomAnimator.ReplayCurrentClip (challenge)", PatchType = typeof(Patch_BossChallenge_AnimationReplay), BossChallenge = true },
            new Descriptor { Name = "BossChallengeStage.Update", PatchType = typeof(Patch_BossChallenge_TickStage), BossChallenge = true },
            new Descriptor { Name = "BossChallengeStage.RecordClear", PatchType = typeof(Patch_BossChallenge_RecordStage), BossChallenge = true },
            new Descriptor { Name = "BossChallengeTimer.CanInteract", PatchType = typeof(Patch_BossChallenge_CanRetry), BossChallenge = true },
            new Descriptor { Name = "BossDefenceUI.RebuildSegments (challenge bound)", PatchType = typeof(Patch_BossChallenge_DefenceRebuild), BossChallenge = true },
            new Descriptor { Name = "BossDefenceUI.SetActiveCount (challenge bound)", PatchType = typeof(Patch_BossChallenge_DefenceCount), BossChallenge = true },
            new Descriptor { Name = "BossChallengeTimer.Restart", PatchType = typeof(Patch_BossChallenge_Retry), BossChallenge = true },
            new Descriptor { Name = "BossChallengeRecord.MarkCleared", PatchType = typeof(Patch_BossChallenge_MarkCleared), BossChallenge = true },
            new Descriptor { Name = "BossChallengeRecord.SubmitTime", PatchType = typeof(Patch_BossChallenge_SubmitTime), BossChallenge = true },
            new Descriptor { Name = "PlayerDeadState.StopBgmIfBossStarted (challenge)", PatchType = typeof(Patch_BossChallenge_DeathMusic), BossChallenge = true },
            new Descriptor { Name = "BossChallengeBgmStopTrigger.OnTriggerEnter2D", PatchType = typeof(Patch_BossChallenge_ExitMusic), BossChallenge = true },
            new Descriptor { Name = "Door.Toggle (challenge)", PatchType = typeof(Patch_BossChallenge_DoorToggle), BossChallenge = true },
            new Descriptor { Name = "GameRestartScenarioEvent.StartScenario (challenge)", PatchType = typeof(Patch_BossChallenge_DeathRestart), BossChallenge = true },
            new Descriptor { Name = "GameInGame2MainMenuScenarioEvent.StartScenario (challenge)", PatchType = typeof(Patch_BossChallenge_ReturnMainMenu), BossChallenge = true },
            new Descriptor { Name = "GameSequenceManager.RegisterDynamicObject (challenge)", PatchType = typeof(Patch_BossChallenge_BombSpawn), BossChallenge = true },
            new Descriptor { Name = "KanaeChainBomb.Init (challenge)", PatchType = typeof(Patch_BossChallenge_ChainBombSpawn), BossChallenge = true },
            new Descriptor { Name = "KeeperAxe.Launch (challenge)", PatchType = typeof(Patch_BossChallenge_AxeLaunch), BossChallenge = true },
            new Descriptor { Name = "KanaeBomb.FixedUpdate (challenge)", PatchType = typeof(Patch_BossChallenge_BombTick), BossChallenge = true },
            new Descriptor { Name = "KanaePetalField.IsPlayerDead (challenge)", PatchType = typeof(Patch_BossChallenge_PetalTargets), BossChallenge = true },
            new Descriptor { Name = "KanaePetalField.AddOrbBurst (challenge)", PatchType = typeof(Patch_BossChallenge_OrbWarning), BossChallenge = true },
            new Descriptor { Name = "KanaePetalField.DrawPetal (challenge)", PatchType = typeof(Patch_BossChallenge_PetalWarning), BossChallenge = true },
        };

        internal static MethodInfo RequireTarget(Type type, string name, bool isStatic, Type returnType, params Type[] parameters)
        {
            var flags = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.ExactBinding
                | (isStatic ? BindingFlags.Static : BindingFlags.Instance);
            var method = type.GetMethod(name, flags, null, parameters, null);
            if (method == null || method.IsAbstract || method.IsGenericMethod || method.ReturnType != returnType)
            {
                string signature = string.Join(", ", parameters.Select(p => p.Name));
                throw new MissingMethodException($"Expected {returnType.Name} {type.FullName}.{name}({signature})");
            }
            return method;
        }

        public static PatchReport ApplyAll(Harmony harmony)
        {
            var report = new PatchReport();
            bool challengeReady = true;
            foreach (var d in Descriptors)
            {
                var status = new PatchStatus { Name = d.Name, PatchType = d.PatchType, Required = d.Required };
                try
                {
                    var processor = harmony.CreateClassProcessor(d.PatchType);
                    var methods = processor.Patch();
                    status.PatchedMethodCount = methods?.Count(m => m != null) ?? 0;
                    status.Applied = status.PatchedMethodCount == 1;
                    if (!status.Applied) status.Error = $"expected one patched method, got {status.PatchedMethodCount}";
                }
                catch (Exception ex)
                {
                    status.Applied = false;
                    var cause = ex.GetBaseException();
                    status.Error = cause.GetType().Name + ": " + cause.Message;
                }
                report.Add(status);
                if (d.BossChallenge || d.PatchType == typeof(Patch_PlayerDeadState_Enter_CoopDeathRules) ||
                    d.PatchType == typeof(Patch_HitActiveObservers_Notify_CoopCombat)) challengeReady &= status.Applied;
                if (d.PatchType == typeof(Patch_TimelineModulePlayer_Play)) CutsceneSync.Available = status.Applied;
                if (status.Applied) CoopLog.I($"[Patch] OK {d.Name}");
                else CoopLog.W($"[Patch] {(d.Required ? "REQUIRED" : "OPTIONAL")} {d.Name} -> {status.Error}");
            }
            try { BossChallengeRuntime.Available = challengeReady && BossChallengeRuntime.CheckNativeBindings(); }
            catch (Exception ex)
            {
                BossChallengeRuntime.Available = false;
                CoopLog.W("[Patch] BossChallenge bindings: " + ex.GetBaseException().Message);
            }
            return report;
        }
    }
}
