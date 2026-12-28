using HarmonyLib;
using InariOnline.Game.Coop;

namespace InariOnline.Game.Patches
{
    /// <summary>全员共同剧情：任意 TimelineModulePlayer.Play 执行后上报（是否真正广播由规则与抑制标记决定）。</summary>
    [HarmonyPatch(typeof(TimelineModulePlayer), nameof(TimelineModulePlayer.Play))]
    internal static class Patch_TimelineModulePlayer_Play
    {
        private static void Postfix(TimelineModulePlayer __instance)
        {
            CutsceneSync.NotifyLocalPlayed(__instance);
        }
    }
}
