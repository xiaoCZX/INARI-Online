using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using InariOnline.Game.Coop;
using UnityEngine;

namespace InariOnline.Game.Patches
{
    internal static class ShurikenFxHooks
    {
        internal static PlayerStateMachine LocalPlayer(PlayerShurikenModule module)
        {
            var gm = Singleton<GameManager>.Instance;
            var machine = gm != null ? gm.PlayerStateMachine : null;
            return machine != null && machine.ShurikenModule == module ? machine : null;
        }

        internal static void Remove(ShurikenObject shuriken)
        {
            try { ShurikenFxRuntime.OnLocalRemove(shuriken); }
            catch (Exception ex) { CoopLog.W("[ShurikenFx] 上报移除失败：" + ex.Message); }
        }
    }

    [HarmonyPatch(typeof(ShurikenObject), nameof(ShurikenObject.Shoot), typeof(int), typeof(float), typeof(InGameEntity))]
    internal static class Patch_ShurikenObject_Shoot_CoopFx
    {
        private sealed class Launch { public ulong Id; }
        private static readonly ConditionalWeakTable<ShurikenObject, Launch> Launches = new ConditionalWeakTable<ShurikenObject, Launch>();
        private static ulong _lastLaunch;

        internal static ulong LastLaunch => _lastLaunch;

        internal static ulong TakeLaunch(ShurikenObject shuriken, ulong after)
        {
            if (!Launches.TryGetValue(shuriken, out var launch) || launch.Id <= after) return 0;
            Launches.Remove(shuriken);
            return launch.Id;
        }

        private static void Prefix(ShurikenObject __instance) => ShurikenFxHooks.Remove(__instance);

        private static void Postfix(ShurikenObject __instance, bool __runOriginal)
        {
            if (!__runOriginal || !CoopRuntime.InSession) return;
            try { Launches.GetValue(__instance, _ => new Launch()).Id = ++_lastLaunch; }
            catch (Exception ex) { CoopLog.W("[ShurikenFx] 无法记录投掷：" + ex.Message); }
        }
    }

    [HarmonyPatch(typeof(PlayerShurikenModule), nameof(PlayerShurikenModule.CreateShuriken))]
    internal static class Patch_PlayerShurikenModule_CreateShuriken_CoopFx
    {
        private static void Prefix(PlayerShurikenModule __instance, out (uint Scene, ulong Before) __state)
        {
            __state = default;
            try
            {
                if (ShurikenFxHooks.LocalPlayer(__instance) != null)
                    __state = (CombatSyncRuntime.GetLocalScene(), Patch_ShurikenObject_Shoot_CoopFx.LastLaunch);
            }
            catch (Exception) { }
        }

        private static void Postfix(PlayerShurikenModule __instance, (uint Scene, ulong Before) __state, bool __runOriginal)
        {
            if (!__runOriginal || __state.Scene == 0) return;
            try
            {
                var machine = ShurikenFxHooks.LocalPlayer(__instance);
                if (machine == null || __state.Scene != CombatSyncRuntime.GetLocalScene()) return;
                // Native CreateShuriken clears the list first. A pooled object can be launched again with the same list count.
                foreach (var shuriken in __instance.ActiveShurikens)
                {
                    if (shuriken == null || shuriken.PlayerInGameEntity != machine.Entity) continue;
                    ulong id = Patch_ShurikenObject_Shoot_CoopFx.TakeLaunch(shuriken, __state.Before);
                    if (id != 0) ShurikenFxRuntime.OnLocalThrow(shuriken, machine, __state.Scene, id);
                }
            }
            catch (Exception ex) { CoopLog.W("[ShurikenFx] 上报投掷失败：" + ex.Message); }
        }
    }

