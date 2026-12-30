using System.Collections.Generic;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class LobbyHandoffTests
    {
        private const string GameTag = "242d918f09f6c2ed";
        private static readonly byte[] Proof = RoomPassword.ComputeProof("room", 55);

        private sealed class LobbyStore : ILobbyMigrationStore
        {
            public ulong Owner { get; set; } = 11;
            public int MemberLimit { get; set; }
            public bool Joinable { get; set; }
            public bool DenyTransfer { get; set; }
            public bool DelayTransfer { get; set; }
            public ulong RequestedOwner { get; private set; }
            public string FailWrite { get; set; }
            public string LoseWrite { get; set; }
            public readonly HashSet<ulong> Members = new HashSet<ulong> { 11, 22 };
            private readonly Dictionary<string, string> _data = new Dictionary<string, string>();

            public bool Contains(ulong steamId) => Members.Contains(steamId);
            public string Read(string key) => _data.TryGetValue(key, out var value) ? value : string.Empty;
            public bool Write(string key, string value)
            {
                if (FailWrite == key) return false;
                if (LoseWrite != key) _data[key] = value;
                return true;
            }
            public bool SetJoinable(bool joinable) { Joinable = joinable; return true; }
            public bool SetOwner(ulong steamId)
            {
                if (DenyTransfer || !Contains(steamId)) return false;
                RequestedOwner = steamId;
                if (!DelayTransfer) Owner = steamId;
                return true;
            }
        }

        private static LobbyStore OpenRoom(int requestedCapacity)
        {
            int capacity = LobbyPublication.NormalizeCapacity(requestedCapacity);
            var lobby = new LobbyStore { MemberLimit = capacity };
            Assert.True(LobbyPublication.Publish(lobby, GameTag, 11, 123, capacity, "playing", true, 55, Proof));
            Assert.True(LobbyPublication.SetEntry(lobby, true));
            return lobby;
        }

        private static LobbyHandoff Plan(LobbyStore lobby)
        {
            var rules = new SessionRules
            {
                MaxPlayers = (byte)lobby.MemberLimit,
                CoopCutsceneAllPlayers = true,
                CatchUpGapThreshold = 3,
                DeathMode = DeathMode.RespawnAtLastRespawnPoint
            };
            Assert.True(LobbyHandoff.TryCreate(11, 123, 22, 456, true, "playing", true, 55, Proof, new ulong[] { 77, 88 }, rules, out var handoff));
            return handoff;
        }

        [Theory]
        [InlineData(0, 2)]
        [InlineData(3, 3)]
        [InlineData(9, 4)]
        public void RequestCapacityAndRoomPolicySurviveAnOwnerConfirmedHandoff(int requested, int expected)
        {
            var lobby = OpenRoom(requested);
            Assert.Equal(expected, lobby.MemberLimit);
            Assert.Equal(expected.ToString(), lobby.Read(LobbyPublication.MaxKey));
            var plan = Plan(lobby);
            Assert.True(plan.TryPrepare(lobby, GameTag));
            Assert.True(plan.IsPreparedByOldOwner(lobby, GameTag));
            Assert.False(lobby.Joinable);
            Assert.False(plan.TryCommit(lobby, GameTag));
            lobby.DelayTransfer = true;
            Assert.True(plan.TryTransfer(lobby));
            Assert.Equal(22UL, lobby.RequestedOwner);
            Assert.False(plan.TryCommit(lobby, GameTag));
            lobby.Owner = lobby.RequestedOwner;
            Assert.False(plan.IsPreparedByOldOwner(lobby, GameTag));
            Assert.False(plan.IsCommitted(lobby, GameTag));
            Assert.True(plan.TryCommit(lobby, GameTag));
            Assert.True(plan.IsCommitted(lobby, GameTag));
            Assert.False(lobby.Joinable);
            Assert.False(plan.TryReturnOwnership(lobby, lobby.Owner));

            Assert.True(LobbyHandoff.TryDecode(lobby.Read(LobbyHandoff.Key), out var adopted));
            Assert.Equal(expected, adopted.Capacity);
            Assert.True(adopted.Rules.CoopCutsceneAllPlayers);
            Assert.Equal(3, adopted.Rules.CatchUpGapThreshold);
            Assert.Equal(new ulong[] { 77, 88 }, adopted.Kicked);
            Assert.Equal(Proof, adopted.PasswordProof);
            Assert.Equal(55UL, adopted.PasswordSalt);
            Assert.Equal(RoomPassword.ToHex(Proof), lobby.Read(LobbyPublication.PasswordKey));
            Assert.Equal(expected.ToString(), lobby.Read(LobbyPublication.MaxKey));
            var admission = new LobbyAdmission(() => 0, _ => true, adopted.PasswordProof, adopted.Kicked);
            Assert.False(admission.PasswordMatches(System.Array.Empty<byte>()));
            Assert.Equal(JoinApprovalState.Pending, admission.GetApproval(77, 100));
            Assert.True(admission.PasswordMatches(RoomPassword.ComputeProof("room", adopted.PasswordSalt)));
        }

        [Fact]
        public void TransferRejectionKeepsTheOriginalOwnerAndCanRestoreAdmission()
        {
            var lobby = OpenRoom(3);
            var plan = Plan(lobby);
            Assert.True(plan.TryPrepare(lobby, GameTag));
            lobby.DenyTransfer = true;
            Assert.False(plan.TryTransfer(lobby));
            Assert.Equal(11UL, lobby.Owner);
            Assert.False(plan.IsCommitted(lobby, GameTag));
            Assert.True(plan.TryRestore(lobby, GameTag));
            Assert.True(lobby.Joinable);
            Assert.Equal("1", lobby.Read(LobbyPublication.JoinKey));
            Assert.Equal(LobbyPublication.Epoch(11, 123), lobby.Read(LobbyPublication.EpochKey));
        }

        [Theory]
        [InlineData(LobbyPublication.NonceKey, false)]
        [InlineData(LobbyPublication.EpochKey, true)]
        public void FailedOrLostMetadataWriteDoesNotCommitAndRollsBack(string key, bool pretendSuccess)
        {
            var lobby = OpenRoom(4);
            var plan = Plan(lobby);
            Assert.True(plan.TryPrepare(lobby, GameTag));
            Assert.True(plan.TryTransfer(lobby));
            if (pretendSuccess) lobby.LoseWrite = key;
            else lobby.FailWrite = key;
            Assert.False(plan.TryCommit(lobby, GameTag));
            Assert.False(plan.IsCommitted(lobby, GameTag));
            Assert.False(lobby.Joinable);
            Assert.False(plan.TryRestore(lobby, GameTag));

            Assert.True(plan.TryReturnOwnership(lobby, lobby.Owner));
            lobby.FailWrite = lobby.LoseWrite = null;
            Assert.True(plan.TryRestore(lobby, GameTag));
            Assert.Equal(11UL, lobby.Owner);
            Assert.Equal(LobbyPublication.Nonce(123), lobby.Read(LobbyPublication.NonceKey));
            Assert.Equal("playing", lobby.Read("io_state"));
            Assert.Equal(RoomPassword.ToHex(Proof), lobby.Read(LobbyPublication.PasswordKey));
            Assert.Empty(lobby.Read(LobbyHandoff.Key));
            Assert.True(lobby.Joinable);
        }

        [Fact]
        public void WaitingGuestRequiresOwnerGenerationAndCapacityToAgree()
        {
            var lobby = OpenRoom(4);
            var plan = Plan(lobby);
            Assert.True(plan.TryPrepare(lobby, GameTag) && plan.TryTransfer(lobby) && plan.TryCommit(lobby, GameTag));
            lobby.Owner = 99;
            Assert.False(plan.IsCommitted(lobby, GameTag));
            lobby.Owner = 22;
            lobby.Write(LobbyPublication.NonceKey, LobbyPublication.Nonce(123));
            Assert.False(plan.IsCommitted(lobby, GameTag));
            lobby.Write(LobbyPublication.NonceKey, LobbyPublication.Nonce(456));
            lobby.MemberLimit = 3;
            Assert.False(plan.IsCommitted(lobby, GameTag));
            lobby.MemberLimit = 4;
            Assert.True(plan.IsCommitted(lobby, GameTag));
        }

        [Fact]
        public void AuthenticatedNoticeBindsThePreviousOwnersWholePolicy()
        {
            var lobby = OpenRoom(4);
            var plan = Plan(lobby);
            var notice = new HostMigratingMsg { NextHostSteamId = plan.Successor, Reason = plan.PlanDigest };
            Assert.True(plan.MatchesNotice(notice));
            Assert.True(LobbyHandoff.TryCreate(11, 123, 22, 456, true, "playing", true, 55, Proof, new ulong[] { 77 }, plan.Rules, out var altered));
            Assert.False(altered.MatchesNotice(notice));
        }

        [Fact]
        public void AConnectionFailureAloneIsNotEvidenceTheHostLeft()
        {
            var lobby = OpenRoom(4);
            Assert.False(LobbyPublication.HostDepartureConfirmed(lobby, 22, 11, 123));
            lobby.Owner = 0;
            lobby.Members.Clear();
            Assert.False(LobbyPublication.HostDepartureConfirmed(lobby, 22, 11, 123));
            lobby.Members.Add(22);
            Assert.True(LobbyPublication.HostDepartureConfirmed(lobby, 22, 11, 123));
            lobby.Members.Add(11);
            lobby.Owner = 22;
            Assert.True(LobbyPublication.HostDepartureConfirmed(lobby, 22, 11, 123));
            lobby.Owner = 11;
            lobby.Write("io_state", "closed");
            Assert.True(LobbyPublication.HostDepartureConfirmed(lobby, 22, 11, 123));
        }
    }
}
