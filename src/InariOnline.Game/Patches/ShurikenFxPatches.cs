using HarmonyLib;
using InariOnline.Game.Coop;
using UnityEngine;

namespace InariOnline.Game.Patches
{
    /// <summary>本地主角投掷苦无（普通苦无）成功后上报视觉特效事件。</summary>
    [HarmonyPatch(typeof(PlayerShurikenModule), nameof(PlayerShurikenModule.CreateShuriken))]
    internal static class Patch_PlayerShurikenModule_CreateShuriken_CoopFx
    {
        private static void Postfix(PlayerShurikenModule __instance)
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var psm = gm != null ? gm.PlayerStateMachine : null;
                if (psm == null || __instance == null || psm.ShurikenModule != __instance) return;
                var list = __instance.ActiveShurikens;
                if (list == null || list.Count == 0) return;
                var s = list[list.Count - 1];
                if (s == null) return;
                float speed = psm.CombatProfile != null ? psm.CombatProfile.ShurikenSpeed : 20f;
                ShurikenFxRuntime.OnLocalThrow(s.transform.position.x, s.transform.position.y, s.transform.eulerAngles.z, speed, s.Range);
            }
            catch (System.Exception) { }
        }
    }

    /// <summary>本地主角苦无闪现（ShurikenTeleport）前后记录起止点，上报闪现特效事件。</summary>
    [HarmonyPatch(typeof(PlayerShurikenModule), nameof(PlayerShurikenModule.ShurikenTeleport))]
    internal static class Patch_PlayerShurikenModule_ShurikenTeleport_CoopFx
    {
        private static Vector2 _start;
        private static bool _valid;

        private static void Prefix(PlayerShurikenModule __instance)
        {
            _valid = false;
            if (!CoopRuntime.InSession || __instance == null) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var psm = gm != null ? gm.PlayerStateMachine : null;
                if (psm == null || psm.ShurikenModule != __instance) return;
                _start = psm.GetColliderCenter();
                _valid = true;
            }
            catch (System.Exception) { _valid = false; }
        }

        private static void Postfix(PlayerShurikenModule __instance)
        {
            if (!_valid) return;
            _valid = false;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var psm = gm != null ? gm.PlayerStateMachine : null;
                if (psm == null || psm.ShurikenModule != __instance) return;
                Vector2 end = psm.GetColliderCenter();
                if ((end - _start).sqrMagnitude > 0.04f) ShurikenFxRuntime.OnLocalDash(_start, end);
            }
            catch (System.Exception) { }
        }
    }
}