    [HarmonyPatch(typeof(ShurikenObject), "OnHit", typeof(GameObject))]
    internal static class Patch_ShurikenObject_OnHit_CoopFx
    {
        private static void Postfix(ShurikenObject __instance, GameObject __0, bool __runOriginal)
        {
            if (!__runOriginal) return;
            try { ShurikenFxRuntime.OnLocalStick(__instance, __0); }
            catch (Exception ex) { CoopLog.W("[ShurikenFx] 上报钉附失败：" + ex.Message); }
        }
    }

    [HarmonyPatch(typeof(ShurikenObject), "FixedUpdate")]
    internal static class Patch_ShurikenObject_FixedUpdate_CoopPuppetHit
    {
        private static readonly System.Reflection.MethodInfo OnHit = AccessTools.Method(typeof(ShurikenObject), "OnHit", new[] { typeof(GameObject) });

        private static void Postfix(ShurikenObject __instance, bool __runOriginal)
        {
            if (!__runOriginal || CoopRuntime.Role != CoopNetRole.Guest || OnHit == null) return;
            try
            {
                if (ShurikenFxRuntime.TryHitLocalPuppet(__instance, out var target))
                    OnHit.Invoke(__instance, new object[] { target });
            }
            catch (Exception ex) { CoopLog.W("[ShurikenFx] 客人苦无命中傀儡失败：" + ex.Message); }
        }
    }

    // TryDestroyShuriken detaches immediately, including the fade-out cases.
    [HarmonyPatch(typeof(ShurikenObject), "DetachFromWorld")]
    internal static class Patch_ShurikenObject_DetachFromWorld_CoopFx
    {
        private static void Prefix(ShurikenObject __instance) => ShurikenFxHooks.Remove(__instance);
    }

    [HarmonyPatch(typeof(ShurikenObject), "OnDisable")]
    internal static class Patch_ShurikenObject_OnDisable_CoopFx
    {
        private static void Prefix(ShurikenObject __instance) => ShurikenFxHooks.Remove(__instance);
    }

    [HarmonyPatch(typeof(PlayerShurikenModule), nameof(PlayerShurikenModule.ShurikenTeleport))]
    internal static class Patch_PlayerShurikenModule_ShurikenTeleport_CoopFx
    {
        private struct Teleport
        {
            public uint Scene;
            public long Sequence;
            public Vector2 Start, Impact;
        }

        private static void Prefix(PlayerShurikenModule __instance, out Teleport __state)
        {
            __state = default;
            try
            {
                var machine = ShurikenFxHooks.LocalPlayer(__instance);
                uint scene = CombatSyncRuntime.GetLocalScene();
                if (machine == null || scene == 0) return;
                var kunai = __instance.GetDashTargetShuriken();
                if (kunai == null || kunai.PlayerInGameEntity != machine.Entity) return;
                __state = new Teleport
                {
                    Scene = scene, Sequence = machine.TeleportSequence, Start = machine.GetColliderCenter(),
                    Impact = kunai.transform.position
                };
            }
            catch (Exception) { }
        }

        private static void Postfix(PlayerShurikenModule __instance, Teleport __state, bool __runOriginal)
        {
            if (!__runOriginal || __state.Scene == 0) return;
            try
            {
                var machine = ShurikenFxHooks.LocalPlayer(__instance);
                if (machine == null || __state.Scene != CombatSyncRuntime.GetLocalScene() || machine.TeleportSequence != __state.Sequence + 1) return;
                Vector2 end = machine.GetColliderCenter();
                if ((end - __state.Start).sqrMagnitude > 0.04f) ShurikenFxRuntime.OnLocalDash(__state.Start, end, __state.Scene);
                // A synchronized enemy can have its local colliders disabled. The host resolves the impact against its own targets.
                if ((end - __state.Impact).sqrMagnitude <= 16f)
                    CombatSyncRuntime.SendGuestKunaiTeleport(machine, __state.Start, end, __state.Impact);
            }
            catch (Exception ex) { CoopLog.W("[ShurikenFx] 上报闪现失败：" + ex.Message); }
        }
    }
}
