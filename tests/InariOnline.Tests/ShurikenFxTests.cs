using System;
using System.Collections.Generic;
using System.Linq;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using Xunit;

namespace InariOnline.Tests
{
    public class ShurikenFxTests
    {
        private const uint Scene = 42;

        private static ShurikenFxMsg Stick(ulong id) => new ShurikenFxMsg
        {
            Kind = ShurikenFxMsg.Stick, VisualId = id, X = 16f, Y = 2f, Angle = 90f, Z = -0.5f,
            EntityId = 17, AnchorX = 0.5f, AnchorY = 1f, AnchorAngle = -45f
        };

        private static ShurikenFxMsg Remove(ulong id) => new ShurikenFxMsg { Kind = ShurikenFxMsg.Remove, VisualId = id };

        private static bool Decode(byte[] bytes, out ShurikenFxMsg fx) =>
            ShurikenFxMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out fx);

        [Fact]
        public void StickHasFixedLittleEndianLayout()
        {
            var msg = new ShurikenFxMsg
            {
                Owner = 1, Kind = ShurikenFxMsg.Stick, Stamp = new CombatStamp(2, 3, Scene, 4, 5, 600),
                VisualId = 0x0102030405060708UL, EntityId = 0x11223344u,
                X = 1f, Y = -2f, Angle = 90f, Z = 0.5f, AnchorX = 0.25f, AnchorY = -1.5f, AnchorAngle = -45f
            };
            byte[] expected = Convert.FromHexString(
                "770102" + "02000000030000002A000000040000000500000058020000" +
                "0000803F000000C00000B44200000000000000000000000000000000" +
                "080706050403020144332211" + "0000003F0000803E0000C0BF000034C2");
            Assert.Equal(expected, msg.Encode());
            Assert.True(Decode(expected, out var decoded));
            Assert.True(ProtocolValidation.ValidateShurikenFx(decoded));
            Assert.Equal(expected, decoded.Encode());
        }

        [Theory]
        [InlineData(ShurikenFxMsg.Stick)]
        [InlineData(ShurikenFxMsg.Remove)]
        public void LifecycleMessagesRejectTruncationAndTrailingBytes(byte kind)
        {
            var msg = kind == ShurikenFxMsg.Stick ? Stick(1) : Remove(1);
            byte[] bytes = msg.Encode();
            Assert.True(Decode(bytes, out var decoded));
            Assert.True(ProtocolValidation.ValidateShurikenFx(decoded));
            Assert.Equal(bytes, decoded.Encode());
            for (int length = 1; length < bytes.Length; length++)
                Assert.False(Decode(bytes[..length], out _));
            Assert.False(Decode(bytes.Append((byte)0).ToArray(), out _));
            bytes[1] = ProtocolConstants.MaxPlayers;
            Assert.False(Decode(bytes, out _));
            bytes[1] = 1;
            bytes[2] = 4;
            Assert.False(Decode(bytes, out _));
        }

        [Fact]
        public void HostAndGuestRejectInvalidLifecycleFields()
        {
            using var h = new SessionHarness();
            var guest = h.AddClient(1);
            h.StartGame();
            var changes = new Action<ShurikenFxMsg>[]
            {
                fx => fx.VisualId = 0,
                fx => fx.Angle = 361f,
                fx => fx.X = ProtocolValidation.MaxCoord + 1f,
                fx => fx.Z = float.NaN,
                fx => fx.AnchorX = CombatPolicy.FxMaxAnchorOffset + 1f,
                fx => fx.AnchorAngle = float.PositiveInfinity,
                fx => fx.EntityId = 0,
                fx => fx.Kind = ShurikenFxMsg.Remove
            };
            foreach (var change in changes)
            {
                var fx = Stick(1);
                change(fx);
                byte[] bytes = fx.Encode();
                h.Network.Host.RaisePacket(1, PacketChannel.Control, bytes);
                guest.Endpoint.InjectFromHost(PacketChannel.Control, bytes);
            }
            Assert.Equal(changes.Length, h.Host.InvalidPackets);
            Assert.Equal(changes.Length, guest.Session.InvalidPackets);
            Assert.True(ProtocolValidation.ValidateShurikenFx(new ShurikenFxMsg { Kind = ShurikenFxMsg.Stick, VisualId = 1 }));
            Assert.False(ProtocolValidation.ValidateShurikenFx(Remove(0)));
        }

