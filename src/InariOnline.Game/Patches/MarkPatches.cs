using System;
using System.Collections.Generic;
using System.Reflection;
using DHUtil.DamageReaction;
using HarmonyLib;
using InariOnline.Core.Rules;
using InariOnline.Game.Coop;
using UnityEngine;

namespace InariOnline.Game.Patches
{
    internal static class MarkHookLogic
    {
        private static float _lastWarnAt = -10f;
        internal static readonly Dictionary<WeakPointComponent, ExplosionState> Explosions = new Dictionary<WeakPointComponent, ExplosionState>();

        internal sealed class ExplosionState
        {
            public WeakPointComponent WeakPoint;
            public MarkDetonation Detonation;
            public int Before;
            public float ResetTime;
            public bool Reset;
            public bool OriginalCompleted;
        }

        internal static bool TryBeginExplosion(WeakPointComponent weakPoint, uint targetId, MarkOwner attacker, out ExplosionState state)
        {
            state = null;
            if (Explosions.ContainsKey(weakPoint) || !CoopRuntime.Marks.TryPrepareDetonation(targetId, attacker, out var attempt))
                return false;
            var explosion = new ExplosionState
            {
                WeakPoint = weakPoint, Detonation = attempt, Before = weakPoint.WeakPoint, ResetTime = weakPoint.ResetTime
            };
            Explosions.Add(weakPoint, explosion);
            state = explosion;
            return true;
        }

        public static MarkOwner? ResolveOwner(DamageSender sender)
        {
            if (CombatSyncRuntime.RemoteOwner(sender) is MarkOwner remote)
                return CoopRuntime.Players.IsCurrent(remote) ? remote : (MarkOwner?)null;
            return ResolveOwner(sender?.Source as PlayerInGameEntity);
        }

        private static MarkOwner? ResolveOwner(PlayerInGameEntity player)
        {
            if (player == null) return null;
            if (CoopRuntime.Players.TryResolveOwner(player, out var owner)) return owner;
            var gm = Singleton<GameManager>.Instance;
            if (gm != null && gm.PlayerStateMachine != null && gm.PlayerStateMachine.Entity == player)
                return new MarkOwner(PlayerId.Host, 0);
            return null;
        }

        public static (int Before, MarkOwner? Owner)? Capture<T>(ShurikenComponent<T> shuriken) where T : WeaktableCharacterInGameEntity
        {
            if (!CoopRuntime.AuthoritativeMarkRules || shuriken == null || shuriken.Owner == null) return null;
            var weakPoint = shuriken.Owner.EnemyWeakPointComponent;
            if (weakPoint == null) return null;
            var kunai = shuriken.ShurikenObject;
            return (weakPoint.WeakPoint, kunai != null ? ResolveOwner(kunai.PlayerInGameEntity) : null);
        }

        public static void RecordAdded(WeaktableCharacterInGameEntity target, (int Before, MarkOwner? Owner)? before)
        {
            if (!CoopRuntime.AuthoritativeMarkRules || target == null || !before.HasValue) return;
            var weakPoint = target.EnemyWeakPointComponent;
            if (weakPoint == null || weakPoint.WeakPoint <= before.Value.Before) return;
            uint id = CoopRuntime.EntityIds.GetId(target);
            int current = Math.Min(weakPoint.WeakPoint, MarkOwnershipTracker.MaxMarksPerTarget);
            int previous = Math.Min(before.Value.Before, current);
            while (CoopRuntime.Marks.Count(id) < previous) CoopRuntime.Marks.TryAddMark(id, null);
            var owner = before.Value.Owner;
            if (owner.HasValue && !CoopRuntime.Players.IsCurrent(owner.Value)) owner = null;
            for (int i = previous; i < current; i++) CoopRuntime.Marks.TryAddMark(id, owner);
        }

        public static void ApplyGuestMark(WeaktableCharacterInGameEntity target, MarkOwner owner, float angle)
        {
            var point = target.EnemyWeakPointComponent;
            if (point == null || point.WeakPoint >= MarkOwnershipTracker.MaxMarksPerTarget) return;
            var gm = Singleton<GameManager>.Instance;
            if (gm == null || gm.PlayerStateMachine == null || gm.PlayerStateMachine.Entity == null) return;
            float cooldown = gm.PlayerStateMachine.Entity.StatComponent.GetFinalStat(StatType.WeakPointCooldown);
            int before = point.WeakPoint;
            point.RequestWeakPoint(1, angle, cooldown, isStick: true, source: target);
            RecordAdded(target, (before, owner));
        }

