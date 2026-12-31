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
            var msg = new ShurikenFxMsg
            {
                Stamp = new CombatStamp(2, 3, 42, 4, 5, 600), Owner = 1, VisualId = 1, X = 1.5f, Y = -2.5f,
                Angle = 45f, Speed = 25f, Range = 30f, EndX = 3f, EndY = 4f
            };
            var bytes = msg.Encode();
            Assert.Equal((byte)MsgId.ShurikenFx, bytes[0]);
            Assert.True(ShurikenFxMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var d));
            Assert.Equal(msg.Stamp, d.Stamp);
            Assert.Equal((byte)1, d.Owner);
            Assert.Equal((byte)0, d.Kind);
            Assert.Equal(1UL, d.VisualId);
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
            h.Host.SetCombatScene(42);
            CombatSyncTests.ReportPose(h, c, 42);
            ShurikenFxMsg hostGot = null; byte hostPid = 255;
            h.Host.ShurikenFxReceived += (pid, m) => { hostPid = pid; hostGot = m; };
            var outgoing = new ShurikenFxMsg { VisualId = 1, Speed = 20f, Range = 20f };
            c.Session.SendShurikenFx(42, outgoing);
            outgoing.Owner = 3;
            h.Network.Host.RaisePacket(1, PacketChannel.Control, outgoing.Encode());
            h.Network.DeliverAll();
            Assert.NotNull(hostGot);
            Assert.Equal((byte)1, hostPid);
            Assert.Equal((byte)1, hostGot.Owner); // 房主按连接身份重写 Owner

            ShurikenFxMsg clientGot = null;
            c.Session.ShurikenFxReceived += m => clientGot = m;
            h.Host.SendShurikenFx(42, new ShurikenFxMsg { Owner = 0, Kind = 1, X = 1f, Y = 2f, EndX = 5f, EndY = 6f });
            h.Network.DeliverAll();
            Assert.NotNull(clientGot);
            Assert.Equal((byte)1, clientGot.Kind);
            Assert.Equal(5f, clientGot.EndX);
        }

        [Fact]
        public void ShurikenFx_Only_Reaches_Current_Recipients_In_Senders_Scene()
        {
            using var h = new SessionHarness(4);
            var sender = h.AddClient(1);
            var nearby = h.AddClient(2);
            var elsewhere = h.AddClient(3);
            h.StartGame();
            h.Host.SetCombatScene(99);
            CombatSyncTests.ReportPose(h, sender, 42);
            CombatSyncTests.ReportPose(h, nearby, 42);
            CombatSyncTests.ReportPose(h, elsewhere, 99);
            ShurikenFxMsg lastFx = null;
            int calls = 0;
            nearby.Session.ShurikenFxReceived += m => { lastFx = m; calls++; };
            sender.Session.ShurikenFxReceived += _ => Assert.Fail("echo to sender");
            elsewhere.Session.ShurikenFxReceived += _ => Assert.Fail("delivered to another scene");
            h.Host.ShurikenFxReceived += (_, _) => Assert.Fail("rendered on host in another scene");

            sender.Session.SendShurikenFx(42, new ShurikenFxMsg { VisualId = 1, X = 1f, Y = 2f, Speed = 95f, Range = 20f });
            h.Network.DeliverAll();
            Assert.Equal(1, calls);
            Assert.Equal((byte)1, lastFx.Owner);
            nearby.Endpoint.InjectFromHost(PacketChannel.Control, lastFx.Encode());
            Assert.Equal(1, calls);

            sender.Session.SendShurikenFx(42, new ShurikenFxMsg { VisualId = 2, X = 999f, Y = 2f, Speed = 95f, Range = 20f });
            sender.Session.SendShurikenFx(42, new ShurikenFxMsg { Kind = 1, X = 1f, Y = 2f, EndX = 50f });
            h.Network.DeliverAll();
            Assert.Equal(1, calls);

            sender.Session.SendShurikenFx(42, new ShurikenFxMsg { VisualId = 3, X = 1f, Y = 2f, Speed = 95f, Range = 20f });
            nearby.Session.SetCombatScene(0);
            CombatSyncTests.ReportPose(h, nearby, 42, seq: 2);
            Assert.Equal(1, calls);

            sender.Session.SendShurikenFx(42, new ShurikenFxMsg { VisualId = 4, X = 1f, Y = 2f, Speed = 95f, Range = 20f });
            h.Host.Tick(0.7f);
            sender.Session.Tick(0.7f);
            nearby.Session.Tick(0.7f);
            h.Network.DeliverAll();
            Assert.Equal(1, calls);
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
