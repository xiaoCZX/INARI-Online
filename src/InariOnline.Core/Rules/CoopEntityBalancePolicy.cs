using System;
using System.Collections.Generic;
using InariOnline.Core.Protocol;

namespace InariOnline.Core.Rules
{
    /// <summary>实体同步与联机平衡使用的纯逻辑策略。Unity 层只负责把游戏对象映射到这些值。</summary>
    public readonly struct EntitySelectionCandidate
    {
        public uint EntityId { get; }
        public ushort Archetype { get; }
        public int EstimatedBytes { get; }
        public bool IsBoss { get; }
        public bool IsHazardWarning { get; }

        public EntitySelectionCandidate(uint entityId, ushort archetype, int estimatedBytes, bool isBoss, bool isHazardWarning = false)
        {
            EntityId = entityId;
            Archetype = archetype;
            EstimatedBytes = estimatedBytes;
            IsBoss = isBoss;
            IsHazardWarning = isHazardWarning;
        }
    }

    public static class CoopEntityBalancePolicy
    {
        public static bool SameScene(uint localSceneHash, uint snapshotSceneHash)
        {
            return localSceneHash != 0u && snapshotSceneHash != 0u && localSceneHash == snapshotSceneHash;
        }

        /// <summary>返回要放入快照的候选索引。BOSS 先选，同类保持采集顺序，预算不足时跳过当前实体继续寻找后续关键实体。</summary>
        public static int[] SelectEntityIndices(IList<EntitySelectionCandidate> candidates, int maxEntities, int maxBytes)
        {
            if (candidates == null || candidates.Count == 0 || maxEntities <= 0 || maxBytes < 0) return Array.Empty<int>();

            var selected = new List<int>(Math.Min(maxEntities, candidates.Count));
            int used = 0;
            SelectPass(candidates, 0, maxEntities, maxBytes, selected, ref used);
            SelectPass(candidates, 1, maxEntities, maxBytes, selected, ref used);
            SelectPass(candidates, 2, maxEntities, maxBytes, selected, ref used);
            return selected.ToArray();
        }

        private static void SelectPass(IList<EntitySelectionCandidate> candidates, int pass, int maxEntities, int maxBytes, List<int> selected, ref int used)
        {
            for (int i = 0; i < candidates.Count && selected.Count < maxEntities; i++)
            {
                var candidate = candidates[i];
                bool matches = pass == 0 ? candidate.IsBoss && !candidate.IsHazardWarning :
                    pass == 1 ? candidate.IsHazardWarning : !candidate.IsBoss && !candidate.IsHazardWarning;
                if (!matches || selected.Contains(i)) continue;
                int size = Math.Max(0, candidate.EstimatedBytes);
                if (size > maxBytes - used) continue;
                selected.Add(i);
                used += size;
            }
        }

        public static int AuthoritativePlayerCount(int presentGuestCount)
        {
            return Math.Max(1, presentGuestCount + 1);
        }

        /// <summary>快照玩家表始终包含房主及所有已确认在档的客人。没有可用姿态时使用 Flags=0 的记录。</summary>
        public static void CollectPlayerRoster(List<PlayerSnapshot> dst, HashSet<byte> guestsInSave,
            Func<byte, PlayerSnapshot> capturePose)
        {
            AddPlayer(0);
            foreach (byte id in guestsInSave) AddPlayer(id);

            void AddPlayer(byte id)
            {
                var pose = capturePose(id);
                pose.PlayerId = id;
                dst.Add(pose);
            }
        }

        public static bool ShouldDespawn(bool collectionComplete, bool observedThisCollection)
        {
            return collectionComplete && !observedThisCollection;
        }

        public static bool MatchesEntityIdentity(ushort expectedArchetype, ushort actualArchetype,
            uint expectedPrototypeId, uint actualPrototypeId, float distanceSquared, float maxDistanceSquared)
        {
            if (expectedArchetype != actualArchetype) return false;
            if (expectedPrototypeId != 0u && actualPrototypeId != expectedPrototypeId) return false;
            return distanceSquared >= 0f && distanceSquared <= maxDistanceSquared;
        }

        /// <summary>按当前血量比例调整存活实体。死亡或零血量实体始终保持零血量。</summary>
        public static float AdjustCurrentHealth(float currentHealth, float currentMaxHealth, float targetMaxHealth, bool isDead)
        {
            if (isDead || currentHealth <= 0f || targetMaxHealth <= 0f) return 0f;
            if (currentMaxHealth <= 0f) return Math.Min(currentHealth, targetMaxHealth);
            float ratio = currentHealth / currentMaxHealth;
            if (ratio < 0f) ratio = 0f;
            if (ratio > 1f) ratio = 1f;
            return Math.Min(targetMaxHealth, targetMaxHealth * ratio);
        }

        public static float RestoreCurrentHealth(float currentHealth, float currentMaxHealth, float originalMaxHealth, bool isDead)
        {
            return AdjustCurrentHealth(currentHealth, currentMaxHealth, originalMaxHealth, isDead);
        }
    }
}
