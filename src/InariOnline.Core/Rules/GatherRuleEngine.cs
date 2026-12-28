using System;
using System.Collections.Generic;

namespace InariOnline.Core.Rules
{
    public enum GatherError
    {
        None = 0,
        NotEligible = 1,       // 召唤者不在 BOSS 战中（未触发 BOSS 战）
        AlreadyActive = 2,     // 同一时间只允许一个召集
        InBossFight = 3,       // 该玩家已在 BOSS 战中，不接收召集 / 无需前往
        InviteExpired = 4,
        InviteNotFound = 5,
        NoBossFight = 6,       // 当前没有进行中的 BOSS 战
        NoTarget = 7           // BOSS 战中没有人可作为传送目标
    }

    public sealed class GatherInvite
    {
        public byte InviteId;
        public PlayerId Summoner;
        public float StartedAtSeconds;
        public float ExpiresAtSeconds;
        public bool IsActiveAt(float now) => now < ExpiresAtSeconds;
        public float Remaining(float now) => Math.Max(0f, ExpiresAtSeconds - now);
    }

    public readonly struct GatherActionResult
    {
        public bool Success { get; }
        public GatherError Error { get; }
        public PlayerId TargetPlayer { get; }      // 接受/前往时：要传送到的玩家（召唤者或房主顺序选出的 BOSS 战内玩家）
        public byte InviteId { get; }
        public GatherActionResult(bool success, GatherError error, PlayerId target = default, byte inviteId = 0)
        {
            Success = success; Error = error; TargetPlayer = target; InviteId = inviteId;
        }
    }

    /// <summary>
    /// BOSS 战“召集 / 前往 BOSS 战”规则引擎（纯逻辑，房主权威执行）：
    /// - 触发或处于 BOSS 战中的玩家可发起召集；同一时间只允许一个召集，每次持续 15 秒；
    /// - 已处于 BOSS 战中的玩家不接收召集；其他玩家（含房主）可同意/拒绝，同意后传送到召集者位置；
    /// - BOSS 战触发后，未处于 BOSS 战中的玩家可“前往 BOSS 战”，传送目标按房间序号顺延：房主(0) &gt; 1 号客人 &gt; 2 号客人 &gt; 3 号客人（取第一个处于 BOSS 战中的玩家）。
    /// </summary>
    public sealed class GatherRuleEngine
    {
        public const float GatherDurationSeconds = 15f;
        private byte _nextInviteId = 1;

        public GatherInvite ActiveInvite { get; private set; }

        /// <summary>召唤者发起召集（eligible 由调用方按 BOSS 战状态判定）。</summary>
        public GatherActionResult TryStartGather(PlayerId summoner, float nowSeconds, bool eligible)
        {
            if (!eligible) return new GatherActionResult(false, GatherError.NotEligible);
            if (ActiveInvite != null && ActiveInvite.IsActiveAt(nowSeconds))
                return new GatherActionResult(false, GatherError.AlreadyActive, default, ActiveInvite.InviteId);
            byte id = _nextInviteId++;
            if (_nextInviteId == 0) _nextInviteId = 1;
            ActiveInvite = new GatherInvite
            {
                InviteId = id,
                Summoner = summoner,
                StartedAtSeconds = nowSeconds,
                ExpiresAtSeconds = nowSeconds + GatherDurationSeconds
            };
            return new GatherActionResult(true, GatherError.None, summoner, id);
        }

        /// <summary>该玩家是否会收到当前召集（不是召唤者本人，且不处于 BOSS 战中）。</summary>
        public bool IsInviteRecipient(PlayerId player, bool playerInBossFight, float nowSeconds)
        {
            return ActiveInvite != null && ActiveInvite.IsActiveAt(nowSeconds) && player != ActiveInvite.Summoner && !playerInBossFight;
        }

        /// <summary>响应召集：同意时返回要传送到的召唤者；已处于 BOSS 战中的玩家不能接受。</summary>
        public GatherActionResult TryRespond(PlayerId player, byte inviteId, bool accept, float nowSeconds, bool playerInBossFight)
        {
            if (ActiveInvite == null || ActiveInvite.InviteId != inviteId) return new GatherActionResult(false, GatherError.InviteNotFound);
            if (!ActiveInvite.IsActiveAt(nowSeconds)) return new GatherActionResult(false, GatherError.InviteExpired, default, inviteId);
            if (player == ActiveInvite.Summoner) return new GatherActionResult(false, GatherError.NotEligible, default, inviteId);
            if (playerInBossFight) return new GatherActionResult(false, GatherError.InBossFight, default, inviteId);
            if (!accept) return new GatherActionResult(true, GatherError.None, default, inviteId);
            return new GatherActionResult(true, GatherError.None, ActiveInvite.Summoner, inviteId);
        }

        public bool TryDecline(PlayerId player, byte inviteId, float nowSeconds)
        {
            return ActiveInvite != null && ActiveInvite.InviteId == inviteId && ActiveInvite.IsActiveAt(nowSeconds) && player != ActiveInvite.Summoner;
        }

        /// <summary>推进时间：召集到期时清除并返回 true（调用方据此通知客户端关闭提示）。</summary>
        public bool Tick(float nowSeconds, out GatherInvite expired)
        {
            expired = null;
            if (ActiveInvite == null) return false;
            if (ActiveInvite.IsActiveAt(nowSeconds)) return false;
            expired = ActiveInvite;
            ActiveInvite = null;
            return true;
        }

        public void Cancel() => ActiveInvite = null;

        /// <summary>按房间序号顺延：房主(0) → 1 号客人 → 2 号客人 → 3 号客人，取第一个处于 BOSS 战中的玩家。</summary>
        public static PlayerId? PickBossTarget(IEnumerable<PlayerId> playersInBossFight)
        {
            if (playersInBossFight == null) return null;
            bool[] present = new bool[4];
            foreach (var p in playersInBossFight)
                if (p.Value < 4) present[p.Value] = true;
            for (byte i = 0; i < 4; i++)
                if (present[i]) return new PlayerId(i);
            return null;
        }

        /// <summary>未处于 BOSS 战中的玩家主动“前往 BOSS 战”：返回要传送到的目标玩家。</summary>
        public GatherActionResult TryGoToBoss(PlayerId player, bool playerInBossFight, bool bossFightActive, IEnumerable<PlayerId> playersInBossFight)
        {
            if (!bossFightActive) return new GatherActionResult(false, GatherError.NoBossFight);
            if (playerInBossFight) return new GatherActionResult(false, GatherError.InBossFight);
            var target = PickBossTarget(playersInBossFight);
            if (!target.HasValue) return new GatherActionResult(false, GatherError.NoTarget);
            return new GatherActionResult(true, GatherError.None, target.Value);
        }
    }
}
