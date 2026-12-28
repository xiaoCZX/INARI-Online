using System;
using System.Collections.Generic;

namespace InariOnline.Core.Rules
{
    public sealed class KunaiRecord
    {
        public uint KunaiId { get; internal set; }
        public PlayerId Owner { get; internal set; }
        /// <summary>扎在敌人/目标身上的目标编号；0 表示扎在场景（墙/地面）。</summary>
        public uint StuckTargetId { get; internal set; }
        public bool IsStuckInTarget => StuckTargetId != 0;
    }

    /// <summary>
    /// 苦无归属表：苦无只能由投掷者本人瞬移过去（A 扔的苦无 B 不能瞬移）。
    /// 客人侧显示他人苦无时也按 Owner 区分外观/标记，且不进入自己的可选苦无列表。
    /// </summary>
    public sealed class KunaiRegistry
    {
        private readonly Dictionary<uint, KunaiRecord> _kunai = new Dictionary<uint, KunaiRecord>();
        private readonly List<KunaiRecord> _scratch = new List<KunaiRecord>();

        public KunaiRecord Register(uint kunaiId, PlayerId owner)
        {
            if (_kunai.ContainsKey(kunaiId))
                throw new InvalidOperationException($"Kunai {kunaiId} already registered");
            var record = new KunaiRecord { KunaiId = kunaiId, Owner = owner };
            _kunai[kunaiId] = record;
            return record;
        }

        public bool Remove(uint kunaiId) => _kunai.Remove(kunaiId);

        public bool TryGet(uint kunaiId, out KunaiRecord record) => _kunai.TryGetValue(kunaiId, out record);

        public void SetStuckTarget(uint kunaiId, uint stuckTargetId)
        {
            if (_kunai.TryGetValue(kunaiId, out var record)) record.StuckTargetId = stuckTargetId;
        }

        public bool CanTeleport(PlayerId player, uint kunaiId) =>
            _kunai.TryGetValue(kunaiId, out var record) && record.Owner == player;

        /// <summary>返回该玩家自己扔出的所有苦无（客人侧瞬移候选/高亮用）。</summary>
        public IReadOnlyList<KunaiRecord> GetOwned(PlayerId owner)
        {
            _scratch.Clear();
            foreach (var r in _kunai.Values)
                if (r.Owner == owner) _scratch.Add(r);
            return _scratch;
        }

        /// <summary>
        /// 瞬移到扎在目标身上的己方苦无时调用：只有投掷者本人能触发，并会在目标身上打一个归属为该玩家的记号。
        /// 返回 false 表示不是自己的苦无或记号已满。
        /// </summary>
        public bool TryMarkOnTeleport(PlayerId player, uint kunaiId, MarkOwnershipTracker marks)
        {
            if (!_kunai.TryGetValue(kunaiId, out var record)) return false;
            if (record.Owner != player) return false;
            if (!record.IsStuckInTarget) return false;
            return marks.TryAddMark(record.StuckTargetId, player);
        }

        public void Clear() => _kunai.Clear();
    }
}