        public static void Warn(Exception error)
        {
            if (Time.unscaledTime - _lastWarnAt < 1f) return;
            _lastWarnAt = Time.unscaledTime;
            CoopLog.W("[Marks] " + error.Message);
        }
    }

    [HarmonyPatch(typeof(InGameEntity), nameof(InGameEntity.RequestDamage), typeof(DamageSender))]
    internal static class Patch_InGameEntity_RequestDamage_CoopAttribution
    {
        private static bool Prefix(InGameEntity __instance, DamageSender __0, out (bool Applied, DamageSender Previous) __state)
        {
            __state = default;
            if ((__0?.AttackType == AttackType.ShurikenStuck || __0?.AttackType == AttackType.ShurikenDash) &&
                EntitySyncRuntime.IsGuestPuppet(__instance) && __0.Source == Singleton<GameManager>.Instance?.PlayerStateMachine?.Entity)
                return false;
            __state = (true, CombatSyncRuntime.BeginDamageResolution(__0));
            return true;
        }

        private static void Finalizer((bool Applied, DamageSender Previous) __state)
        {
            if (__state.Applied) CombatSyncRuntime.EndDamageResolution(__state.Previous);
        }
    }

    [HarmonyPatch]
    internal static class Patch_EnemyShuriken_RequestShuriken
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(EnemyShurikenComponent),
            nameof(EnemyShurikenComponent.RequestShuriken), false, typeof(ShurikenComponent.ShurikenInfo));

        private static void Prefix(EnemyShurikenComponent __instance, out (int, MarkOwner?)? __state)
        {
            __state = null;
            try { __state = MarkHookLogic.Capture(__instance); }
            catch (Exception ex) { MarkHookLogic.Warn(ex); }
        }

        private static void Postfix(EnemyShurikenComponent __instance, (int, MarkOwner?)? __state, bool __runOriginal)
        {
            if (!__runOriginal) return;
            try { MarkHookLogic.RecordAdded(__instance.Owner, __state); }
            catch (Exception ex) { MarkHookLogic.Warn(ex); }
        }
    }

    [HarmonyPatch]
    internal static class Patch_BossShuriken_RequestShuriken
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(BossShurikenComponent),
            nameof(BossShurikenComponent.RequestShuriken), false, typeof(ShurikenComponent.ShurikenInfo));

        private static void Prefix(BossShurikenComponent __instance, out (int, MarkOwner?)? __state)
        {
            __state = null;
            try { __state = MarkHookLogic.Capture(__instance); }
            catch (Exception ex) { MarkHookLogic.Warn(ex); }
        }

        private static void Postfix(BossShurikenComponent __instance, (int, MarkOwner?)? __state, bool __runOriginal)
        {
            if (!__runOriginal) return;
            try { MarkHookLogic.RecordAdded(__instance.Owner, __state); }
            catch (Exception ex) { MarkHookLogic.Warn(ex); }
        }
    }

    [HarmonyPatch]
    internal static class Patch_EnemyWeakPoint_Reset
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(EnemyWeakPointComponent),
            nameof(EnemyWeakPointComponent.ResetWeakPoint), false, typeof(void));

        private static void Postfix(EnemyWeakPointComponent __instance, bool __runOriginal)
        {
            if (!CoopRuntime.AuthoritativeMarkRules || !__runOriginal || __instance.WeakPoint != 0) return;
            if (MarkHookLogic.Explosions.TryGetValue(__instance, out var explosion))
                explosion.Reset = true;
            else if (CoopRuntime.EntityIds.TryGetId(__instance.Owner, out uint id))
                CoopRuntime.Marks.Reset(id);
        }
    }

    [HarmonyPatch]
    internal static class Patch_EnemyWeakPoint_Request
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(WeakPointComponent),
            nameof(WeakPointComponent.RequestWeakPoint), false, typeof(void), typeof(WeakPointInfo));

        private static bool Prefix(WeakPointComponent __instance, ref WeakPointInfo __0)
        {
            if (!CoopRuntime.AuthoritativeMarkRules || !(__instance is EnemyWeakPointComponent) || __0 == null || __0.Amount <= 0) return true;
            int amount = Math.Max(0, MarkOwnershipTracker.MaxMarksPerTarget - __instance.WeakPoint);
            if (__0.Amount <= amount) return true;
            __0 = new WeakPointInfo
            {
                Amount = amount, Angle = __0.Angle, ResetTime = __0.ResetTime, IsStick = __0.IsStick,
                Source = __0.Source, WeakPointSide = __0.WeakPointSide
            };
            return true;
        }
    }

    [HarmonyPatch]
    internal static class Patch_DamageReceiver_ResolvedWeakPoint
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(DamageReceiver),
            nameof(DamageReceiver.ResolvedWeakPoint), false, typeof(void), typeof(WeakPointComponent));

        private static bool Prefix(DamageReceiver __instance, WeakPointComponent __0)
        {
            if (!CoopRuntime.AuthoritativeMarkRules || !(__0 is EnemyWeakPointComponent) || __0.WeakPoint == 0) return true;
            var owner = MarkHookLogic.ResolveOwner(__instance.Sender);
            if (owner.HasValue && CoopRuntime.EntityIds.TryGetId(__0.Owner, out uint id) && CoopRuntime.Marks.HasOwnMark(id, owner.Value)) return true;
            __instance.ResolvedCommon();
            return false;
        }
    }

    [HarmonyPatch]
    internal static class Patch_DamageReaction_CommonAttackWeakPoint
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(DamageReactionModule),
            "IsCommonAttackWeakPointAllowed", true, typeof(bool), typeof(AttackType));

        private static void Postfix(AttackType __0, ref bool __result)
        {
            if (CoopRuntime.AuthoritativeMarkRules && __0 == AttackType.CommonAttack && CombatSyncRuntime.IsResolvingGuestAttack)
                __result = true;
        }
    }

    [HarmonyPatch]
    internal static class Patch_DamageReaction_TriggerWeakPointExplosion
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(DamageReactionModule),
            nameof(DamageReactionModule.TriggerWeakPointExplosion), true, typeof(void), typeof(IDamageReactionHost),
            typeof(IReadOnlyDictionary<int, WeakPointExplosionEntry>), typeof(DamageSender));

        private static bool Prefix(IDamageReactionHost __0, IReadOnlyDictionary<int, WeakPointExplosionEntry> __1, DamageSender __2,
            out MarkHookLogic.ExplosionState __state)
        {
            __state = null;
            if (!CoopRuntime.AuthoritativeMarkRules || !(__0 is WeaktableCharacterInGameEntity target) || target == null) return true;
            try
            {
                var weakPoint = target.EnemyWeakPointComponent;
                if (weakPoint == null || weakPoint.WeakPoint == 0 || __1 == null || !__1.ContainsKey(weakPoint.WeakPoint)) return true;
                var attacker = MarkHookLogic.ResolveOwner(__2);
                if (!attacker.HasValue || !CoopRuntime.EntityIds.TryGetId(target, out uint id)) return false;
                return MarkHookLogic.TryBeginExplosion(weakPoint, id, attacker.Value, out __state);
            }
            catch (Exception ex) { MarkHookLogic.Warn(ex); return false; }
        }

        private static void Postfix(MarkHookLogic.ExplosionState __state, bool __runOriginal)
        {
            // Harmony may run postfixes even when a prefix skipped the original.
            if (__runOriginal && __state != null) __state.OriginalCompleted = true;
        }

        private static void Finalizer(MarkHookLogic.ExplosionState __state, Exception __exception)
        {
            if (__state == null) return;
            MarkHookLogic.Explosions.Remove(__state.WeakPoint);
            try
            {
                if (__exception != null)
                {
                    int missing = __state.Before - __state.WeakPoint.WeakPoint;
                    if (missing > 0) __state.WeakPoint.RequestWeakPoint(missing, 0f, __state.ResetTime, isStick: false, __state.WeakPoint.Owner);
                }
                else if (__state.OriginalCompleted && __state.Reset)
                    CoopRuntime.Marks.CommitDetonation(__state.Detonation, nativeSucceeded: true);
            }
            catch (Exception ex) { MarkHookLogic.Warn(ex); }
        }
    }
}
