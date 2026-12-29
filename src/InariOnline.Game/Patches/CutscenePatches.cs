using HarmonyLib;
using InariOnline.Game.Coop;

namespace InariOnline.Game.Patches
{
    /// <summary>全员共同剧情：本地 TimelineModulePlayer.Play 前置拦截，等待所有玩家触发同一剧情后再由房主统一放行播放。</summary>
    [HarmonyPatch(typeof(TimelineModulePlayer), nameof(TimelineModulePlayer.Play))]
    internal static class Patch_TimelineModulePlayer_Play
    {
        private static bool Prefix(TimelineModulePlayer __instance)
        {
            return !CutsceneSync.ShouldBlockLocalPlay(__instance);
        }

        private static void Postfix(TimelineModulePlayer __instance)
        {
            CutsceneSync.NotifyLocalPlayed(__instance);
        }
    }
}
