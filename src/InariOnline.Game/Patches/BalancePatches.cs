using HarmonyLib;
using InariOnline.Game.Coop;

namespace InariOnline.Game.Patches
{
    /// <summary>敌人初始化时应用联机平衡（血量/韧性条增幅；仅联机会话且房主开启时生效，单机无影响）。</summary>
    [HarmonyPatch(typeof(EnemyInGameEntity), nameof(EnemyInGameEntity.Initialize))]
    internal static class Patch_EnemyInGameEntity_Initialize_CoopBalance
    {
        private static void Postfix(EnemyInGameEntity __instance)
        {
            CoopBalanceRuntime.OnEntityInitialized(__instance, "敌人");
        }
    }

    /// <summary>BOSS 初始化时应用联机平衡。</summary>
    [HarmonyPatch(typeof(BossInGameEntity), nameof(BossInGameEntity.Initialize))]
    internal static class Patch_BossInGameEntity_Initialize_CoopBalance
    {
        private static void Postfix(BossInGameEntity __instance)
        {
            CoopBalanceRuntime.OnEntityInitialized(__instance, "BOSS");
        }
    }
}
