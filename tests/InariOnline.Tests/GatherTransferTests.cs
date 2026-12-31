using System;
using System.Collections.Generic;
using System.Linq;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class GatherTransferTests
    {
        private const string Scene = "Scene_B";

        [Theory]
        [InlineData(GatherLanding.ArrivedTarget, GatherResolveReason.Accepted, 105f, 180f)]
        [InlineData(GatherLanding.FallbackSpawn, GatherResolveReason.FallbackSpawn, 0f, 0f)]
        [InlineData(GatherLanding.Failed, GatherResolveReason.Failed, 0f, 0f)]
        public void HostProxyWaitsForTheCurrentGuestReceiptAndReportsActualLanding(
            GatherLanding landing, byte reason, float actualX, float actualY)
        {
            using var h = new SessionHarness(maxPlayers: 3);
            var responder = h.AddClient(1);
            var observer = h.AddClient(2);
            h.StartGame("Scene_A");
            var tracker = new GatherTransferTracker();
            var positions = new List<float>();
            var results = new List<GatherResolvedMsg>();
            var commands = new List<GatherTeleportMsg>();
            responder.Session.GatherTeleportReceived += commands.Add;
            observer.Session.GatherResolvedReceived += results.Add;
            h.Host.AvatarStateReceived += (player, pose) =>
            {
                if (player == 1 && tracker.TryApplyPose(player, pose.Seq)) positions.Add(pose.PosX);
            };
            h.Host.GatherArrivalReceived += (player, receipt) =>
            {
                var result = tracker.Receive(player, receipt, 2f);
                if (result == null) return;
                if (result.Teleported) positions.Add(result.X);
                h.Host.SendControl(2, result.Encode());
            };

            void SendPose(ushort sequence, string scene, float x) => responder.Session.SendCombatAvatar(new AvatarStateMsg
            {
                Seq = sequence, SceneName = scene, SceneHash = Crc32.ComputeUtf8(scene),
                Flags = AvatarStateMsg.FlagVisible, Hp = 10, PosX = x
            });

            SendPose(65534, "Scene_A", -40f);
            h.Network.DeliverAll();
            var command = tracker.Begin(1, h.Host.RoundId, 300, Scene, 100f, 200f, 0f);
            h.Host.SendControl(1, command.Encode());
            SendPose(65535, Scene, 100f);
            h.Network.DeliverAll();
            Assert.Equal(command.TransferId, Assert.Single(commands).TransferId);
            Assert.Equal(new[] { -40f }, positions);
            Assert.Empty(results);

            var receipt = new GatherArrivalMsg
            {
                RoundId = h.Host.RoundId, TransferId = command.TransferId, Landing = landing,
                SceneName = landing == GatherLanding.Failed ? string.Empty : Scene,
                AvatarSequence = 0, X = actualX, Y = actualY
            };
            observer.Session.SendControl(receipt.Encode()); // 当前回合的另一个连接不能确认 P1 的传送。
            h.Network.DeliverAll();
            Assert.Empty(results);

            responder.Session.SendControl(receipt.Encode());
            responder.Session.SendControl(receipt.Encode());
            h.Network.DeliverAll();
            var completed = Assert.Single(results);
            Assert.Equal(300u, completed.InviteId);
            Assert.Equal((byte)1, completed.Responder);
            Assert.Equal(reason, completed.Reason);
            Assert.Equal(receipt.SceneName, completed.SceneName);
            Assert.Equal(actualX, completed.X);
            Assert.Equal(actualY, completed.Y);
            Assert.Equal(landing != GatherLanding.Failed, completed.Teleported);
            Assert.False(tracker.IsPending(1));

            if (completed.Teleported)
            {
                Assert.Equal(new[] { -40f, actualX }, positions);
                Assert.False(tracker.CanApplyPose(1, 65535));
            }
            else Assert.Equal(new[] { -40f }, positions);
            SendPose(0, Scene, actualX + 1f);
            h.Network.DeliverAll();
            Assert.Equal(actualX + 1f, positions.Last());
        }

        [Fact]
        public void InvalidOrLateReceiptsConvergeOnTimeoutAndDoNotBlockAnotherTransfer()
        {
            var tracker = new GatherTransferTracker();
            var command = tracker.Begin(1, 8, 0, Scene, 100f, 200f, 10f);
            Assert.Null(tracker.Begin(1, 8, 4, Scene, 100f, 200f, 10f));
            var receipt = new GatherArrivalMsg
            {
                RoundId = 7, TransferId = command.TransferId, Landing = GatherLanding.ArrivedTarget,
                SceneName = Scene, X = 104f, Y = 200f
            };
            Assert.Null(tracker.Receive(1, receipt, 11f));
            receipt.RoundId = 8;
            receipt.SceneName = "Scene_A";
            Assert.Null(tracker.Receive(1, receipt, 12f));
            receipt.SceneName = Scene;
            receipt.X = 900f;
            Assert.Null(tracker.Receive(1, receipt, 13f));
            receipt.X = 104f;

            float deadline = 10f + GatherTransferTracker.ReceiptTimeoutSeconds;
            Assert.Null(tracker.Poll(1, deadline - 0.01f));
            Assert.Null(tracker.Receive(1, receipt, deadline));
            var timeout = tracker.Poll(1, deadline);
            Assert.Equal(GatherResolveReason.TimedOut, timeout.Reason);
            Assert.Equal(0u, timeout.InviteId);
            Assert.False(timeout.Teleported);
            Assert.Equal(string.Empty, timeout.SceneName);
            Assert.True(tracker.TryApplyPose(1, 0));
            Assert.Null(tracker.Poll(1, deadline));

            var next = tracker.Begin(1, 8, 0, Scene, 100f, 200f, deadline);
            Assert.NotEqual(command.TransferId, next.TransferId);
            Assert.Null(tracker.Receive(1, receipt, deadline + 1f));
            receipt.TransferId = next.TransferId;
            Assert.Equal(GatherResolveReason.GoToBoss, tracker.Receive(1, receipt, deadline + 1f).Reason);

            tracker.Begin(1, 8, 4, Scene, 100f, 200f, deadline + 2f);
            Assert.Equal(GatherResolveReason.Failed, tracker.RemovePlayer(1).Reason);
            tracker.Begin(1, 8, 7, Scene, 100f, 200f, deadline + 3f);
            tracker.Reset();
            Assert.False(tracker.IsPending(1));
            Assert.True(tracker.TryApplyPose(1, 0));
        }

        [Fact]
        public void GatherPacketsAreDispatchedOnlyInTheirRoundAndDirection()
        {
            using var h = new SessionHarness();
            var guest = h.AddClient(1);
            int invites = 0, starts = 0, commands = 0, receipts = 0, results = 0, responses = 0;
            guest.Session.GatherInviteReceived += _ => invites++;
            guest.Session.GatherStartedReceived += _ => starts++;
            guest.Session.GatherTeleportReceived += _ => commands++;
            guest.Session.GatherResolvedReceived += _ => results++;
            h.Host.GatherArrivalReceived += (_, _) => receipts++;
            h.Host.GatherResponded += (_, _) => responses++;
            h.StartGame();
            uint oldRound = h.Host.RoundId;

            void Send(uint round)
            {
                h.Host.SendControl(1, new GatherInviteMsg { RoundId = round, InviteId = 1, RemainingMs = 15000 }.Encode());
                h.Host.SendControl(1, new GatherStartedMsg { RoundId = round, InviteId = 2, Recipients = 1 }.Encode());
                h.Host.SendControl(1, new GatherTeleportMsg { RoundId = round, TransferId = 2, SceneName = Scene }.Encode());
                h.Host.SendControl(1, new GatherResolvedMsg
                {
                    RoundId = round, InviteId = 1, Responder = byte.MaxValue, Reason = GatherResolveReason.Completed
                }.Encode());
                guest.Session.SendControl(new GatherArrivalMsg { RoundId = round, TransferId = 2 }.Encode());
                guest.Session.SendControl(new GatherResponseMsg { RoundId = round, InviteId = 1 }.Encode());
                h.Network.DeliverAll();
            }

            Assert.True(h.Host.SuspendSessionToLobby("next round"));
            h.Network.DeliverAll();
            Send(oldRound);
            h.StartGame();
            Send(oldRound);
            Assert.Equal((0, 0, 0, 0, 0, 0), (invites, starts, commands, receipts, results, responses));
            Send(h.Host.RoundId);
            Assert.Equal((1, 1, 1, 1, 1, 1), (invites, starts, commands, receipts, results, responses));

            guest.Session.SendControl(new GatherTeleportMsg { RoundId = h.Host.RoundId, TransferId = 3, SceneName = Scene }.Encode());
            h.Host.SendControl(1, new GatherArrivalMsg { RoundId = h.Host.RoundId, TransferId = 3 }.Encode());
            h.Network.DeliverAll();
            Assert.Equal(1, commands);
            Assert.Equal(1, receipts);
        }

        [Fact]
        public void V27GatherLayoutsRoundTripAndRejectMalformedPayloads()
        {
            const uint round = 0x01020304, invite = 0x11121314;
            const ulong transfer = 0x05060708090A0B0C;
            var started = new GatherStartedMsg { RoundId = round, InviteId = invite, Recipients = 1 }.Encode();
            var command = new GatherTeleportMsg { RoundId = round, InviteId = invite, TransferId = transfer, SceneName = "B", X = 1f, Y = -2f }.Encode();
            var receipt = new GatherArrivalMsg
            {
                RoundId = round, TransferId = transfer, SceneName = "B", Landing = GatherLanding.FallbackSpawn,
                AvatarSequence = 0x1516, X = 1f, Y = -2f
            }.Encode();
            Assert.Equal(new byte[] { 0x80, 4, 3, 2, 1, 0x14, 0x13, 0x12, 0x11, 1 }, started);
            Assert.Equal(new byte[] { 0x7E, 4, 3, 2, 1, 12, 11, 10, 9, 8, 7, 6, 5, 0x14, 0x13, 0x12, 0x11,
                1, 0, (byte)'B', 0, 0, 0x80, 0x3F, 0, 0, 0, 0xC0 }, command);
            Assert.Equal(new byte[] { 0x7F, 4, 3, 2, 1, 12, 11, 10, 9, 8, 7, 6, 5, 2, 0x16, 0x15,
                1, 0, (byte)'B', 0, 0, 0x80, 0x3F, 0, 0, 0, 0xC0 }, receipt);
            Assert.True(GatherStartedMsg.TryDecode(Body(started), out var decodedStart));
            Assert.Equal((byte)1, decodedStart.Recipients);
            Assert.True(GatherTeleportMsg.TryDecode(Body(command), out var decodedCommand));
            Assert.Equal(transfer, decodedCommand.TransferId);
            Assert.Equal(invite, decodedCommand.InviteId);
            Assert.True(GatherArrivalMsg.TryDecode(Body(receipt), out var decodedReceipt));
            Assert.Equal(GatherLanding.FallbackSpawn, decodedReceipt.Landing);
            Assert.Equal((ushort)0x1516, decodedReceipt.AvatarSequence);
            Assert.Equal(-2f, decodedReceipt.Y);
            AssertExactBody(started, r => GatherStartedMsg.TryDecode(r, out _));
            AssertExactBody(command, r => GatherTeleportMsg.TryDecode(r, out _));
            AssertExactBody(receipt, r => GatherArrivalMsg.TryDecode(r, out _));

            started[9] = ProtocolConstants.MaxPlayers;
            Assert.False(GatherStartedMsg.TryDecode(Body(started), out _));
            receipt[13] = 3;
            Assert.False(GatherArrivalMsg.TryDecode(Body(receipt), out _));
            receipt[13] = 0;
            Assert.False(GatherArrivalMsg.TryDecode(Body(receipt), out _));
            Assert.False(GatherTeleportMsg.TryDecode(Body(new GatherTeleportMsg
                { RoundId = round, TransferId = transfer, SceneName = "B", X = float.NaN }.Encode()), out _));
            Assert.False(GatherTeleportMsg.TryDecode(Body(new GatherTeleportMsg
                { RoundId = round, TransferId = transfer, SceneName = "../B" }.Encode()), out _));
            Assert.False(GatherResolvedMsg.TryDecode(Body(new GatherResolvedMsg
            {
                RoundId = round, InviteId = invite, Responder = 1, Accepted = true, Teleported = true,
                Reason = GatherResolveReason.Failed, SceneName = Scene, X = 3f
            }.Encode()), out _));
            Assert.False(GatherResolvedMsg.TryDecode(Body(new GatherResolvedMsg
            {
                RoundId = round, InviteId = invite, Responder = 1, Reason = GatherResolveReason.Completed
            }.Encode()), out _));
            Assert.False(GatherInviteMsg.TryDecode(Body(new byte[] { 0x61, 9, 0, 0, 0, 7, 1, 0x98, 0x3A }), out _));
        }

        private static PacketReader Body(byte[] packet) => new PacketReader(packet, 1, packet.Length - 1);

        private static void AssertExactBody(byte[] packet, Func<PacketReader, bool> decode)
        {
            for (int length = 0; length < packet.Length - 1; length++)
                Assert.False(decode(new PacketReader(packet, 1, length)));
            Assert.False(decode(Body(packet.Append((byte)0).ToArray())));
        }
    }
}
