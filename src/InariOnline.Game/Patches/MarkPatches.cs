using System;
using System.Collections.Generic;
using System.Reflection;
using DHUtil.DamageReaction;
using HarmonyLib;
using InariOnline.Core.Rules;
using UnityEngine;

namespace InariOnline.Game.Patches
{
    internal static class MarkHookLogic
    {
        private static float _lastDenyLogTime = -10f;
        private static float _lastWarnLogTime = -10f;
        private static string _lastDenyKey = string.Empty;

        public static int? CaptureWeakPoint<T>(ShurikenComponent<T> shuriken) where T : WeaktableCharacterInGameEntity
        {
            if (!CoopRuntime.AuthoritativeMarkRules || shuriken == null) return null;
            try
            {
                var target = shuriken.Owner;
                var weakPoint = target != null ? target.EnemyWeakPointComponent : null;
                return weakPoint != null ? weakPoint.WeakPoint : (int?)null;
            }
            catch (Exception ex)
            {
                WarnThrottled("[Marks] 读取记号层数失败：" + ex.Message);
                return null;
            }
        }

        public static void TrackMark<T>(ShurikenComponent<T> shuriken, int? weakPointBefore) where T : WeaktableCharacterInGameEntity
        {
            if (!CoopRuntime.AuthoritativeMarkRules || shuriken == null || !weakPointBefore.HasValue) return;
            try { AfterMarkAttempt(shuriken.Owner, shuriken.ShurikenObject, weakPointBefore.Value); }
            catch (Exception ex) { WarnThrottled("[Marks] 记录记号失败：" + ex.Message); }
        }

        /// <summary>RequestShuriken 之后：若目标身上的 WeakPoint 层数增加了，就把这次新增的记号归属到苦无的投掷者。</summary>
        private static void AfterMarkAttempt(WeaktableCharacterInGameEntity target, ShurikenObject shuriken, int weakPointBefore)
        {
            var weakPoint = target != null ? target.EnemyWeakPointComponent : null;
            if (weakPoint == null) return;
            int after = weakPoint.WeakPoint;
            if (after <= weakPointBefore) return; // 被 Buff 拦截、已满 3 层、或目标已死亡重置

            var thrower = shuriken != null ? shuriken.PlayerInGameEntity : null;
            PlayerId pid;
            if (thrower != null && CoopRuntime.Players.TryResolve(thrower, out pid))
            {
                // 已登记玩家（房主或客人克隆体）
            }
            else if (thrower == null || thrower == CoopRuntime.Players.HostEntity)
            {
                // 房主自己的苦无（或尚未登记但可确定为本地主角）
                pid = PlayerId.Host;
            }
            else
            {
                WarnThrottled($"[Marks] 未登记的玩家实体打出了记号，已忽略归属（实体 {thrower.GetInstanceID()}）。");
                return;
            }

            uint targetId = CoopRuntime.EntityIds.GetId(target);
            int marksInGame = after;
            if (!CoopRuntime.Marks.TryAddMark(targetId, pid))
            {
                // 游戏内 WeakPoint 与归属表不同步（例如外部脚本直接改了层数）：以游戏当前层数为准重建
                WarnThrottled($"[Marks] 归属表已满但游戏内记号层数变为 {marksInGame}，重建归属表 target={targetId}。");
                CoopRuntime.Marks.RemoveTarget(targetId);
                for (int i = 0; i < Mathf.Min(marksInGame, MarkOwnershipTracker.MaxMarksPerTarget); i++)
                    CoopRuntime.Marks.TryAddMark(targetId, pid);
                return;
            }

            CoopLog.I($"[Marks] target={targetId} +1 mark by {pid} -> {CoopRuntime.Marks.Count(targetId)}/{MarkOwnershipTracker.MaxMarksPerTarget} " +
                      $"[{string.Join(",", CoopRuntime.Marks.GetOwners(targetId))}]");
        }

        public static void ResetFor(WeakPointComponent component)
        {
            if (!CoopRuntime.InSession || component == null) return;
            var owner = component.Owner;
            if (owner != null && CoopRuntime.EntityIds.TryGetId(owner, out var id))
            {
                CoopRuntime.Marks.Reset(id);
            }
        }

        public static void WarnThrottled(string message)
        {
            if (Time.unscaledTime - _lastWarnLogTime < 1f) return;
            _lastWarnLogTime = Time.unscaledTime;
            CoopLog.W(message);
        }

        public static void DenyThrottled(string key, string message)
        {
            if (key == _lastDenyKey && Time.unscaledTime - _lastDenyLogTime < 0.5f) return;
            _lastDenyKey = key;
            _lastDenyLogTime = Time.unscaledTime;
            CoopLog.I(message);
        }
    }