        [Fact]
        public void GuestStickReplacesItsFlightAndRelaysOnlyToSameScene()
        {
            using var h = new SessionHarness(4);
            var sender = h.AddClient(1);
            var observer = h.AddClient(2);
            var elsewhere = h.AddClient(3);
            h.StartGame();
            h.Host.SetCombatScene(Scene);
            CombatSyncTests.ReportPose(h, sender, Scene);
            CombatSyncTests.ReportPose(h, observer, Scene);
            CombatSyncTests.ReportPose(h, elsewhere, 99);

            var hostFx = new List<ShurikenFxMsg>();
            var observerFx = new List<ShurikenFxMsg>();
            h.Host.ShurikenFxReceived += (id, fx) => { Assert.Equal((byte)1, id); hostFx.Add(fx); };
            h.Host.CombatAttackReceived += (_, _) => Assert.Fail("Visuals must not authorize attacks");
            observer.Session.ShurikenFxReceived += observerFx.Add;
            sender.Session.ShurikenFxReceived += _ => Assert.Fail("Echo to sender");
            elsewhere.Session.ShurikenFxReceived += _ => Assert.Fail("Relay across scenes");

            sender.Session.SendShurikenFx(Scene, new ShurikenFxMsg { VisualId = 55, X = 1f, Y = 2f, Speed = 95f, Range = 20f });
            h.Network.DeliverAll();
            var stick = Stick(55);
            sender.Session.SendShurikenFx(Scene, stick);
            stick.Owner = 3;
            h.Network.Host.RaisePacket(1, PacketChannel.Control, stick.Encode());
            h.Network.DeliverAll();
            sender.Session.SendShurikenFx(Scene, Stick(55));
            sender.Session.SendShurikenFx(Scene, Remove(99));
            sender.Session.SendShurikenFx(Scene, Remove(55));
            sender.Session.SendShurikenFx(Scene, Remove(55));
            sender.Session.SendShurikenFx(Scene, Stick(55));
            h.Network.DeliverAll();

            var expected = new[] { ShurikenFxMsg.Throw, ShurikenFxMsg.Stick, ShurikenFxMsg.Remove };
            Assert.Equal(expected, hostFx.Select(fx => fx.Kind));
            Assert.Equal(expected, observerFx.Select(fx => fx.Kind));
            Assert.All(hostFx.Concat(observerFx), fx => { Assert.Equal((byte)1, fx.Owner); Assert.Equal(55UL, fx.VisualId); });
            Assert.Equal(stick.EntityId, observerFx[1].EntityId);
            Assert.Equal(stick.AnchorAngle, observerFx[1].AnchorAngle);
            Assert.NotEqual(hostFx[1].Stamp.Connection, observerFx[1].Stamp.Connection);
        }

        [Fact]
        public void HostAndGuestCanUseTheSameVisualIdIndependently()
        {
            using var h = new SessionHarness(3);
            var sender = h.AddClient(1);
            var observer = h.AddClient(2);
            h.StartGame();
            h.Host.SetCombatScene(Scene);
            CombatSyncTests.ReportPose(h, sender, Scene);
            CombatSyncTests.ReportPose(h, observer, Scene);
            var received = new List<ShurikenFxMsg>();
            observer.Session.ShurikenFxReceived += received.Add;

            h.Host.SendShurikenFx(Scene, Stick(1));
            sender.Session.SendShurikenFx(Scene, Stick(1));
            h.Network.DeliverAll();
            h.Host.SetCombatScene(99);
            sender.Session.SendShurikenFx(Scene, Remove(1));
            h.Network.DeliverAll();

            Assert.Equal(new byte[] { 0, 1, 0, 1 }, received.Select(fx => fx.Owner));
            Assert.Equal(new[] { ShurikenFxMsg.Stick, ShurikenFxMsg.Stick, ShurikenFxMsg.Remove, ShurikenFxMsg.Remove },
                received.Select(fx => fx.Kind));
        }

