using System.Linq;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using Xunit;

namespace InariOnline.Tests
{
    public class RoomAccessTests
    {
        [Fact]
        public void RoomPassword_Proof_Is_8_Bytes_Deterministic_And_Depends_On_Password_And_Nonce()
        {
            var a1 = RoomPassword.ComputeProof("secret", 0x1122334455667788UL);
            var a2 = RoomPassword.ComputeProof("secret", 0x1122334455667788UL);
            var b = RoomPassword.ComputeProof("secret2", 0x1122334455667788UL);
            var c = RoomPassword.ComputeProof("secret", 0x8877665544332211UL);
            Assert.Equal(RoomPassword.ProofBytes, a1.Length);
            Assert.Equal(a1, a2);
            Assert.NotEqual(a1, b);
            Assert.NotEqual(a1, c);
            Assert.True(RoomPassword.ProofEquals(a1, a2));
            Assert.False(RoomPassword.ProofEquals(a1, b));
            Assert.False(RoomPassword.ProofEquals(a1, null));
            Assert.Equal(16, RoomPassword.ToHex(a1).Length);
        }

        [Fact]
        public void Host_Rejects_Join_Without_Or_With_Wrong_Proof_When_Password_Required()
        {
            var proof = RoomPassword.ComputeProof("pw123", 42UL);
            using (var h = new SessionHarness(maxPlayers: 2))
            {
                h.Host.SetRequiredPasswordProof(proof);
                var c = h.AddClient(1);
                Assert.Equal(SessionState.Closed, c.Session.State);
                Assert.Contains("InvalidPassword", c.Game.Ended.Single().Message);
                Assert.Equal(0, h.Host.JoinedPlayerCount);
            }
            using (var h = new SessionHarness(maxPlayers: 2))
            {
                h.Host.SetRequiredPasswordProof(proof);
                var c = h.AddClient(1, o => o.PasswordProof = RoomPassword.ComputeProof("wrong", 42UL));
                Assert.Equal(SessionState.Closed, c.Session.State);
                Assert.Contains("InvalidPassword", c.Game.Ended.Single().Message);
            }
        }

        [Fact]
        public void Host_Accepts_Join_With_Correct_Proof_And_Allows_Clearing_Password()
        {
            var proof = RoomPassword.ComputeProof("pw123", 42UL);
            using var h = new SessionHarness(maxPlayers: 3);
            h.Host.SetRequiredPasswordProof(proof);
            var c1 = h.AddClient(1, o => o.PasswordProof = proof);
            Assert.Equal(SessionState.Lobby, c1.Session.State);
            Assert.Equal((byte)1, c1.Session.LocalPlayerId);
            Assert.Equal(1, h.Host.JoinedPlayerCount);

            // 清除密码后新客人可无密码加入
            h.Host.SetRequiredPasswordProof(System.Array.Empty<byte>());
            var c2 = h.AddClient(2);
            Assert.Equal(SessionState.Lobby, c2.Session.State);
            Assert.Equal(2, h.Host.JoinedPlayerCount);
        }

        [Fact]
        public void Host_Kick_Notifies_Client_And_Removes_Peer()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            Assert.Equal(SessionState.Lobby, c.Session.State);
            h.Host.Kick(1, "你已被房主移出房间");
            h.Network.DeliverAll();
            Assert.Equal(SessionState.Closed, c.Session.State);
            Assert.Contains("移出", c.Game.Ended.Last().Message);
            Assert.Equal(0, h.Host.JoinedPlayerCount);
        }
    }
}
