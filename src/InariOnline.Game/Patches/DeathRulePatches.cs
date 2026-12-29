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
    [HarmonyPatch(typeof(PlayerDeadState), nameof(PlayerDeadState.Enter))]
    internal static class Patch_PlayerDeadState_Enter_CoopDeathRules
    {
        private static readonly FieldInfo OverrideField = typeof(PlayerStateMachine).GetField("_deathRestartOverride", BindingFlags.Instance | BindingFlags.NonPublic);

        private static void Postfix(PlayerDeadState __instance)
        {
            try
            {
                var machine = __instance != null ? __instance.StateMachine : null;
                var gm = Singleton<GameManager>.Instance;
                if (machine == null || gm == null || gm.PlayerStateMachine != machine) return; // 只接管本地主角
                if (!CoopRuntime.InSession || CoopRuntime.Rules == null) return;
                if (OverrideField != null && OverrideField.GetValue(machine) is Action existing && existing != null) return; // 保留剧情死亡覆盖
                machine.SetDeathRestartOverride(() =>
                {
                    if (!RespawnRuleRuntime.OnLocalPlayerDied())
                    {
                        try { EventBus.Publish(new GameRestartScenarioEvent()); } catch (Exception) { }
                    }
                });
            }
            catch (Exception ex) { CoopLog.W("[Rules] 死亡接管异常：" + ex.Message); }
        }
    }

    /// <summary>存档点（重生点）触发保存：首次激活该重生点时通知规则运行时。</summary>
    [HarmonyPatch(typeof(SaveTriggerAction), nameof(SaveTriggerAction.ExecuteAction))]
    internal static class Patch_SaveTriggerAction_CoopRespawnPoint
    {
        private static void Postfix()
        {
            if (!CoopRuntime.InSession) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var og = gm != null && gm.DataManager != null ? gm.DataManager.OutGameData : null;
                if (og == null) return;
                Vector3 p = og.SpawnPoint;
                string scene = AvatarStateUtil.GetCurrentSceneName(gm);
                if (string.IsNullOrEmpty(scene)) scene = og.CurrentSceneName ?? string.Empty;
                string key = $"save|{scene}|{Mathf.RoundToInt(p.x * 100f)}|{Mathf.RoundToInt(p.y * 100f)}";
                RespawnRuleRuntime.OnLocalCheckpointActivated(key, scene, p.x, p.y);
            }
            catch (Exception ex) { CoopLog.W("[Rules] 存档点激活处理异常：" + ex.Message); }
        }
    }

    /// <summary>剧情保存点（TimelineSaveMoudle）写入新重生点时同样算激活新重生点。</summary>
    [HarmonyPatch(typeof(Resources.Scripts.Timeline.Player.TimelineSaveMoudle), nameof(Resources.Scripts.Timeline.Player.TimelineSaveMoudle.SaveSpawnPoint))]
    internal static class Patch_TimelineSaveMoudle_CoopRespawnPoint
    {
        private static void Postfix()
        {
            if (!CoopRuntime.InSession) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var og = gm != null && gm.DataManager != null ? gm.DataManager.OutGameData : null;
                if (og == null) return;
                Vector3 p = og.SpawnPoint;
                string scene = AvatarStateUtil.GetCurrentSceneName(gm);
                if (string.IsNullOrEmpty(scene)) scene = og.CurrentSceneName ?? string.Empty;
                string key = $"timeline|{scene}|{Mathf.RoundToInt(p.x * 100f)}|{Mathf.RoundToInt(p.y * 100f)}";
                RespawnRuleRuntime.OnLocalCheckpointActivated(key, scene, p.x, p.y);
            }
            catch (Exception ex) { CoopLog.W("[Rules] 剧情重生点激活处理异常：" + ex.Message); }
        }
    }
}
