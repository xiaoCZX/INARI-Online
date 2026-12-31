using System;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;

namespace InariOnline.Core.Rules
{
    public sealed class GatherTransferTracker
    {
        public const float LocalTimeoutSeconds = 35f;
        public const float ReceiptTimeoutSeconds = 42f;
        public const float TargetLandingRadius = 72f; // 安全传送可向下探测 64 单位。

        private sealed class Transfer
        {
            public GatherTeleportMsg Command;
            public float Deadline;
        }

        private readonly Transfer[] _pending = new Transfer[ProtocolConstants.MaxPlayers];
        private readonly ushort?[] _landingSequence = new ushort?[ProtocolConstants.MaxPlayers];
        private ulong _nextTransferId;

        public bool IsPending(byte player) => _pending[player] != null;

        public bool CanApplyPose(byte player, ushort sequence)
        {
            if (IsPending(player)) return false;
            var landedAt = _landingSequence[player];
            return !landedAt.HasValue || sequence == landedAt.Value || Sequence.IsNewer(sequence, landedAt.Value);
        }

        /// <summary>只在收到落地回执或结束等待后恢复代理更新。成功时丢弃落地之前的姿态。</summary>
        public bool TryApplyPose(byte player, ushort sequence)
        {
            if (!CanApplyPose(player, sequence)) return false;
            _landingSequence[player] = null;
            return true;
        }

        public GatherTeleportMsg Begin(byte player, uint round, uint invite, string scene, float x, float y, float now)
        {
            if (player == 0 || !ProtocolValidation.IsPlayerId(player) || IsPending(player) || round == 0 ||
                !ProtocolValidation.IsGatherLandingPosition(true, scene, x, y)) return null;
            if (++_nextTransferId == 0) ++_nextTransferId;
            var command = new GatherTeleportMsg
            {
                RoundId = round, InviteId = invite, TransferId = _nextTransferId, SceneName = scene, X = x, Y = y
            };
            _pending[player] = new Transfer { Command = command, Deadline = now + ReceiptTimeoutSeconds };
            return command;
        }

        public GatherResolvedMsg Receive(byte player, GatherArrivalMsg arrival, float now)
        {
            var pending = _pending[player];
            if (pending == null || arrival == null || now >= pending.Deadline ||
                arrival.RoundId != pending.Command.RoundId || arrival.TransferId != pending.Command.TransferId ||
                !ProtocolValidation.IsGatherArrival(arrival.Landing, arrival.AvatarSequence, arrival.SceneName, arrival.X, arrival.Y)) return null;
            if (arrival.Landing == GatherLanding.Failed) return Finish(player, GatherResolveReason.Failed);
            if (arrival.SceneName != pending.Command.SceneName || (arrival.Landing == GatherLanding.ArrivedTarget &&
                !IsNearTarget(arrival.X, arrival.Y, pending.Command.X, pending.Command.Y))) return null;

            _landingSequence[player] = arrival.AvatarSequence;
            byte reason = arrival.Landing == GatherLanding.FallbackSpawn ? GatherResolveReason.FallbackSpawn
                : pending.Command.InviteId != 0 ? GatherResolveReason.Accepted : GatherResolveReason.GoToBoss;
            return Finish(player, reason, arrival);
        }

        public GatherResolvedMsg Poll(byte player, float now) =>
            _pending[player] != null && now >= _pending[player].Deadline ? Finish(player, GatherResolveReason.TimedOut) : null;

        public GatherResolvedMsg Fail(byte player) => Finish(player, GatherResolveReason.Failed);

        public GatherResolvedMsg RemovePlayer(byte player)
        {
            _landingSequence[player] = null;
            return Fail(player);
        }

        private GatherResolvedMsg Finish(byte player, byte reason, GatherArrivalMsg arrival = null)
        {
            var pending = _pending[player];
            if (pending == null) return null;
            _pending[player] = null;
            return new GatherResolvedMsg
            {
                RoundId = pending.Command.RoundId, InviteId = pending.Command.InviteId, Responder = player,
                Accepted = true, Teleported = arrival != null, Reason = reason,
                SceneName = arrival?.SceneName ?? string.Empty, X = arrival?.X ?? 0f, Y = arrival?.Y ?? 0f
            };
        }

        public void Reset()
        {
            Array.Clear(_pending, 0, _pending.Length);
            Array.Clear(_landingSequence, 0, _landingSequence.Length);
        }

        public static bool IsNearTarget(float x, float y, float targetX, float targetY)
        {
            float dx = x - targetX, dy = y - targetY;
            return dx * dx + dy * dy <= TargetLandingRadius * TargetLandingRadius;
        }
    }
}
