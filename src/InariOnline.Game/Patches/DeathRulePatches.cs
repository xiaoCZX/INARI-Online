using System;
using System.Reflection;
using DHUtil;
using DHUtil.Scenario;
using HarmonyLib;
using InariOnline.Game.Coop;
using UnityEngine;

namespace InariOnline.Game.Patches
{
    /// <summary>本地主角进入死亡状态：设置死亡重开覆盖回调，由 RespawnRuleRuntime 按死亡模式/惩罚等待后再重开。</summary>
    [HarmonyPatch]
    internal static class Patch_PlayerDeadState_Enter_CoopDeathRules
    {
        private static readonly FieldInfo OverrideField = typeof(PlayerStateMachine).GetField("_deathRestartOverride", BindingFlags.Instance | BindingFlags.NonPublic);

        private static MethodBase TargetMethod()
        {
            if (OverrideField?.FieldType != typeof(Action))
                throw new MissingFieldException(typeof(PlayerStateMachine).FullName, "Action _deathRestartOverride");
            PatchRegistry.RequireTarget(typeof(PlayerStateMachine), nameof(PlayerStateMachine.SetDeathRestartOverride),
                false, typeof(void), typeof(Action));
            return PatchRegistry.RequireTarget(typeof(PlayerDeadState), nameof(PlayerDeadState.Enter), false, typeof(void));
        }

        private static void Postfix(PlayerDeadState __instance)
        {
            if (!RespawnRuleRuntime.Enabled || __instance == null || OverrideField == null) return;
            try
            {
                var machine = __instance.StateMachine;
                var gm = Singleton<GameManager>.Instance;
                if (machine == null || gm == null || gm.PlayerStateMachine != machine) return; // 只接管本地主角
                if (OverrideField.GetValue(machine) != null) return; // 保留剧情死亡覆盖
                int epoch = RespawnRuleRuntime.BeginDeath();
                Action restart = () => RestartAfterDeath(epoch);
                machine.SetDeathRestartOverride(restart);
                RespawnRuleRuntime.ReleaseDeathOverride = () => RestoreOriginalRestart(machine, restart);
            }
            catch (Exception ex) { CoopLog.W("[Rules] 死亡接管异常：" + ex.Message); }
        }

        private static void RestartAfterDeath(int epoch)
        {
            if (!RespawnRuleRuntime.IsCurrentDeath(epoch)) return;
            try
            {
                if (RespawnRuleRuntime.OnLocalPlayerDied()) return;
            }
            catch (Exception ex)
            {
                RespawnRuleRuntime.ClearPending();
                CoopLog.W("[Rules] 联机死亡规则执行异常：" + ex.Message);
            }
            try { EventBus.Publish(new GameRestartScenarioEvent()); }
            catch (Exception ex) { CoopLog.W("[Rules] 发布重开事件异常：" + ex.Message); }
        }

        private static void RestoreOriginalRestart(PlayerStateMachine machine, Action restart)
        {
            try
            {
                if (machine != null && ReferenceEquals(OverrideField.GetValue(machine), restart))
                    machine.SetDeathRestartOverride(null);
            }
            catch (Exception ex) { CoopLog.W("[Rules] 清理联机死亡回调失败 " + ex.Message); }
        }
    }

    /// <summary>存档点（重生点）触发保存：首次激活该重生点时通知规则运行时。</summary>
    [HarmonyPatch(typeof(SaveTriggerAction), nameof(SaveTriggerAction.ExecuteAction))]
    internal static class Patch_SaveTriggerAction_CoopRespawnPoint
    {
        private static void Postfix(SaveTriggerAction __instance, Transform instigator) =>
            RespawnCheckpointObjects.NotifyLocalSave(__instance, instigator);
    }

    /// <summary>剧情保存点（TimelineSaveMoudle）写入新重生点时同样算激活新重生点。</summary>
    [HarmonyPatch(typeof(Resources.Scripts.Timeline.Player.TimelineSaveMoudle), nameof(Resources.Scripts.Timeline.Player.TimelineSaveMoudle.SaveSpawnPoint))]
    internal static class Patch_TimelineSaveMoudle_CoopRespawnPoint
    {
        private static void Postfix(Resources.Scripts.Timeline.Player.TimelineSaveMoudle __instance) =>
            RespawnCheckpointObjects.NotifyLocalSave(__instance);
    }
}
