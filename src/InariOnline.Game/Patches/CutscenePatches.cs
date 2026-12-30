using System;
using System.Reflection;
using HarmonyLib;
using InariOnline.Game.Coop;

namespace InariOnline.Game.Patches
{
    /// <summary>全员共同剧情：本地 TimelineModulePlayer.Play 前置拦截，等待所有玩家触发同一剧情后再由房主统一放行播放。</summary>
    [HarmonyPatch]
    internal static class Patch_TimelineModulePlayer_Play
    {
        private static MethodBase TargetMethod()
        {
            if (!CutsceneSync.CanIdentifyCutscenes)
                throw new MissingFieldException(typeof(TimelineModulePlayer).FullName, "PlayMode playMode");
            return PatchRegistry.RequireTarget(typeof(TimelineModulePlayer), nameof(TimelineModulePlayer.Play), false, typeof(void));
        }

        private static bool Prefix(TimelineModulePlayer __instance) => !CutsceneSync.ShouldBlockLocalPlay(__instance);
    }
}
