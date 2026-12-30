using System.Linq;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using Xunit;

namespace InariOnline.Tests
{
    public class MigrationTests
    {
        [Fact]
        public void HostMigratingMsg_Codec_RoundTrip_And_Truncation_Fails()
        {
            var real = new HostMigratingMsg { NextHostSteamId = 76561199688824111UL, Reason = "房主离开，顺延下一位客人" };
            var bytes = real.Encode();
            Assert.Equal((byte)MsgId.HostMigrating, bytes[0]);
            Assert.True(HostMigratingMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var d));
            Assert.Equal(76561199688824111UL, d.NextHostSteamId);
            Assert.Equal("房主离开，顺延下一位客人", d.Reason);
            for (int cut = 0; cut < bytes.Length - 1; cut++)
            {
                var slice = bytes.Take(cut + 1).ToArray();
                Assert.False(HostMigratingMsg.TryDecode(new PacketReader(slice, 1, slice.Length - 1), out _), $"truncated {cut} must fail");
            }
        }

        [Fact]
        public void ShurikenFxMsg_Codec_Truncation_And_Session_Routing()
        {
            var msg = new ShurikenFxMsg { Owner = 1, Kind = 0, X = 1.5f, Y = -2.5f, Angle = 45f, Speed = 25f, Range = 30f, EndX = 3f, EndY = 4f };
            var bytes = msg.Encode();
            Assert.Equal((byte)MsgId.ShurikenFx, bytes[0]);
            Assert.True(ShurikenFxMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var d));
            Assert.Equal((byte)1, d.Owner);
            Assert.Equal((byte)0, d.Kind);
            Assert.Equal(45f, d.Angle);
            Assert.Equal(25f, d.Speed);
            Assert.Equal(30f, d.Range);
            Assert.Equal(3f, d.EndX);
            Assert.Equal(4f, d.EndY);
            for (int cut = 0; cut < bytes.Length - 1; cut++)
            {
                var slice = bytes.Take(cut + 1).ToArray();
                Assert.False(ShurikenFxMsg.TryDecode(new PacketReader(slice, 1, slice.Length - 1), out _), $"truncated {cut} must fail");
            }

            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.Network.DeliverAll();
            h.StartGame("FxScene");
            ShurikenFxMsg hostGot = null; byte hostPid = 255;
            h.Host.ShurikenFxReceived += (pid, m) => { hostPid = pid; hostGot = m; };
            c.Session.SendControl(new ShurikenFxMsg { Owner = 3, Kind = 0, X = 0f, Y = 0f, Angle = 0f, Speed = 20f, Range = 20f }.Encode());
            h.Network.DeliverAll();
            Assert.NotNull(hostGot);
            Assert.Equal((byte)1, hostPid);
            Assert.Equal((byte)1, hostGot.Owner); // 房主按连接身份重写 Owner

            ShurikenFxMsg clientGot = null;
            c.Session.ShurikenFxReceived += m => clientGot = m;
            h.Host.SendControl(1, new ShurikenFxMsg { Owner = 0, Kind = 1, X = 1f, Y = 2f, EndX = 5f, EndY = 6f }.Encode());
            h.Network.DeliverAll();
            Assert.NotNull(clientGot);
            Assert.Equal((byte)1, clientGot.Kind);
            Assert.Equal(5f, clientGot.EndX);
        }

        [Fact]
        public void Host_BroadcastTeamRespawn_Reaches_All_Guests()
        {
            using var h = new SessionHarness(maxPlayers: 3);
            var c1 = h.AddClient(1);
            var c2 = h.AddClient(2);
            c1.Session.SetReady(true);
            c2.Session.SetReady(true);
            h.Network.DeliverAll();
            h.StartGame("WipeScene");
            int n1 = 0, n2 = 0;
            c1.Session.TeamRespawnReceived += () => n1++;
            c2.Session.TeamRespawnReceived += () => n2++;
            h.Host.BroadcastTeamRespawn();
            h.Network.DeliverAll();
            Assert.Equal(1, n1);
            Assert.Equal(1, n2);
        }

        [Fact]
        public void Host_NotifyHostMigrating_Reaches_All_Guests_With_Next_Host()
        {
            using var h = new SessionHarness(maxPlayers: 3);
            var c1 = h.AddClient(1);
            var c2 = h.AddClient(2);
            c1.Session.SetReady(true);
            c2.Session.SetReady(true);
            h.Network.DeliverAll();
            h.StartGame("MigrationScene");

            HostMigratingMsg m1 = null, m2 = null;
            c1.Session.HostMigratingReceived += m => m1 = m;
            c2.Session.HostMigratingReceived += m => m2 = m;
            int sent = h.Host.NotifyHostMigrating(76561199688824111UL, "房主顺延");
            Assert.Equal(2, sent);
            h.Network.DeliverAll();
            Assert.NotNull(m1);
            Assert.NotNull(m2);
            Assert.Equal(76561199688824111UL, m1.NextHostSteamId);
            Assert.Equal(76561199688824111UL, m2.NextHostSteamId);
            // 迁移通知不直接关闭客人会话（由 Mod 层执行退档/重连）
            Assert.Equal(SessionState.InGame, c1.Session.State);
            Assert.Equal(SessionState.InGame, c2.Session.State);
        }
    }
}
