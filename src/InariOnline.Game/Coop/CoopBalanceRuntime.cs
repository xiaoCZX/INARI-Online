using System;
using System.Runtime.CompilerServices;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    /// <summary>
    /// 联机平衡（可选，默认关）：房主设置怪物血量/韧性条增幅，按房间规则应用到本地世界的敌人与 BOSS。
    /// 记录每只怪物的原始基础属性，重复调用（初始化、规则更新、场景内刷新）不会叠加放大；关闭/恢复时还原原始值。
    /// </summary>
    public static class CoopBalanceRuntime
    {
        private sealed class Origin
        {
            public float BaseHp;
            public float BaseDef;
            public bool Captured;
        }

        private static readonly ConditionalWeakTable<WeaktableCharacterInGameEntity, Origin> _origins =
            new ConditionalWeakTable<WeaktableCharacterInGameEntity, Origin>();

        /// <summary>Initialize 后调用：重新记录该实体刚由 Profile 写入的原始基础值，再应用联机平衡。</summary>
        public static void OnEntityInitialized(WeaktableCharacterInGameEntity entity, string kind)
        {
            if (entity == null) return;
            try
            {
                var orig = _origins.GetValue(entity, _ => new Origin());
                orig.BaseHp = entity.StatComponent.GetBaseStat(StatType.MaxHealth);
                orig.BaseDef = entity.StatComponent.GetBaseStat(StatType.MaxDefense);
                orig.Captured = true;
                Apply(entity, orig, kind, true);
            }
            catch (Exception ex) { CoopLog.W("[Balance] 初始化应用异常：" + ex.Message); }
        }

        public static void ApplyIfNeeded(WeaktableCharacterInGameEntity entity, string kind)
        {
            if (entity == null) return;
            try
            {
                var orig = _origins.GetValue(entity, _ => new Origin());
                if (!orig.Captured)
                {
                    orig.BaseHp = entity.StatComponent.GetBaseStat(StatType.MaxHealth);
                    orig.BaseDef = entity.StatComponent.GetBaseStat(StatType.MaxDefense);
                    orig.Captured = true;
                }
                Apply(entity, orig, kind, false);
            }
            catch (Exception ex) { CoopLog.W("[Balance] 应用异常：" + ex.Message); }
        }

        private static void Apply(WeaktableCharacterInGameEntity entity, Origin orig, string kind, bool fromInitialize)
        {
            var rules = CoopRuntime.Rules;
            bool enabled = CoopRuntime.InSession && rules != null && rules.BalanceEnabled;
            int players = Math.Max(1, CoopRuntime.PlayerCount);
            CoopBalanceOptions opts = enabled ? rules.ToBalance() : null;
            float targetHp = enabled ? opts.ApplyHealth(orig.BaseHp, players) : orig.BaseHp;
            float targetDef = enabled ? opts.ApplyPoise(orig.BaseDef, players) : orig.BaseDef;
            float curHp = entity.StatComponent.GetBaseStat(StatType.MaxHealth);
            float curDef = entity.StatComponent.GetBaseStat(StatType.MaxDefense);
            if (Math.Abs(curHp - targetHp) < 0.001f && Math.Abs(curDef - targetDef) < 0.001f) return;
            entity.StatComponent.SetBaseStat(StatType.MaxHealth, targetHp);
            entity.StatComponent.SetBaseStat(StatType.MaxDefense, targetDef);
            try { entity.DefenceComponent.SetMaxDefence(targetDef); } catch (Exception) { }
            try
            {
                if (fromInitialize || entity.Health <= 0f || entity.Health > targetHp) entity.Health = targetHp;
                else if (targetHp > curHp && entity.Health >= curHp - 0.01f) entity.Health = targetHp;
                if (entity.IsDead && entity.Health > 0f) entity.IsDead = false;
                try { entity.OnHealthChanged?.Invoke(entity.Health); entity.OnHealthRatioChanged?.Invoke(entity.Health); } catch (Exception) { }
                if (entity is EnemyInGameEntity enemy)
                {
                    try { enemy.RunTimeData.NotifyMaxHpChanged(); enemy.RunTimeData.NotifyHpChanged(); } catch (Exception) { }
                }
            }
            catch (Exception) { }
            if (enabled)
                CoopLog.I($"[Balance] {kind} 应用联机平衡（{players} 人）：血量 {orig.BaseHp:0.#} -> {targetHp:0.#}，韧性 {orig.BaseDef:0.#} -> {targetDef:0.#}");
            else
                CoopLog.I($"[Balance] {kind} 恢复原始属性：血量 {targetHp:0.#}，韧性 {targetDef:0.#}");
        }

        /// <summary>会话开始/规则更新时，把当前已存在于场景中的敌人与 BOSS 也应用一遍（房主已在关卡中时它们可能早于规则初始化）。</summary>
        public static void RefreshAllInScene()
        {
            try
            {
                var enemies = UnityEngine.Object.FindObjectsByType<EnemyInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < enemies.Length; i++) ApplyIfNeeded(enemies[i], "敌人");
                var bosses = UnityEngine.Object.FindObjectsByType<BossInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < bosses.Length; i++) ApplyIfNeeded(bosses[i], "BOSS");
            }
            catch (Exception ex) { CoopLog.W("[Balance] 场景刷新异常：" + ex.Message); }
        }
    }
}
