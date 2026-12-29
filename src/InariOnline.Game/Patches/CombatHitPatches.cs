using HarmonyLib;
using Inari.Hit;
using InariOnline.Game.Coop;

namespace InariOnline.Game.Patches
{
    /// <summary>记录命中框本帧是否处于有效攻击判定窗口（供房主端判断怪物/BOSS 是否命中客人）。</summary>
    [HarmonyPatch(typeof(WindowLifetime), nameof(WindowLifetime.TryTick))]
    internal static class Patch_WindowLifetime_TryTick_CoopCombat
    {
        private static void Postfix(HitInstance instance, bool __result) { CombatSyncRuntime.OnLifetimeTicked(instance, __result); }
    }

    [HarmonyPatch(typeof(OneShotLifetime), nameof(OneShotLifetime.TryTick))]
    internal static class Patch_OneShotLifetime_TryTick_CoopCombat
    {
        private static void Postfix(HitInstance instance, bool __result) { CombatSyncRuntime.OnLifetimeTicked(instance, __result); }
    }

    [HarmonyPatch(typeof(PersistentLifetime), nameof(PersistentLifetime.TryTick))]
    internal static class Patch_PersistentLifetime_TryTick_CoopCombat
    {
        private static void Postfix(HitInstance instance, bool __result) { CombatSyncRuntime.OnLifetimeTicked(instance, __result); }
    }

    [HarmonyPatch(typeof(ExternalLifetime), nameof(ExternalLifetime.TryTick))]
    internal static class Patch_ExternalLifetime_TryTick_CoopCombat
    {
        private static void Postfix(HitInstance instance, bool __result) { CombatSyncRuntime.OnLifetimeTicked(instance, __result); }
    }

    [HarmonyPatch(typeof(InlineLifetime), nameof(InlineLifetime.TryTick))]
    internal static class Patch_InlineLifetime_TryTick_CoopCombat
    {
        private static void Postfix(HitInstance instance, bool __result) { CombatSyncRuntime.OnLifetimeTicked(instance, __result); }
    }

    /// <summary>命中框每帧 Tick 结束后（房主端）：对处于激活窗口的敌人/BOSS 攻击框检测客人显示代理。</summary>
    [HarmonyPatch(typeof(HitInstance), "Tick")]
    internal static class Patch_HitInstance_Tick_CoopCombat
    {
        private static void Postfix(HitInstance __instance)
        {
            CombatSyncRuntime.OnHitInstanceTick(__instance);
        }
    }
}
