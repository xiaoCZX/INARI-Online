using System;
using System.Collections.Generic;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;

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
        NoTarget = 7,          // BOSS 战中没有人可作为传送目标
        AlreadyAnswered = 8
    }

    public enum GatherRecipientState
    {
        Pending, Accepted, Declined, Expired, Unavailable
    }

    public sealed class GatherInvite
    {
        private readonly Dictionary<PlayerId, GatherRecipientState> _recipients = new Dictionary<PlayerId, GatherRecipientState>();

        internal GatherInvite(uint inviteId, PlayerId summoner, float expiresAt)
        {
            InviteId = inviteId;
            Summoner = summoner;
            ExpiresAtSeconds = expiresAt;
        }

        public uint InviteId { get; }
        public PlayerId Summoner { get; }
        public float ExpiresAtSeconds { get; }
        public int RecipientCount => _recipients.Count;
        public bool IsActiveAt(float now) => now < ExpiresAtSeconds;
        public float Remaining(float now) => Math.Max(0f, ExpiresAtSeconds - now);
        public bool TryGetRecipient(PlayerId player, out GatherRecipientState state) => _recipients.TryGetValue(player, out state);

        internal bool RecordDelivery(PlayerId player) => _recipients.TryAdd(player, GatherRecipientState.Pending);

        internal void Resolve(PlayerId player, GatherRecipientState state)
        {
            if (TryGetRecipient(player, out var current) && current == GatherRecipientState.Pending)
                _recipients[player] = state;
        }

        internal void ResolvePending(GatherRecipientState state)
        {
            foreach (var player in new List<PlayerId>(_recipients.Keys)) Resolve(player, state);
        }

        internal bool HasPending => _recipients.ContainsValue(GatherRecipientState.Pending);
    }

    public readonly struct GatherActionResult
    {
        public bool Success { get; }
        public GatherError Error { get; }
        public PlayerId TargetPlayer { get; }      // 接受/前往时：要传送到的玩家（召唤者或房主顺序选出的 BOSS 战内玩家）
        public uint InviteId { get; }
        public GatherActionResult(bool success, GatherError error, PlayerId target = default, uint inviteId = 0)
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
        public const float PoseMaxAgeSeconds = 1.5f;
        private uint _nextInviteId;

        public GatherInvite ActiveInvite { get; private set; }

        /// <summary>召唤者发起召集（eligible 由调用方按 BOSS 战状态判定）。</summary>
        public GatherActionResult TryStartGather(PlayerId summoner, float nowSeconds, bool eligible)
        {
            if (!eligible || !ProtocolValidation.IsPlayerId(summoner.Value)) return new GatherActionResult(false, GatherError.NotEligible);
            Tick(nowSeconds, out _);
            if (ActiveInvite != null)
                return new GatherActionResult(false, GatherError.AlreadyActive, default, ActiveInvite.InviteId);
            if (++_nextInviteId == 0) ++_nextInviteId;
            uint id = _nextInviteId;
            ActiveInvite = new GatherInvite(id, summoner, nowSeconds + GatherDurationSeconds);
            return new GatherActionResult(true, GatherError.None, summoner, id);
        }

        public bool CanDeliver(PlayerId player, bool playerInBossFight, float nowSeconds)
        {
            return ActiveInvite != null && ActiveInvite.IsActiveAt(nowSeconds) && player != ActiveInvite.Summoner &&
                ProtocolValidation.IsPlayerId(player.Value) && !playerInBossFight && !ActiveInvite.TryGetRecipient(player, out _);
        }

        public bool RecordDelivery(PlayerId player, bool playerInBossFight, float nowSeconds) =>
            CanDeliver(player, playerInBossFight, nowSeconds) && ActiveInvite.RecordDelivery(player);

        public void FinishDelivery() => CloseIfAnswered();

        /// <summary>响应召集：同意时返回要传送到的召唤者；已处于 BOSS 战中的玩家不能接受。</summary>
        public GatherActionResult TryRespond(PlayerId player, uint inviteId, bool accept, float nowSeconds, bool playerInBossFight)
        {
            var invite = ActiveInvite;
            if (invite == null || invite.InviteId != inviteId) return new GatherActionResult(false, GatherError.InviteNotFound);
            if (!invite.IsActiveAt(nowSeconds)) return new GatherActionResult(false, GatherError.InviteExpired, default, inviteId);
            if (!invite.TryGetRecipient(player, out var state)) return new GatherActionResult(false, GatherError.NotEligible, default, inviteId);
            if (state != GatherRecipientState.Pending) return new GatherActionResult(false, GatherError.AlreadyAnswered, default, inviteId);

            bool alreadyInFight = accept && playerInBossFight;
            var finalState = alreadyInFight ? GatherRecipientState.Unavailable : accept ? GatherRecipientState.Accepted : GatherRecipientState.Declined;
            invite.Resolve(player, finalState);
            CloseIfAnswered();
            return new GatherActionResult(!alreadyInFight, alreadyInFight ? GatherError.InBossFight : GatherError.None,
                finalState == GatherRecipientState.Accepted ? invite.Summoner : default, inviteId);
        }

        public void RemovePlayer(PlayerId player)
        {
            if (ActiveInvite == null) return;
            if (ActiveInvite.Summoner == player) Cancel();
            else
            {
                ActiveInvite.Resolve(player, GatherRecipientState.Unavailable);
                CloseIfAnswered();
            }
        }

        public bool TryCancel(PlayerId summoner, uint inviteId)
        {
            var invite = ActiveInvite;
            if (invite == null || invite.InviteId != inviteId || invite.Summoner != summoner) return false;
            Cancel();
            return true;
        }

        private void CloseIfAnswered()
        {
            if (ActiveInvite?.HasPending == false) ActiveInvite = null;
        }

        /// <summary>推进时间：召集到期时清除并返回 true（调用方据此通知客户端关闭提示）。</summary>
        public bool Tick(float nowSeconds, out GatherInvite expired)
        {
            expired = null;
            if (ActiveInvite == null) return false;
            if (ActiveInvite.IsActiveAt(nowSeconds)) return false;
            expired = ActiveInvite;
            expired.ResolvePending(GatherRecipientState.Expired);
            ActiveInvite = null;
            return true;
        }

        public void Cancel()
        {
            ActiveInvite?.ResolvePending(GatherRecipientState.Unavailable);
            ActiveInvite = null;
        }

        public static bool IsEligibleBossPose(bool inSave, bool visible, AvatarStateMsg pose, float age) =>
            inSave && visible && IsUsablePose(pose, age) && (pose.Flags & AvatarStateMsg.FlagInBossFight) != 0;

        public static bool IsUsablePose(AvatarStateMsg pose, float age) =>
            age >= 0f && age <= PoseMaxAgeSeconds && pose != null && pose.Hp != 0 && !pose.PositionClamped &&
            (pose.Flags & (AvatarStateMsg.FlagVisible | AvatarStateMsg.FlagDead)) == AvatarStateMsg.FlagVisible &&
            ProtocolValidation.IsCheckpointPosition(pose.PosX, pose.PosY) && ProtocolValidation.IsSceneName(pose.SceneName) &&
            pose.SceneHash != 0 && pose.SceneHash == Crc32.ComputeUtf8(pose.SceneName);

        /// <summary>按房间序号顺延：房主(0) → 1 号客人 → 2 号客人 → 3 号客人，取第一个处于 BOSS 战中的玩家。</summary>
        public static PlayerId? PickBossTarget(IEnumerable<PlayerId> playersInBossFight)
        {
            if (playersInBossFight == null) return null;
            bool[] present = new bool[ProtocolConstants.MaxPlayers];
            foreach (var p in playersInBossFight)
                if (p.Value < ProtocolConstants.MaxPlayers) present[p.Value] = true;
            for (byte i = 0; i < ProtocolConstants.MaxPlayers; i++)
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
