using System;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class LobbyAdmissionTests
    {
        [Fact]
        public void UnsafeLateJoinClosesNewAdmissionButKeepsExistingMemberReconnect()
        {
            var admission = new LobbyAdmission(() => 0, _ => true, null);
            var first = new HostConnection(1, 11, 1, 101);
            var newMember = new HostConnection(1, 22, 2, 202);
            admission.Joined(first);
            admission.AllowNewJoins = false;
            Assert.Null(admission.ValidateJoin(first, new JoinRequestMsg { ClientNonce = 101 }));
            Assert.Equal(JoinRejectReason.GameInProgress, admission.ValidateJoin(newMember, new JoinRequestMsg { ClientNonce = 202 }));
            admission.MemberLeft(11);
            Assert.Equal(JoinRejectReason.GameInProgress, admission.ValidateJoin(first, new JoinRequestMsg { ClientNonce = 101 }));
            admission.AllowNewJoins = true;
            Assert.Null(admission.ValidateJoin(newMember, new JoinRequestMsg { ClientNonce = 202 }));
        }

        [Theory]
        [InlineData(false, JoinApprovalState.Rejected)]
        [InlineData(true, JoinApprovalState.Approved)]
        public void PollingUsesTheOriginalApplicationAndRetainsItsDecision(bool accept, JoinApprovalState decision)
        {
            double now = 0;
            var admission = new LobbyAdmission(() => now, _ => true, null, new ulong[] { 11 });
            int notices = 0;
            admission.Requested += _ => notices++;

            Assert.Equal(JoinApprovalState.Pending, admission.GetApproval(11, 42));
            Assert.Equal(JoinApprovalState.Pending, admission.GetApproval(11, 42));
            Assert.Equal(JoinApprovalState.Cancelled, admission.GetApproval(11, 43));
            Assert.Equal(42UL, admission.EarliestPending().Id);
            Assert.True(admission.Respond(11, 42, accept));
            Assert.False(admission.Respond(11, 42, !accept));
            Assert.Equal(decision, admission.GetApproval(11, 42));
            Assert.Equal(accept, admission.CanUseApproval(11, 42));
            now += LobbyAdmission.ApprovalSeconds;
            Assert.Equal(decision, admission.GetApproval(11, 42));
            Assert.False(admission.CanUseApproval(11, 42));
            Assert.Null(admission.EarliestPending());
            Assert.Equal(1, notices);
        }

        [Fact]
        public void ExpiredVanishedAndCancelledApplicationsStayTerminal()
        {
            double now = 0;
            bool present = true;
            var admission = new LobbyAdmission(() => now, _ => present, null, new ulong[] { 11 });
            Assert.Equal(JoinApprovalState.Pending, admission.GetApproval(11, 1));
            now = LobbyAdmission.ApprovalSeconds;
            admission.Tick();
            Assert.False(admission.Respond(11, 1, true));
            Assert.False(admission.Respond(11, 1, false));
            Assert.Equal(JoinApprovalState.Expired, admission.GetApproval(11, 1));
            Assert.Equal(JoinApprovalState.Cancelled, admission.GetApproval(11, 2));

            admission.MemberLeft(11);
            Assert.Equal(JoinApprovalState.Pending, admission.GetApproval(11, 2));
            present = false;
            admission.MemberLeft(11);
            Assert.Equal(JoinApprovalState.Vanished, admission.GetApproval(11, 2));
            Assert.False(admission.Respond(11, 2, true));
            present = true;
            Assert.Equal(JoinApprovalState.Vanished, admission.GetApproval(11, 2));
            Assert.Equal(JoinApprovalState.Pending, admission.GetApproval(11, 3));
            admission.Kick(11);
            Assert.Equal(JoinApprovalState.Cancelled, admission.GetApproval(11, 3));
            Assert.False(admission.Respond(11, 3, true));
            Assert.Equal(JoinApprovalState.Expired, admission.GetApproval(11, 1));
        }

        [Fact]
        public void JoinConfirmsIdentityNonceAndCurrentPasswordBeforeClearingKick()
        {
            var proof = RoomPassword.ComputeProof("room", 17);
            var admission = new LobbyAdmission(() => 0, id => id == 11 || id == 22, proof, new ulong[] { 11, 22 });
            var connection = new HostConnection(1, 11, 1, 42);
            var request = new JoinRequestMsg { ClientNonce = 42, PasswordProof = proof };
            Assert.Equal(JoinRejectReason.Kicked, admission.ValidateJoin(connection, request));
            admission.GetApproval(11, 42);
            Assert.True(admission.Respond(11, 42, true));
            Assert.Equal(new ulong[] { 11, 22 }, admission.GetKickedSteamIds());
            Assert.Equal(JoinRejectReason.Kicked, admission.ValidateJoin(new HostConnection(1, 22, 2, 42), request));
            request.ClientNonce = 43;
            Assert.Equal(JoinRejectReason.InternalError, admission.ValidateJoin(connection, request));
            request.ClientNonce = 42;
            admission.SetPassword(RoomPassword.ComputeProof("changed", 17));
            Assert.Equal(JoinRejectReason.InvalidPassword, admission.ValidateJoin(connection, request));
            admission.SetPassword(proof);
            Assert.Null(admission.ValidateJoin(connection, request));
            admission.Joined(connection);
            Assert.Equal(new ulong[] { 22 }, admission.GetKickedSteamIds());
            Assert.True(admission.CanUseApproval(11, 43));
            admission.Kick(11);
            Assert.False(admission.CanUseApproval(11, 42));
            Assert.Equal(JoinApprovalState.Pending, admission.GetApproval(11, 43));
        }
    }
}