    /// <summary>敌人：客人瞬移到扎在敌人身上的己方苦无时，原生逻辑调用 RequestShuriken 加 1 层 WeakPoint；在此记录投掷者。</summary>
    [HarmonyPatch]
    internal static class Patch_EnemyShuriken_RequestShuriken
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(EnemyShurikenComponent),
            nameof(EnemyShurikenComponent.RequestShuriken), false, typeof(ShurikenComponent.ShurikenInfo));

        private static void Prefix(EnemyShurikenComponent __instance, out int? __state) =>
            __state = MarkHookLogic.CaptureWeakPoint(__instance);

        private static void Postfix(EnemyShurikenComponent __instance, int? __state) =>
            MarkHookLogic.TrackMark(__instance, __state);
    }

    /// <summary>Boss：与敌人相同。</summary>
    [HarmonyPatch]
    internal static class Patch_BossShuriken_RequestShuriken
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(BossShurikenComponent),
            nameof(BossShurikenComponent.RequestShuriken), false, typeof(ShurikenComponent.ShurikenInfo));

        private static void Prefix(BossShurikenComponent __instance, out int? __state) =>
            __state = MarkHookLogic.CaptureWeakPoint(__instance);

        private static void Postfix(BossShurikenComponent __instance, int? __state) =>
            MarkHookLogic.TrackMark(__instance, __state);
    }

    /// <summary>记号因超时/阶段结束被游戏重置时，清空归属表。</summary>
    [HarmonyPatch]
    internal static class Patch_EnemyWeakPoint_Reset
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(EnemyWeakPointComponent),
            nameof(EnemyWeakPointComponent.ResetWeakPoint), false, typeof(void));

        private static void Postfix(EnemyWeakPointComponent __instance)
        {
            try { MarkHookLogic.ResetFor(__instance); }
            catch (Exception ex) { MarkHookLogic.WarnThrottled("[Marks] 重置记号失败：" + ex.Message); }
        }
    }

    /// <summary>
    /// 引爆资格（房主权威）：目标身上有记号时，只有在该目标身上拥有至少 1 个记号的玩家才能引爆；
    /// 引爆成功后清空该目标的全部记号归属。没有记号记录时保持原版行为（例如单机或非玩家来源）。
    /// </summary>
    [HarmonyPatch]
    internal static class Patch_DamageReaction_TriggerWeakPointExplosion
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(DamageReactionModule),
            nameof(DamageReactionModule.TriggerWeakPointExplosion), true, typeof(void), typeof(IDamageReactionHost),
            typeof(IReadOnlyDictionary<int, WeakPointExplosionEntry>), typeof(DamageSender));

        private static bool Prefix(IDamageReactionHost __0, IReadOnlyDictionary<int, WeakPointExplosionEntry> __1, DamageSender __2)
        {
            if (!CoopRuntime.AuthoritativeMarkRules || __0 == null || __1 == null || __2 == null) return true;
            try { return CanDetonate(__0, __2); }
            catch (Exception ex)
            {
                MarkHookLogic.WarnThrottled("[Marks] 引爆判定失败：" + ex.Message);
                return true;
            }
        }

        private static bool CanDetonate(IDamageReactionHost host, DamageSender sender)
        {
            var target = host as InGameEntity;
            if (target == null) return true;
            uint targetId = CoopRuntime.EntityIds.GetId(target);
            if (CoopRuntime.Marks.Count(targetId) == 0) return true; // 没有归属记录：不额外限制

            var attackerEntity = sender.Source as PlayerInGameEntity;
            PlayerId attacker = default;
            bool resolved = false;
            if (attackerEntity != null)
            {
                resolved = CoopRuntime.Players.TryResolve(attackerEntity, out attacker);
                if (!resolved && attackerEntity == CoopRuntime.Players.HostEntity)
                {
                    attacker = PlayerId.Host;
                    resolved = true;
                }
            }

            if (!resolved)
            {
                MarkHookLogic.DenyThrottled("unknown:" + targetId,
                    $"[Marks] 拒绝引爆 target={targetId}：攻击者不是已登记的玩家（来源未知），保留 {CoopRuntime.Marks.Count(targetId)} 个记号。");
                return false;
            }

            var result = CoopRuntime.Marks.TryDetonate(targetId, attacker);
            if (!result.Success)
            {
                MarkHookLogic.DenyThrottled(attacker + ":" + targetId,
                    $"[Marks] 拒绝 {attacker} 引爆 target={targetId}：该玩家没有在此目标上打过记号（当前归属 {string.Join(",", CoopRuntime.Marks.GetOwners(targetId))}）。");
                return false;
            }

            CoopLog.I($"[Marks] {attacker} 引爆 target={targetId}，消耗 {result.MarkOwners.Count} 个记号（归属 {string.Join(",", result.MarkOwners)}）。");
            return true;
        }
    }
}
