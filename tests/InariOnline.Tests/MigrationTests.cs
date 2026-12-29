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
