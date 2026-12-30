using HarmonyLib;
using Inari.Hit;
using InariOnline.Game.Coop;

namespace InariOnline.Game.Patches
{
    // The game calls Notify after TryTick succeeds, including one-shot and catch-up frames.
    [HarmonyPatch(typeof(HitActiveObservers), "Notify")]
    internal static class Patch_HitActiveObservers_Notify_CoopCombat
    {
        private static void Postfix(HitInstance instance) => CombatSyncRuntime.OnHitActive(instance);
    }
}
