using System.Linq;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using Xunit;

namespace InariOnline.Tests
{
    public class CombatSyncTests
    {
        [Fact]
        public void CombatAttackMsg_Codec_RoundTrip_With_AttackType_And_Truncation_Fails()
        {
            var msg = new CombatAttackMsg
            {
                Shape = 1, X = 12.5f, Y = -3.25f, Damage = 17.5f, Facing = 0, AttackType = 1,
                P1 = 0.5f, P2 = -0.25f, P3 = 2.5f, P4 = 1.75f, P5 = 15f, P6 = 0.1f, P7 = 0.2f, P8 = 6f
            };
            var bytes = msg.Encode();
            Assert.Equal((byte)MsgId.CombatAttack, bytes[0]);
            Assert.True(CombatAttackMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var d));
            Assert.Equal((byte)1, d.Shape);
            Assert.Equal(12.5f, d.X);
            Assert.Equal(-3.25f, d.Y);
            Assert.Equal(17.5f, d.Damage);
            Assert.Equal((byte)0, d.Facing);
            Assert.Equal(1, d.AttackType);
            Assert.Equal(0.5f, d.P1);
            Assert.Equal(-0.25f, d.P2);
            Assert.Equal(2.5f, d.P3);
            Assert.Equal(1.75f, d.P4);
            Assert.Equal(15f, d.P5);
            Assert.Equal(0.1f, d.P6);
            Assert.Equal(0.2f, d.P7);
            Assert.Equal(6f, d.P8);
            for (int cut = 0; cut < bytes.Length - 1; cut++)
            {
                var slice = bytes.Take(cut + 1).ToArray();
                Assert.False(CombatAttackMsg.TryDecode(new PacketReader(slice, 1, slice.Length - 1), out _), $"truncated {cut} must fail");
            }
        }

        [Fact]
        public void PlayerHurtMsg_Codec_RoundTrip_And_Truncation_Fails()
        {
            var msg = new PlayerHurtMsg
            {
                Damage = 25f, KnockbackPower = 4.5f, KnockbackDuration = 0.35f,
                DirectionX = -1f, AttackType = 11, SourceX = 100.5f, SourceY = -20.25f
            };
            var bytes = msg.Encode();
            Assert.Equal((byte)MsgId.PlayerHurt, bytes[0]);
            Assert.True(PlayerHurtMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var d));
            Assert.Equal(25f, d.Damage);
            Assert.Equal(4.5f, d.KnockbackPower);
            Assert.Equal(0.35f, d.KnockbackDuration);
            Assert.Equal(-1f, d.DirectionX);
            Assert.Equal(11, d.AttackType);
            Assert.Equal(100.5f, d.SourceX);
            Assert.Equal(-20.25f, d.SourceY);
            for (int cut = 0; cut < bytes.Length - 1; cut++)
            {
                var slice = bytes.Take(cut + 1).ToArray();
                Assert.False(PlayerHurtMsg.TryDecode(new PacketReader(slice, 1, slice.Length - 1), out _), $"truncated {cut} must fail");
            }
        }

        [Fact]
        public void Sessions_Route_CombatAttack_To_Host_And_PlayerHurt_To_Guest()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.Network.DeliverAll();
            Assert.True(h.Host.BeginLoad("SceneX"));
            h.Network.DeliverAll();
            Assert.Equal(SessionState.InGame, c.Session.State);

            CombatAttackMsg hostGot = null; byte hostPid = 255;
            h.Host.CombatAttackReceived += (pid, m) => { hostPid = pid; hostGot = m; };
            c.Session.SendControl(new CombatAttackMsg { X = 1f, Y = 2f, Damage = 9f, Facing = 1, AttackType = 2 }.Encode());
            h.Network.DeliverAll();
            Assert.NotNull(hostGot);
            Assert.Equal((byte)1, hostPid);
            Assert.Equal(2, hostGot.AttackType);

            PlayerHurtMsg clientGot = null;
            c.Session.PlayerHurtReceived += m => clientGot = m;
            h.Host.SendControl(1, new PlayerHurtMsg
            {
                Damage = 3f, KnockbackPower = 2f, KnockbackDuration = 0.2f, DirectionX = 1f,
                AttackType = 11, SourceX = 5f, SourceY = 6f
            }.Encode());
            h.Network.DeliverAll();
            Assert.NotNull(clientGot);
            Assert.Equal(3f, clientGot.Damage);
            Assert.Equal(11, clientGot.AttackType);

            // 客人不得伪造房主→客人的受击消息：房主端忽略并计为未知包
            long before = h.Host.UnknownPackets;
            c.Session.SendControl(new PlayerHurtMsg { Damage = 999f }.Encode());
            h.Network.DeliverAll();
            Assert.True(h.Host.UnknownPackets > before);
            Assert.Equal(3f, clientGot.Damage);
        }
    }
}