        [Fact]
        public void StaleAndCrossSceneSticksAreRejectedAndTheVisualLimitIsBounded()
        {
            using var h = new SessionHarness();
            var guest = h.AddClient(1);
            h.StartGame();
            h.Host.SetCombatScene(Scene);
            CombatSyncTests.ReportPose(h, guest, Scene);
            var received = new List<ShurikenFxMsg>();
            h.Host.ShurikenFxReceived += (_, fx) => received.Add(fx);
            var outsideRange = Stick(1);
            outsideRange.X = 1f + CombatPolicy.FxMaxRange + 7f;
            guest.Session.SendShurikenFx(Scene, outsideRange);
            var wrongScene = Stick(2);
            wrongScene.Stamp = new CombatStamp(outsideRange.Stamp.Round, outsideRange.Stamp.Connection, 99,
                outsideRange.Stamp.Visit, outsideRange.Stamp.Sequence + 1, outsideRange.Stamp.TimeMs);
            h.Network.Host.RaisePacket(1, PacketChannel.Control, wrongScene.Encode());
            guest.Session.SendShurikenFx(Scene, Stick(3));
            h.Host.Tick(0.7f);
            guest.Session.Tick(0.7f);
            CombatSyncTests.ReportPose(h, guest, Scene, seq: 2);
            Assert.Empty(received);

            ulong limit = CombatPolicy.MaxKunaiVisualsPerPlayer;
            for (ulong id = 4; id < 5 + limit; id++) guest.Session.SendShurikenFx(Scene, Stick(id));
            h.Network.DeliverAll();
            Assert.Equal((int)limit, received.Count);
            Assert.Equal(3 + limit, received.Last().VisualId);
            guest.Session.SendShurikenFx(Scene, Remove(4));
            guest.Session.SendShurikenFx(Scene, Stick(5 + limit));
            h.Network.DeliverAll();
            Assert.Equal(ShurikenFxMsg.Remove, received[^2].Kind);
            Assert.Equal(5 + limit, received[^1].VisualId);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SenderLeavingSceneOrDisconnectingClearsObserverEvenWithStalePose(bool disconnect)
        {
            using var h = new SessionHarness(3);
            var sender = h.AddClient(1);
            var observer = h.AddClient(2);
            h.StartGame();
            h.Host.SetCombatScene(Scene);
            CombatSyncTests.ReportPose(h, sender, Scene);
            CombatSyncTests.ReportPose(h, observer, Scene);
            var hostFx = new List<ShurikenFxMsg>();
            var observerFx = new List<ShurikenFxMsg>();
            h.Host.ShurikenFxReceived += (_, fx) => hostFx.Add(fx);
            observer.Session.ShurikenFxReceived += observerFx.Add;
            sender.Session.SendShurikenFx(Scene, Stick(12));
            h.Network.DeliverAll();
            h.TickAll(0.7f, 1);

            if (disconnect) h.Network.DisconnectClient(1, DisconnectReasonCode.TransportClosed);
            else sender.Session.SetCombatScene(0);
            h.Network.DeliverAll();

            foreach (var fx in new[] { hostFx.Last(), observerFx.Last() })
            {
                Assert.Equal(12UL, fx.VisualId);
                Assert.Equal((byte)1, fx.Owner);
                Assert.Equal(ShurikenFxMsg.Remove, fx.Kind);
            }
            Assert.Equal(2, hostFx.Count);
            Assert.Equal(2, observerFx.Count);
        }

        [Fact]
        public void DelayedRemovalClearsCurrentVisualButCannotCrossRecipientVisits()
        {
            using var h = new SessionHarness();
            var guest = h.AddClient(1);
            h.StartGame();
            h.Host.SetCombatScene(Scene);
            CombatSyncTests.ReportPose(h, guest, Scene);
            var received = new List<ShurikenFxMsg>();
            guest.Session.ShurikenFxReceived += received.Add;
            h.Host.SendShurikenFx(Scene, Stick(1));
            h.Network.DeliverAll();
            h.Host.SendShurikenFx(Scene, Remove(1));
            guest.Session.Tick(0.8f);
            h.Network.DeliverAll();
            Assert.Equal(ShurikenFxMsg.Remove, received.Last().Kind);
            Assert.Equal(2, received.Count);

            // The next removal was addressed to the old visit even though the player returns to the same scene.
            h.Host.SendShurikenFx(Scene, Stick(2));
            h.Network.DeliverAll();
            h.Host.SendShurikenFx(Scene, Remove(2));
            guest.Session.SetCombatScene(0);
            guest.Session.SetCombatScene(Scene);
            h.Network.DeliverAll();
            Assert.DoesNotContain(received, fx => fx.Kind == ShurikenFxMsg.Remove && fx.VisualId == 2);
        }
    }
}
