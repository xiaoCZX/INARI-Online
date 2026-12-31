using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    /// <summary>联机平衡记录每只实体的原始属性，人数变化时重新计算，关闭或离房时恢复。</summary>
    public static class CoopBalanceRuntime
    {
        private sealed class Origin
        {
            public float BaseHp;
            public float BaseDef;
            public bool Captured;
        }

        private static ConditionalWeakTable<WeaktableCharacterInGameEntity, Origin> _origins =
            new ConditionalWeakTable<WeaktableCharacterInGameEntity, Origin>();
        private static readonly HashSet<WeaktableCharacterInGameEntity> _tracked = new HashSet<WeaktableCharacterInGameEntity>();

        internal static void SetPlayerCount(int count)
        {
            if (CoopRuntime.PlayerCount == count) return;
            CoopRuntime.PlayerCount = count;
            if (CoopRuntime.InSession) RefreshAllInScene();
        }

        public static void OnEntityInitialized(WeaktableCharacterInGameEntity entity, string kind)
        {
            if (entity == null) return;
            try
            {
                if (!IsInActiveGameplayScene(entity)) return;
                var origin = GetOrigin(entity);
                Apply(entity, origin, kind);
            }
            catch (Exception ex)
            {
                CoopLog.W("[Balance] 初始化应用异常：" + ex.Message);
            }
        }

        public static void ApplyIfNeeded(WeaktableCharacterInGameEntity entity, string kind)
        {
            if (entity == null) return;
            try
            {
                if (!IsInActiveGameplayScene(entity)) return;
                var origin = GetOrigin(entity);
                Apply(entity, origin, kind);
            }
            catch (Exception ex)
            {
                CoopLog.W("[Balance] 应用异常：" + ex.Message);
            }
        }

        private static Origin GetOrigin(WeaktableCharacterInGameEntity entity)
        {
            var origin = _origins.GetValue(entity, _ => new Origin());
            if (!origin.Captured)
            {
                origin.BaseHp = entity.StatComponent.GetBaseStat(StatType.MaxHealth);
                origin.BaseDef = entity.StatComponent.GetBaseStat(StatType.MaxDefense);
                origin.Captured = true;
            }
            _tracked.Add(entity);
            return origin;
        }

        private static void Apply(WeaktableCharacterInGameEntity entity, Origin origin, string kind)
        {
            var rules = CoopRuntime.Rules;
            bool enabled = CoopRuntime.InSession && rules != null && rules.BalanceEnabled;
            int players = Math.Max(1, CoopRuntime.PlayerCount);
            CoopBalanceOptions options = enabled ? rules.ToBalance() : null;
            float targetHp = enabled ? options.ApplyHealth(origin.BaseHp, players) : origin.BaseHp;
            float targetDef = enabled ? options.ApplyPoise(origin.BaseDef, players) : origin.BaseDef;
            float currentMaxHp = entity.StatComponent.GetBaseStat(StatType.MaxHealth);
            float currentDef = entity.StatComponent.GetBaseStat(StatType.MaxDefense);
            float currentHealth = entity.Health;
            bool dead = entity.IsDead || currentHealth <= 0f;
            bool statsChanged = Math.Abs(currentMaxHp - targetHp) >= 0.001f || Math.Abs(currentDef - targetDef) >= 0.001f;
            if (!statsChanged && (!dead || entity.Health <= 0f)) return;

            entity.StatComponent.SetBaseStat(StatType.MaxHealth, targetHp);
            entity.StatComponent.SetBaseStat(StatType.MaxDefense, targetDef);
            try { entity.DefenceComponent.SetMaxDefence(targetDef); } catch (Exception) { }

            try
            {
                if (dead)
                {
                    // 死亡状态由游戏逻辑保留，平衡刷新不能把尸体变成存活实体。

                    entity.Health = 0f;
                    entity.IsDead = true;
                }
                else
                {
                    entity.Health = CoopEntityBalancePolicy.AdjustCurrentHealth(currentHealth, currentMaxHp, targetHp, false);
                }
                NotifyHealth(entity);
            }
            catch (Exception) { }

            if (enabled)
                CoopLog.I($"[Balance] {kind} 应用联机平衡（{players} 人）：血量 {origin.BaseHp:0.#} -> {targetHp:0.#}，韧性 {origin.BaseDef:0.#} -> {targetDef:0.#}");
            else
                CoopLog.I($"[Balance] {kind} 恢复原始属性：血量 {targetHp:0.#}，韧性 {targetDef:0.#}");
        }

        private static void NotifyHealth(WeaktableCharacterInGameEntity entity)
        {
            try { entity.OnHealthChanged?.Invoke(entity.Health); entity.OnHealthRatioChanged?.Invoke(entity.Health); } catch (Exception) { }
            if (entity is EnemyInGameEntity enemy)
            {
                try { enemy.RunTimeData.NotifyMaxHpChanged(); enemy.RunTimeData.NotifyHpChanged(); } catch (Exception) { }
            }
        }

        private static bool IsInActiveGameplayScene(WeaktableCharacterInGameEntity entity)
        {
            return AvatarStateUtil.TryGetActiveGameplayScene(Singleton<GameManager>.Instance, out var root) &&
                   EntitySyncRuntime.IsInScene(entity, root.gameObject.scene);
        }

        /// <summary>恢复一只实体的原始最大生命、韧性和死亡状态比例。</summary>
        public static void RestoreEntity(WeaktableCharacterInGameEntity entity)
        {
            if (entity == null || !_origins.TryGetValue(entity, out var origin) || !origin.Captured) return;
            try
            {
                float currentMaxHp = entity.StatComponent.GetBaseStat(StatType.MaxHealth);
                float currentHealth = entity.Health;
                bool dead = entity.IsDead || currentHealth <= 0f;
                entity.StatComponent.SetBaseStat(StatType.MaxHealth, origin.BaseHp);
                entity.StatComponent.SetBaseStat(StatType.MaxDefense, origin.BaseDef);
                try { entity.DefenceComponent.SetMaxDefence(origin.BaseDef); } catch (Exception) { }
                if (dead)
                {

                    entity.Health = 0f;
                    entity.IsDead = true;
                }
                else
                {
                    entity.Health = CoopEntityBalancePolicy.RestoreCurrentHealth(currentHealth, currentMaxHp, origin.BaseHp, false);
                }
                NotifyHealth(entity);
            }
            catch (Exception ex)
            {
                CoopLog.W("[Balance] 恢复实体属性异常：" + ex.Message);
            }
        }

        /// <summary>离房、会话结束、回合切换时恢复所有已记录实体。</summary>
        public static void RestoreAll()
        {
            var entities = new List<WeaktableCharacterInGameEntity>(_tracked);
            for (int i = 0; i < entities.Count; i++)
            {
                var entity = entities[i];
                if (entity == null) _tracked.Remove(entity);
                else RestoreEntity(entity);
            }
            _tracked.Clear();
            _origins = new ConditionalWeakTable<WeaktableCharacterInGameEntity, Origin>();
        }

        public static void RefreshAllInScene()
        {
            try
            {
                if (!AvatarStateUtil.TryGetActiveGameplayScene(Singleton<GameManager>.Instance, out var root)) return;
                var scene = root.gameObject.scene;
                var enemies = UnityEngine.Object.FindObjectsByType<EnemyInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < enemies.Length; i++)
                    if (EntitySyncRuntime.IsInScene(enemies[i], scene)) ApplyIfNeeded(enemies[i], "敌人");
                var bosses = UnityEngine.Object.FindObjectsByType<BossInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < bosses.Length; i++)
                    if (EntitySyncRuntime.IsInScene(bosses[i], scene)) ApplyIfNeeded(bosses[i], "BOSS");
            }
            catch (Exception ex)
            {
                CoopLog.W("[Balance] 场景刷新异常：" + ex.Message);
            }
        }
    }
}
