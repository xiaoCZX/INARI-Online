using System.Collections.Generic;
using InariOnline.Core.GameBuild;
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
            public bool DenyOpen { get; set; }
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
            public bool SetJoinable(bool joinable)
            {
                if (joinable && DenyOpen) return false;
                Joinable = joinable;
                return true;
            }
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

        [Fact]
        public void PublishedLobbyUsesWireVersionAndKeepsCompatibleWithAlpha010()
        {
            var lobby = OpenRoom(4);

            Assert.Equal(GameBuildCatalog.WireCompatibleVersion, lobby.Read("io_mod"));
            Assert.Equal("0.1.0", lobby.Read("io_mod"));
            Assert.True(GameBuildCatalog.IsWireCompatibleVersion(lobby.Read("io_mod")));
            Assert.Equal("0.1.1", GameBuildCatalog.ProductVersion);
            Assert.Equal(GameBuildCatalog.ProtocolVersion, 27);
        }

        [Theory]
        [InlineData(0, 2)]
        [InlineData(3, 3)]
        [InlineData(4, 4)]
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

        [Theory]
        [InlineData("4", 4, 4)]
        [InlineData("4", 0, 4)]
        [InlineData("", 4, 4)]
        [InlineData("", 2, 2)]
        [InlineData("", 0, 0)]
        [InlineData("4", 2, 0)]
        [InlineData("5", 4, 0)]
        [InlineData("invalid", 4, 0)]
        public void CapacityUsesSteamLimitWhenMetadataIsMissingAndRejectsConflictingMetadata(string advertised, int memberLimit, int expected)
        {
            var lobby = new LobbyStore { MemberLimit = memberLimit };
            lobby.Write(LobbyPublication.MaxKey, advertised);

            bool valid = LobbyPublication.TryReadCapacity(lobby, out int capacity);
            Assert.Equal(expected != 0, valid);
            if (valid) Assert.Equal(expected, capacity);
        }

        [Fact]
        public void FourPlayerHandoffKeepsBothFollowersAndRepublishesFourSlots()
        {
            var lobby = OpenRoom(4);
            lobby.Members.UnionWith(new ulong[] { 33, 44 });
            var plan = Plan(lobby);
            Assert.True(plan.TryPrepare(lobby, GameTag) && plan.TryTransfer(lobby));
            Assert.False(plan.CanFollow(lobby, GameTag, 33, plan.OldHost, plan.OldNonce));
            lobby.Write(LobbyPublication.MaxKey, "2");
            Assert.True(plan.TryCommit(lobby, GameTag));
            Assert.True(plan.CanFollow(lobby, GameTag, 33, plan.OldHost, plan.OldNonce));
            Assert.True(plan.CanFollow(lobby, GameTag, 44, plan.OldHost, plan.OldNonce));

            lobby.Members.Remove(plan.OldHost);
            Assert.True(plan.CanOpenAfterHandoff(lobby, departureGraceElapsed: false));
            Assert.True(LobbyPublication.SetEntry(lobby, true));
            Assert.Equal(4, lobby.MemberLimit);
            Assert.Equal("4", lobby.Read(LobbyPublication.MaxKey));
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
            Assert.True(plan.TryRestore(lobby, GameTag, plan.OldState, plan.WasJoinable));
            Assert.True(lobby.Joinable);
            Assert.Equal("1", lobby.Read(LobbyPublication.JoinKey));
            Assert.Equal(LobbyPublication.Epoch(11, 123), lobby.Read(LobbyPublication.EpochKey));
        }

        [Fact]
        public void DelayedOwnerChangeAfterRollbackCannotCommitTheClearedPlan()
        {
            var lobby = OpenRoom(3);
            var plan = Plan(lobby);
            lobby.DelayTransfer = true;
            Assert.True(plan.TryPrepare(lobby, GameTag) && plan.TryTransfer(lobby));
            Assert.Equal(LobbyHandoffRecovery.Restored, plan.Recover(lobby, GameTag, "lobby", true, expired: false));
            lobby.Owner = lobby.RequestedOwner;

            Assert.False(plan.TryCommit(lobby, GameTag));
            Assert.True(LobbyPublication.OwnerChanged(lobby, 11));
            Assert.False(LobbyPublication.SetState(lobby, 11, "closed", false));
            lobby.Members.Remove(11);
            Assert.True(LobbyPublication.TryCloseAbandoned(lobby, 22, 11, 123));
            Assert.False(LobbyPublication.IsEntryOpen(lobby));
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
            Assert.False(plan.TryRestore(lobby, GameTag, plan.OldState, plan.WasJoinable));

            Assert.True(plan.TryReturnOwnership(lobby, lobby.Owner));
            lobby.FailWrite = lobby.LoseWrite = null;
            Assert.True(plan.TryRestore(lobby, GameTag, plan.OldState, plan.WasJoinable));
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

        [Theory]
        [InlineData(SessionState.Lobby, false, "lobby", true)]
        [InlineData(SessionState.Loading, true, "loading", false)]
        [InlineData(SessionState.InGame, false, "playing", false)]
        [InlineData(SessionState.InGame, true, "playing", true)]
        [InlineData(SessionState.Closed, true, "closed", false)]
        public void PublicSearchAndJoinFollowTheHostPhaseAndRepairLostMetadata(SessionState state, bool safe, string phase, bool open)
        {
            var lobby = OpenRoom(3);
            Assert.Equal(phase, LobbyPublication.StateName(state));
            Assert.Equal(open, LobbyPublication.CanOpenEntry(state, safe));
            Assert.True(LobbyPublication.SetState(lobby, 11, phase, open));
            Assert.Equal(phase, lobby.Read(LobbyPublication.StateKey));
            Assert.Equal(open, lobby.Joinable);
            Assert.Equal(open, LobbyPublication.IsEntryOpen(lobby));
            lobby.Write(LobbyPublication.JoinKey, open ? "0" : "1");
            if (state == SessionState.Loading || state == SessionState.Closed) Assert.False(LobbyPublication.IsEntryOpen(lobby));
            lobby.Write(LobbyPublication.StateKey, "stale");
            Assert.False(LobbyPublication.IsEntryOpen(lobby));
            Assert.True(LobbyPublication.RepairState(lobby, 11, phase, open, published: true));
            Assert.Equal(phase, lobby.Read(LobbyPublication.StateKey));
            Assert.Equal(open, LobbyPublication.IsEntryOpen(lobby));
        }

        [Theory]
        [InlineData(11UL)]
        [InlineData(33UL)]
        public void PollingRecoversWhenSuccessorDiesAfterOwnerMovesBeforeCommit(ulong reassignedOwner)
        {
            var lobby = OpenRoom(3);
            lobby.Members.Add(33);
            var plan = Plan(lobby);
            Assert.True(plan.TryPrepare(lobby, GameTag) && plan.TryTransfer(lobby));
            Assert.Equal(22UL, lobby.Owner);
            Assert.False(plan.IsCommitted(lobby, GameTag));
            Assert.Equal(LobbyHandoffRecovery.Waiting, plan.Recover(lobby, GameTag, "loading", false, expired: false));

            lobby.Members.Remove(22);
            lobby.Owner = reassignedOwner; // Steam reassigns owner without delivering member or ownership callbacks.
            Assert.True(plan.SuccessorUnavailable(lobby));
            Assert.False(plan.TryCommit(lobby, GameTag));
            if (reassignedOwner == 33)
            {
                Assert.False(plan.TryReturnOwnership(lobby, 11));
                Assert.True(plan.TryReturnOwnership(lobby, 33));
            }
            Assert.Equal(LobbyHandoffRecovery.Restored, plan.Recover(lobby, GameTag, "loading", false, expired: true));
            Assert.Equal(11UL, lobby.Owner);
            Assert.Equal("loading", lobby.Read(LobbyPublication.StateKey));
            Assert.False(LobbyPublication.IsEntryOpen(lobby));
            Assert.Empty(lobby.Read(LobbyHandoff.Key));
        }

        [Fact]
        public void UnreturnedOwnershipHasAnExpiredOutcomeAndOnlyTheRemainingOwnerCanCloseTheRoom()
        {
            var lobby = OpenRoom(3);
            lobby.Members.Add(33);
            var plan = Plan(lobby);
            Assert.True(plan.TryPrepare(lobby, GameTag) && plan.TryTransfer(lobby));
            lobby.Members.Remove(22);
            lobby.Owner = 33;
            lobby.DenyTransfer = true;
            Assert.False(plan.TryReturnOwnership(lobby, 33));
            Assert.Equal(LobbyHandoffRecovery.Waiting, plan.Recover(lobby, GameTag, "lobby", true, expired: false));
            Assert.Equal(LobbyHandoffRecovery.Failed, plan.Recover(lobby, GameTag, "lobby", true, expired: true));
            Assert.False(LobbyPublication.TryCloseAbandoned(lobby, 33, 11, 123));
            lobby.Members.Remove(11);
            Assert.False(LobbyPublication.TryCloseAbandoned(lobby, 11, 11, 123));
            Assert.True(LobbyPublication.TryCloseAbandoned(lobby, 33, 11, 123));
            Assert.Equal("closed", lobby.Read(LobbyPublication.StateKey));
            Assert.False(lobby.Joinable);
            Assert.Empty(lobby.Read(LobbyHandoff.Key));
        }

        [Fact]
        public void CommittedOwnerCanRecoverEntryAfterOldMemberRemainsAndFirstOpenFails()
        {
            var lobby = OpenRoom(3);
            var plan = Plan(lobby);
            Assert.True(plan.TryPrepare(lobby, GameTag) && plan.TryTransfer(lobby) && plan.TryCommit(lobby, GameTag));
            Assert.True(lobby.Contains(11));
            Assert.False(plan.CanOpenAfterHandoff(lobby, departureGraceElapsed: false));
            Assert.True(plan.CanOpenAfterHandoff(lobby, departureGraceElapsed: true));
            lobby.DenyOpen = true;
            Assert.False(LobbyPublication.SetState(lobby, 22, "lobby", true));
            Assert.False(LobbyPublication.IsEntryOpen(lobby));
            lobby.DenyOpen = false;
            Assert.True(LobbyPublication.RepairState(lobby, 22, "lobby", true, published: false));
            Assert.True(lobby.Joinable);
            Assert.True(LobbyPublication.IsEntryOpen(lobby));
        }

        [Fact]
        public void DepartureGraceAllowsRollbackWhenSuccessorDiesJustAfterCommit()
        {
            var lobby = OpenRoom(3);
            lobby.Members.Add(33);
            var plan = Plan(lobby);
            Assert.True(plan.TryPrepare(lobby, GameTag) && plan.TryTransfer(lobby) && plan.TryCommit(lobby, GameTag));
            Assert.True(plan.CanFollow(lobby, GameTag, 33, 11, 123));
            Assert.False(plan.TryReturnOwnership(lobby, 22));
            lobby.Members.Remove(22);
            lobby.Owner = 33;
            Assert.False(plan.IsCommittedOwner(lobby));
            Assert.True(plan.TryReturnOwnership(lobby, 33));
            Assert.Equal(LobbyHandoffRecovery.Restored, plan.Recover(lobby, GameTag, "lobby", true, expired: false));
            Assert.True(plan.IsRestored(lobby, GameTag));
            Assert.Equal(11UL, lobby.Owner);
            Assert.True(LobbyPublication.IsEntryOpen(lobby));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ANewPasswordRequiresReauthenticationBeforeFollowingWithAValidProof(bool hadPassword)
        {
            var lobby = OpenRoom(3);
            lobby.Members.Add(33);
            var cached = hadPassword ? RoomPassword.ComputeProof("previous", 55) : System.Array.Empty<byte>();
            var plan = Plan(lobby);
            Assert.True(plan.TryPrepare(lobby, GameTag) && plan.TryTransfer(lobby) && plan.TryCommit(lobby, GameTag));
            Assert.True(plan.CanFollow(lobby, GameTag, 33, 11, 123));
            Assert.False(plan.CanFollow(lobby, GameTag, 44, 11, 123));
            string advertised = lobby.Read(LobbyPublication.PasswordKey);
            Assert.False(LobbyPublication.TryMatchPassword(advertised, cached, out _));
            var newAdmission = new LobbyAdmission(() => 0, lobby.Contains, plan.PasswordProof, plan.Kicked);
            var connection = new HostConnection(1, 33, 1, 909);
            Assert.Equal(JoinRejectReason.InvalidPassword, newAdmission.ValidateJoin(connection, new JoinRequestMsg { ClientNonce = 909, PasswordProof = cached }));
            Assert.True(LobbyPublication.TryMatchPassword(advertised, RoomPassword.ComputeProof("room", 55), out var proof));
            Assert.Null(newAdmission.ValidateJoin(connection, new JoinRequestMsg { ClientNonce = 909, PasswordProof = proof }));
        }

        [Fact]
        public void PendingThirdMemberFollowsWithOldSteamEpochAndStartsFreshApproval()
        {
            var lobby = OpenRoom(3);
            lobby.Members.Add(77);
            var plan = Plan(lobby);
            var oldAdmission = new LobbyAdmission(() => 0, lobby.Contains, Proof, plan.Kicked);
            Assert.Equal(JoinApprovalState.Pending, oldAdmission.GetApproval(77, 100));
            oldAdmission.Paused = true;
            Assert.False(oldAdmission.Respond(77, 100, true));
            Assert.True(plan.TryPrepare(lobby, GameTag) && plan.TryTransfer(lobby) && plan.TryCommit(lobby, GameTag));
            Assert.False(plan.IsPreparedByOldOwner(lobby, GameTag));
            Assert.False(plan.IsAuthorized(lobby, GameTag, null, null, ""));
            Assert.True(plan.IsAuthorized(lobby, GameTag, null, null, plan.PlanDigest)); // Old host's Steam member data, even without HostMigrating.
            Assert.False(plan.CanFollow(lobby, GameTag, 77, 11, 999));
            Assert.True(plan.CanFollow(lobby, GameTag, 77, 11, 123));

            var admission = new LobbyAdmission(() => 5, lobby.Contains, plan.PasswordProof, plan.Kicked);
            var connection = new HostConnection(1, 77, 1, 200);
            var request = new JoinRequestMsg { ClientNonce = 200, PasswordProof = Proof };
            Assert.Equal(JoinApprovalState.Pending, admission.GetApproval(77, 200));
            Assert.Equal(JoinRejectReason.Kicked, admission.ValidateJoin(connection, request));
            Assert.False(admission.Respond(77, 100, true));
            Assert.True(admission.Respond(77, 200, true));
            Assert.Null(admission.ValidateJoin(connection, request));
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
