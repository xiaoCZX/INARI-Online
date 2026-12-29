using System;
using HarmonyLib;
using InariOnline.Game.Coop;

namespace InariOnline.Game.Patches
{
    /// <summary>
    /// 原版在 PlayerStateType.Dead 状态禁止打开暂停菜单；联机模式1观战/死亡等待期间我们接管了重开流程，
    /// 玩家会停留在 Dead 状态，需要允许 Esc 打开暂停菜单以便退出/离开存档。
    /// </summary>
    [HarmonyPatch(typeof(UIManager), "get_CanOpenPauseMenu")]
    internal static class Patch_UIManager_CanOpenPauseMenu_CoopSpectate
    {
        private static void Postfix(ref bool __result)
        {
            if (__result) return;
            try
            {
                if (!CoopRuntime.InSession) return;
                if (!RespawnRuleRuntime.WaitingRespawn) return; // 观战等待（模式1）或惩罚等待（模式2）都允许 Esc 打开菜单退出
                var gm = Singleton<GameManager>.Instance;
                if (gm == null) return;
                var im = gm.InputManager;
                if (im == null || !im.IsPlayerMapEnabled || im.IsSceneTransitioning) return;
                if (gm.PlayMode != PlayMode.GameMode && gm.PlayMode != PlayMode.FreeCutSceneMode) return;
                __result = true;
            }
            catch (Exception) { }
        }
    }
}
