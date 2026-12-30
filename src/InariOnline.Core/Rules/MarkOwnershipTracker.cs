using System;
using System.Collections.Generic;

namespace InariOnline.Core.Rules
{
    public readonly struct MarkOwner : IEquatable<MarkOwner>
    {
        public readonly PlayerId Player;
        public readonly uint Connection;

        public MarkOwner(PlayerId player, uint connection)
        {
            Player = player;
            Connection = connection;
        }

        public bool Equals(MarkOwner other) => Player == other.Player && Connection == other.Connection;
        public override bool Equals(object obj) => obj is MarkOwner other && Equals(other);
        public override int GetHashCode() => Player.GetHashCode() ^ Connection.GetHashCode();
    }

    public sealed class MarkDetonation
    {
        internal readonly uint Target;
        internal readonly object Generation;
        internal readonly MarkOwner Attacker;
        internal readonly int Count;

        internal MarkDetonation(uint target, object generation, MarkOwner attacker, int count)
        {
            Target = target;
            Generation = generation;
            Attacker = attacker;
            Count = count;
        }
    }

    public sealed class DetonationResult
    {
        public bool Success { get; }
        public IReadOnlyList<PlayerId> MarkOwners { get; }
        public bool WasRejectedBecauseNoOwnMark { get; }

        public DetonationResult(bool success, IReadOnlyList<PlayerId> owners, bool rejectedNoOwnMark)
        {
            Success = success;
            MarkOwners = owners;
            WasRejectedBecauseNoOwnMark = rejectedNoOwnMark;
        }
    }

    /// <summary>
    /// 敌人身上的“记号”所有权表（对应游戏 WeakPoint 1~3 层）：
    /// - 上限 3 个，全队共享；每个记号记录打上它的玩家。
    /// - 只要某玩家在该敌人身上拥有至少 1 个记号，该玩家就可以引爆该敌人身上的全部记号（清空全部）。
    /// - 在该敌人身上没有任何记号的玩家不能引爆。
    /// 例：A 打 2 个、B 打 1 个 → A、B 均可引爆这 3 个，C 不可以。
    /// 记号因超时/敌人死亡被游戏重置时调用 Reset/RemoveTarget 清空归属。
    /// </summary>
    public sealed class MarkOwnershipTracker
    {
        public const int MaxMarksPerTarget = 3;

        private readonly Dictionary<uint, List<MarkOwner?>> _marks = new Dictionary<uint, List<MarkOwner?>>();

        /// <summary>给目标增加一个记号并记录归属；已有 3 个时返回 false（不顶替、不改归属）。</summary>
        public bool TryAddMark(uint targetId, PlayerId owner) => TryAddMark(targetId, new MarkOwner(owner, 0));

        public bool TryAddMark(uint targetId, MarkOwner? owner)
        {
            if (!_marks.TryGetValue(targetId, out var owners))
            {
                owners = new List<MarkOwner?>(MaxMarksPerTarget);
                _marks[targetId] = owners;
            }
            if (owners.Count >= MaxMarksPerTarget) return false;
            owners.Add(owner);
            return true;
        }

        public int Count(uint targetId) => _marks.TryGetValue(targetId, out var owners) ? owners.Count : 0;

        public IReadOnlyList<PlayerId> GetOwners(uint targetId)
        {
            if (!_marks.TryGetValue(targetId, out var owners)) return Array.Empty<PlayerId>();
            return KnownPlayers(owners);
        }

        public IReadOnlyList<PlayerId> GetAllOwners()
        {
            var all = new List<PlayerId>();
            foreach (var owners in _marks.Values)
                foreach (var owner in owners)
                    if (owner.HasValue) all.Add(owner.Value.Player);
            return all;
        }

        private static List<PlayerId> KnownPlayers(List<MarkOwner?> owners)
        {
            var players = new List<PlayerId>(owners.Count);
            foreach (var owner in owners)
                if (owner.HasValue) players.Add(owner.Value.Player);
            return players;
        }

        /// <summary>该玩家是否在目标身上拥有至少一个记号。</summary>
        public bool HasOwnMark(uint targetId, PlayerId player) => HasOwnMark(targetId, new MarkOwner(player, 0));

        public bool HasOwnMark(uint targetId, MarkOwner player) =>
            _marks.TryGetValue(targetId, out var owners) && owners.Contains(player);

        public bool CanDetonate(uint targetId, PlayerId byPlayer) => Count(targetId) > 0 && HasOwnMark(targetId, byPlayer);

        /// <summary>尝试引爆：成功则清空该目标身上的全部记号（全队共享），并返回原归属列表。</summary>
        public DetonationResult TryDetonate(uint targetId, PlayerId byPlayer)
        {
            if (!TryPrepareDetonation(targetId, new MarkOwner(byPlayer, 0), out var attempt))
                return new DetonationResult(false, Array.Empty<PlayerId>(), Count(targetId) > 0);
            return CommitDetonation(attempt, nativeSucceeded: true);
        }

        public bool TryPrepareDetonation(uint targetId, MarkOwner attacker, out MarkDetonation attempt)
        {
            attempt = null;
            if (!_marks.TryGetValue(targetId, out var owners) || !owners.Contains(attacker)) return false;
            attempt = new MarkDetonation(targetId, owners, attacker, owners.Count);
            return true;
        }

        public DetonationResult CommitDetonation(MarkDetonation attempt, bool nativeSucceeded)
        {
            if (!nativeSucceeded || attempt == null || !_marks.TryGetValue(attempt.Target, out var owners) ||
                !ReferenceEquals(attempt.Generation, owners) || owners.Count != attempt.Count || !owners.Contains(attempt.Attacker))
                return new DetonationResult(false, Array.Empty<PlayerId>(), false);
            _marks.Remove(attempt.Target);
            return new DetonationResult(true, KnownPlayers(owners), false);
        }

        // Keep native layers aligned with the shared cap while removing the departed connection's eligibility.
        public void InvalidateOwner(MarkOwner owner)
        {
            foreach (var owners in _marks.Values)
                for (int i = 0; i < owners.Count; i++)
                    if (owners[i].HasValue && owners[i].Value.Equals(owner)) owners[i] = null;
        }

        /// <summary>目标身上的记号被游戏重置（超时/阶段结束）：清空归属。</summary>
        public void Reset(uint targetId) => _marks.Remove(targetId);

        /// <summary>目标死亡/销毁：清空归属。</summary>
        public void RemoveTarget(uint targetId) => _marks.Remove(targetId);

        public void Clear() => _marks.Clear();

        /// <summary>玩家离开会话：其打出的记号仍保留归属（引爆资格仍属于该玩家），如需回收调用 RemovePlayerMarks。</summary>
        public void RemovePlayerMarks(PlayerId player)
        {
            List<uint> emptyTargets = null;
            foreach (var kv in _marks)
            {
                kv.Value.RemoveAll(p => p.HasValue && p.Value.Player == player);
                if (kv.Value.Count == 0)
                {
                    (emptyTargets ?? (emptyTargets = new List<uint>())).Add(kv.Key);
                }
            }
            if (emptyTargets != null)
                foreach (var id in emptyTargets) _marks.Remove(id);
        }
    }
}
