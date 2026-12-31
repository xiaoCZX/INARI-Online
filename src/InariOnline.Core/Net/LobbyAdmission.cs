using System;
using System.Collections.Generic;
using InariOnline.Core.Protocol;

namespace InariOnline.Core.Net
{
    public enum JoinApprovalState { Pending, Approved, Rejected, Expired, Cancelled, Vanished }

    public sealed class JoinApproval
    {
        public ulong SteamId { get; internal set; }
        public ulong Id { get; internal set; }
        public double Deadline { get; internal set; }
        public JoinApprovalState State { get; internal set; }
        internal double GrantDeadline;
    }

    public sealed class LobbyAdmission
    {
        public const int ApprovalSeconds = 10;
        private readonly Func<double> _now;
        private readonly Func<ulong, bool> _isMember;
        private readonly HashSet<ulong> _kicked;
        private readonly HashSet<ulong> _joinedMembers = new HashSet<ulong>();
        private readonly Dictionary<(ulong SteamId, ulong Id), JoinApproval> _requests = new Dictionary<(ulong, ulong), JoinApproval>();
        private readonly Dictionary<ulong, JoinApproval> _current = new Dictionary<ulong, JoinApproval>();
        private byte[] _proof;

        public bool Paused { get; set; }
        public bool AllowNewJoins { get; set; } = true;
        public event Action<JoinApproval> Requested;

        public LobbyAdmission(Func<double> now, Func<ulong, bool> isMember, byte[] proof, IEnumerable<ulong> kicked = null)
        {
            _now = now;
            _isMember = isMember;
            _kicked = kicked == null ? new HashSet<ulong>() : new HashSet<ulong>(kicked);
            SetPassword(proof);
        }

        public void SetPassword(byte[] proof) => _proof = proof == null ? Array.Empty<byte>() : (byte[])proof.Clone();
        public bool PasswordMatches(byte[] proof) => _proof.Length == 0 || RoomPassword.ProofEquals(_proof, proof);
        public ulong[] GetKickedSteamIds()
        {
            var ids = new ulong[_kicked.Count];
            _kicked.CopyTo(ids);
            Array.Sort(ids);
            return ids;
        }

        // The same nonce is sent on every poll and in JoinRequest. Only the first nonce in this Steam membership opens an application.
        public JoinApprovalState GetApproval(ulong steamId, ulong id)
        {
            if (_requests.TryGetValue((steamId, id), out var request))
            {
                Refresh(request);
                return request.State;
            }
            if (!_isMember(steamId)) return JoinApprovalState.Vanished;
            if (!_kicked.Contains(steamId)) return JoinApprovalState.Approved;
            if (id == 0 || _current.ContainsKey(steamId)) return JoinApprovalState.Cancelled;
            request = new JoinApproval { SteamId = steamId, Id = id, Deadline = _now() + ApprovalSeconds };
            _requests.Add((steamId, id), request);
            _current.Add(steamId, request);
            Requested?.Invoke(request);
            return request.State;
        }

        public JoinApproval EarliestPending()
        {
            JoinApproval first = null;
            foreach (var request in _current.Values)
            {
                Refresh(request);
                if (request.State == JoinApprovalState.Pending && (first == null || request.Deadline < first.Deadline)) first = request;
            }
            return first;
        }

        public bool CanUseApproval(ulong steamId, ulong id) => !_kicked.Contains(steamId) || HasGrant(steamId, id);

        public void Tick()
        {
            foreach (var request in _current.Values) Refresh(request);
        }

        public bool Respond(ulong steamId, ulong id, bool approve)
        {
            if (Paused || !_current.TryGetValue(steamId, out var request) || request.Id != id) return false;
            Refresh(request);
            if (request.State != JoinApprovalState.Pending) return false;
            request.State = approve ? JoinApprovalState.Approved : JoinApprovalState.Rejected;
            if (approve) request.GrantDeadline = _now() + ApprovalSeconds;
            return true;
        }

        public bool CanStartJoin(ulong steamId) => !Paused && (AllowNewJoins || _joinedMembers.Contains(steamId));

        public void MemberLeft(ulong steamId)
        {
            _joinedMembers.Remove(steamId);
            EndMembership(steamId, JoinApprovalState.Vanished);
        }

        public void Kick(ulong steamId)
        {
            _joinedMembers.Remove(steamId);
            _kicked.Add(steamId);
            if (!_current.TryGetValue(steamId, out var request)) return;
            Refresh(request);
            if (request.State == JoinApprovalState.Pending) request.State = JoinApprovalState.Cancelled;
            request.GrantDeadline = 0;
        }

        public JoinRejectReason? ValidateJoin(HostConnection connection, JoinRequestMsg request)
        {
            if (!_isMember(connection.SteamId) || (_kicked.Contains(connection.SteamId) && !HasGrant(connection.SteamId, connection.AttemptId)))
                return JoinRejectReason.Kicked;
            if (!CanStartJoin(connection.SteamId)) return JoinRejectReason.GameInProgress;
            if (!PasswordMatches(request.PasswordProof)) return JoinRejectReason.InvalidPassword;
            if (request.ClientNonce != connection.AttemptId) return JoinRejectReason.InternalError;
            return null;
        }

        public void Joined(HostConnection connection)
        {
            _joinedMembers.Add(connection.SteamId);
            _kicked.Remove(connection.SteamId);
            EndMembership(connection.SteamId, JoinApprovalState.Cancelled);
        }

        private bool HasGrant(ulong steamId, ulong id) => _current.TryGetValue(steamId, out var request) && request.Id == id &&
            request.State == JoinApprovalState.Approved && _now() < request.GrantDeadline;

        private void Refresh(JoinApproval request)
        {
            if (request.State != JoinApprovalState.Pending) return;
            if (_now() >= request.Deadline) request.State = JoinApprovalState.Expired;
            else if (!_isMember(request.SteamId)) request.State = JoinApprovalState.Vanished;
        }

        private void EndMembership(ulong steamId, JoinApprovalState state)
        {
            if (!_current.TryGetValue(steamId, out var request)) return;
            if (request.State == JoinApprovalState.Pending)
                request.State = _now() >= request.Deadline ? JoinApprovalState.Expired : state;
            request.GrantDeadline = 0;
            _current.Remove(steamId);
        }
    }
}
