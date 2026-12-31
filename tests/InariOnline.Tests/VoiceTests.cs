using System;
using System.Collections.Generic;
using System.Linq;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using Xunit;

namespace InariOnline.Tests
{
    public class VoiceTests
    {
        [Fact]
        public void VoicePacket_Codec_RoundTrip_And_Rejects_Bad_Headers()
        {
            var payload = Enumerable.Range(0, 128).Select(i => (byte)i).ToArray();
            var msg = new VoicePacket { Kind = 1, Flags = VoiceConstants.FlagStart, Sender = 0, StreamId = 0xAABBCCDD, FrameId = 0x1122334455667788UL, Seq = 42, FragIndex = 1, FragCount = 3, Payload = payload };
            var bytes = msg.Encode();
            Assert.Equal(VoiceConstants.HeaderBytes + payload.Length, bytes.Length);
            Assert.True(VoicePacket.TryDecode(bytes, 0, bytes.Length, out var d));
            Assert.Equal((byte)1, d.Kind);
            Assert.Equal(VoiceConstants.FlagStart, d.Flags);
            Assert.Equal(0x1122334455667788UL, d.FrameId);
            Assert.Equal(0xAABBCCDDu, d.StreamId);
            Assert.Equal(new byte[] { 0xDD, 0xCC, 0xBB, 0xAA }, bytes[20..24]);
            Assert.Equal((ushort)42, d.Seq);
            Assert.Equal((ushort)1, d.FragIndex);
            Assert.Equal((ushort)3, d.FragCount);
            Assert.Equal(payload, d.Payload);

            // 长度不符 / 截断 / 版本不符 / frag 越界 / kind0 多分片 都必须失败
            Assert.False(VoicePacket.TryDecode(bytes, 0, bytes.Length - 1, out _));
            Assert.False(VoicePacket.TryDecode(bytes, 0, VoiceConstants.HeaderBytes - 1, out _));
            var badVer = (byte[])bytes.Clone(); badVer[0] = 1;
            Assert.False(VoicePacket.TryDecode(badVer, 0, badVer.Length, out _));
            var badFrag = (byte[])bytes.Clone(); badFrag[14] = 3;
            Assert.False(VoicePacket.TryDecode(badFrag, 0, badFrag.Length, out _));
            var badCount = (byte[])bytes.Clone(); badCount[16] = 0;
            Assert.False(VoicePacket.TryDecode(badCount, 0, badCount.Length, out _));
            var badKind0 = new VoicePacket { StreamId = 1, Kind = 0, FragIndex = 0, FragCount = 2, Payload = new byte[1] }.Encode();
            Assert.False(VoicePacket.TryDecode(badKind0, 0, badKind0.Length, out _));
            var badStream = (byte[])bytes.Clone();
            Array.Clear(badStream, 20, 4);
            Assert.False(VoicePacket.TryDecode(badStream, 0, badStream.Length, out _));
        }

        [Fact]
        public void VoiceCodec_Fragments_Large_Frame_And_Receiver_Reassembles()
        {
            var big = new byte[2100];
            for (int i = 0; i < big.Length; i++) big[i] = (byte)(i * 13 + 7);
            var encoded = new List<byte[]>();
            Assert.True(VoiceCodec.Fragment(big, big.Length, 7UL, 3, 0, 1, 1, encoded));
            Assert.Equal(3, encoded.Count);

            var rx = new VoiceReceiver { TargetDelayMs = 80 };
            long now = 1000;
            // 乱序送入分片
            rx.OnPacket(VoicePacket.TryDecode(encoded[2], 0, encoded[2].Length, out var p2) ? p2 : null, now);
            rx.OnPacket(VoicePacket.TryDecode(encoded[0], 0, encoded[0].Length, out var p0) ? p0 : null, now);
            Assert.Equal(0, rx.QueueCount);
            rx.OnPacket(VoicePacket.TryDecode(encoded[1], 0, encoded[1].Length, out var p1) ? p1 : null, now);
            Assert.Equal(1, rx.QueueCount);

            var output = new List<VoiceFrameData>();
            rx.Tick(now + 79, output);
            Assert.Empty(output);
            rx.Tick(now + 80, output);
            Assert.Single(output);
            Assert.Equal((ushort)3, output[0].Seq);
            Assert.Equal(7UL, output[0].FrameId);
            Assert.Equal(big, output[0].Payload);
        }

        [Fact]
        public void Receiver_Drops_Incomplete_Fragments_After_Timeout()
        {
            var payload = new byte[1500];
            var encoded = new List<byte[]>();
            Assert.True(VoiceCodec.Fragment(payload, payload.Length, 1UL, 1, 0, 1, 1, encoded));
            Assert.Equal(2, encoded.Count);
            var rx = new VoiceReceiver();
            Send(rx, 0, 10, 0);
            VoicePacket.TryDecode(encoded[0], 0, encoded[0].Length, out var p0);
            rx.OnPacket(p0, 10);
            Assert.Equal(1, rx.PendingFragments);
            Send(rx, 2, 20, 40);
            var output = new List<VoiceFrameData>();
            rx.Tick(80, output);
            Assert.Equal((ushort)0, Assert.Single(output).Seq);
            output.Clear();
            rx.Tick(111, output);
            Assert.Equal(0, rx.PendingFragments);
            Assert.Empty(output);
            Assert.True(rx.FragmentsDropped >= 1);
            rx.Tick(250, output);
            Assert.Equal((ushort)2, Assert.Single(output).Seq);
            VoicePacket.TryDecode(encoded[1], 0, encoded[1].Length, out var lateFragment);
            rx.OnPacket(lateFragment, 255);
            Assert.Equal(0, rx.PendingFragments);
        }

        [Fact]
        public void Receiver_Outputs_In_Seq_Order_With_Jitter_Target_And_Skips_Lost_Frame()
        {
            var rx = new VoiceReceiver { TargetDelayMs = 80 };
            long t0 = 5000;
            // 乱序到达 2,0,1
            Send(rx, 2, 2, t0);
            Send(rx, 0, 0, t0);
            Send(rx, 1, 1, t0);
            var output = new List<VoiceFrameData>();
            rx.Tick(t0 + 79, output);
            Assert.Empty(output);
            rx.Tick(t0 + 80, output);
            Assert.Single(output);
            Assert.Equal((ushort)0, output[0].Seq);
            output.Clear();
            rx.Tick(t0 + 100, output);
            Assert.Single(output);
            Assert.Equal((ushort)1, output[0].Seq);
            output.Clear();
            rx.Tick(t0 + 120, output);
            Assert.Single(output);
            Assert.Equal((ushort)2, output[0].Seq);

            // 丢帧：收到 seq 4 而 nextSeq=3。队列曾空闲后重新到达，超过 80ms 的缺口直接跳到 4 继续播放
            Send(rx, 4, 4, t0 + 200);
            output.Clear();
            rx.Tick(t0 + 280, output);
            Assert.Single(output);
            Assert.Equal((ushort)4, output[0].Seq);

            // 连续流中的缺口：nextSeq=5，收到 seq 6 后先等 80ms，超过后才跳到 6
            Send(rx, 6, 6, t0 + 300);
            output.Clear();
            rx.Tick(t0 + 300, output);
            Assert.Empty(output);

            // 重复帧被丢弃
            Send(rx, 4, 4, t0 + 400);
            Assert.True(rx.FramesDropped >= 1);
        }

        private static void Send(VoiceReceiver rx, ushort seq, int marker, long now)
        {
            var p = new VoicePacket { Sender = 1, StreamId = 1, FrameId = seq, Seq = seq, Payload = new byte[] { (byte)marker } };
            rx.OnPacket(p, now);
        }

        [Fact]
        public void Router_Rewrites_Sender_From_PeerId_And_RateLimits()
        {
            var router = new VoiceRouter();
            var pkt = new VoicePacket { Sender = 3, StreamId = 10, FrameId = 1, Seq = 0, Payload = new byte[] { 9 } }.Encode();
            Assert.True(router.RouteFromGuest(1, 10, pkt, 0, pkt.Length, 1000, out var rewritten));
            Assert.Equal((byte)1, rewritten[3]); // 伪造的 sender=3 被覆盖为隧道身份 P1
            Assert.Equal(pkt.Length, rewritten.Length);

            // 非法包被拒绝
            Assert.False(router.RouteFromGuest(1, 10, new byte[] { 1, 2, 3 }, 0, 3, 1000, out _));
            Assert.False(router.RouteFromGuest(1, 11, pkt, 0, pkt.Length, 1000, out _));
            Assert.True(router.DroppedInvalid >= 1);

            // 同一毫秒内超速包被丢弃（令牌桶容量 120）
            int ok = 1;
            for (int i = 0; i < 300; i++)
            {
                if (router.RouteFromGuest(1, 10, pkt, 0, pkt.Length, 1000, out _)) ok++;
            }
            Assert.Equal(VoiceConstants.MaxPacketsPerSecond, ok);
            Assert.True(router.DroppedRate > 0);
            router.RemovePeer(1);
            Assert.True(router.RouteFromGuest(1, 10, pkt, 0, pkt.Length, 1000, out _));
        }

        [Fact]
        public void Sessions_Route_Voice_Through_Host_With_Sender_Enforcement()
        {
            using var h = new SessionHarness(maxPlayers: 3);
            var c1 = h.AddClient(1);
            var c2 = h.AddClient(2);
            c1.Session.SetReady(true);
            c2.Session.SetReady(true);
            h.Network.DeliverAll();
            h.StartGame("VoiceScene");

            var hostGot = new List<(byte Pid, byte[] Data)>();
            h.Host.VoicePacketReceived += (pid, data) => hostGot.Add((pid, data));
            byte[] c1Got = null; byte[] c2Got = null;
            c1.Session.VoiceReceived += d => c1Got = d;
            c2.Session.VoiceReceived += d => c2Got = d;

            // 客人 1 伪造 sender=3 发送语音；会话层按连接身份 pid=1 交给路由
            var spoof = new VoicePacket { Sender = 3, StreamId = 10, FrameId = 1, Seq = 0, Flags = VoiceConstants.FlagStart, Payload = new byte[] { 1, 2, 3 } }.Encode();
            c1.Session.SendVoice(spoof);
            h.Network.DeliverAll();
            Assert.Single(hostGot);
            Assert.Equal((byte)1, hostGot[0].Pid);
            Assert.True(c1.Session.VoicePacketsSent >= 1);

            var router = new VoiceRouter();
            Assert.True(router.RouteFromGuest(hostGot[0].Pid, 10, hostGot[0].Data, 0, hostGot[0].Data.Length, 0, out var rewritten));
            h.Host.BroadcastVoiceExcept(1, rewritten, 0, rewritten.Length);
            h.Network.DeliverAll();
            Assert.Null(c1Got); // 不回发给发送者
            Assert.NotNull(c2Got);
            Assert.Equal((byte)1, c2Got[3]); // 其他客人收到 sender=1
            Assert.Equal(1, h.Host.VoicePacketsSent);

            // 房主自己的语音广播给所有客人（sender=0）
            var hostVoice = new VoicePacket { Sender = 0, StreamId = 3, FrameId = 9, Seq = 0, Payload = new byte[] { 7 } }.Encode();
            h.Host.BroadcastVoiceExcept(255, hostVoice, 0, hostVoice.Length);
            h.Network.DeliverAll();
            Assert.NotNull(c1Got);
            Assert.Equal((byte)0, c1Got[3]);
            Assert.Equal((byte)0, c2Got[3]);
            Assert.All(h.Network.VoiceDeliveries, delivery => Assert.Equal(PacketDelivery.UnreliableSequenced, delivery));

            h.Network.VoiceDeliveries.Clear();
            var large = Enumerable.Repeat((byte)0x42, 1801).ToArray();
            var fragments = new List<byte[]>();
            Assert.True(VoiceCodec.Fragment(large, large.Length, 2, 1, 0, 3, 10, fragments));
            hostGot.Clear();
            foreach (var fragment in fragments) c1.Session.SendVoice(fragment);
            h.Network.DeliverAll();
            Assert.Equal(fragments.Count, hostGot.Count);
            var receive = new VoiceReceiveSession<TestPlayback>();
            receive.SetPeer(new VoicePeerInfo(1, 10, 111));
            receive.SetEnabled(true);
            c2.Session.VoiceReceived += data => Assert.True(receive.Receive(2, data, 1000, 80, out _));
            foreach (var (pid, data) in hostGot.AsEnumerable().Reverse())
            {
                Assert.True(router.RouteFromGuest(pid, 10, data, 0, data.Length, 1000, out rewritten));
                h.Host.BroadcastVoiceExcept(pid, rewritten, 0, rewritten.Length);
            }
            h.Network.DeliverAll();
            Assert.Equal(fragments.Count * 2, h.Network.VoiceDeliveries.Count);
            Assert.All(h.Network.VoiceDeliveries, delivery => Assert.Equal(PacketDelivery.ReliableUnordered, delivery));
            var decoded = new List<byte[]>();
            receive.Tick(1080, (_, data) => decoded.Add(data));
            Assert.Equal(large, Assert.Single(decoded));

            // 超长语音包：客户端发送入口拒绝，房主端也拒绝绕过入口直接注入的超长包
            long sentBefore = c1.Session.VoicePacketsSent;
            c1.Session.SendVoice(new byte[VoiceConstants.MaxPacketBytes + 1]);
            Assert.Equal(sentBefore, c1.Session.VoicePacketsSent);
            long before = h.Host.InvalidPackets;
            c1.Endpoint.Send(0, PacketChannel.Voice, PacketDelivery.UnreliableSequenced, new byte[VoiceConstants.MaxPacketBytes + 1]);
            h.Network.DeliverAll();
            Assert.True(h.Host.InvalidPackets > before);
        }

        [Fact]
        public void Disabled_Receive_Clears_Queued_Audio_And_Never_Calls_Playback()
        {
            var receive = new VoiceReceiveSession<TestPlayback>();
            receive.SetPeer(new VoicePeerInfo(2, 10, 222));
            var peer = receive.GetPeer(2);
            var first = Encode(2, 10, 0, 7);
            void NoPlayback(VoicePeer<TestPlayback> _, byte[] __) => Assert.Fail("disabled voice reached the decoder");

            Assert.False(receive.Receive(1, first, 0, 40, out _));
            receive.Tick(100, NoPlayback);
            Assert.False(peer.HasReceiver);

            receive.SetEnabled(true);
            Assert.True(receive.Receive(1, first, 100, 40, out _));
            var playback = new TestPlayback();
            receive.Tick(140, (p, _) => p.Playback = playback);
            Assert.Same(playback, peer.Playback);
            Assert.True(peer.IsSpeaking(140));

            var big = new byte[1000];
            var fragments = new List<byte[]>();
            Assert.True(VoiceCodec.Fragment(big, big.Length, 1, 1, 0, 2, 10, fragments));
            Assert.True(receive.Receive(1, fragments[0], 160, 40, out _));
            Assert.True(receive.Receive(1, Encode(2, 10, 2, 8), 160, 40, out _));
            receive.SetEnabled(false);
            Assert.Null(peer.Playback);
            Assert.Equal(1, playback.DisposeCount);
            Assert.False(peer.HasReceiver);
            Assert.False(peer.IsSpeaking(160));
            Assert.False(receive.Receive(1, fragments[1], 170, 40, out _));
            receive.Tick(300, NoPlayback);

            receive.SetEnabled(true);
            Assert.False(receive.Receive(1, fragments[1], 301, 40, out _));
            Assert.True(receive.Receive(1, Encode(2, 10, 3, 9), 301, 40, out _));
            var decoded = new List<byte[]>();
            receive.Tick(341, (_, data) => decoded.Add(data));
            Assert.Equal(new byte[] { 9 }, Assert.Single(decoded));
        }

        [Fact]
        public void Slot_Reuse_Rejects_Late_And_Mixed_Fragments_And_Clears_Playback()
        {
            var receive = new VoiceReceiveSession<TestPlayback>();
            receive.SetPeer(new VoicePeerInfo(2, 10, 222));
            receive.SetEnabled(true);
            var oldPeer = receive.GetPeer(2);
            Assert.True(receive.Receive(1, Encode(2, 10, 50, 1), 0, 40, out _));
            var playback = new TestPlayback();
            receive.Tick(40, (p, _) => p.Playback = playback);
            Assert.True(oldPeer.IsSpeaking(40));
            var oldPayload = Enumerable.Repeat((byte)1, 1000).ToArray();
            var oldFragments = new List<byte[]>();
            Assert.True(VoiceCodec.Fragment(oldPayload, oldPayload.Length, 51, 51, 0, 2, 10, oldFragments));
            Assert.True(receive.Receive(1, oldFragments[0], 50, 40, out _));
            Assert.True(receive.RemovePeer(2, 222));
            Assert.Null(receive.GetPeer(2));
            Assert.False(oldPeer.IsSpeaking(50));
            Assert.False(oldPeer.HasReceiver);
            Assert.Equal(1, playback.DisposeCount);
            Assert.False(receive.Receive(1, oldFragments[1], 60, 40, out _));

            var newPayload = Enumerable.Repeat((byte)2, 1000).ToArray();
            var newFragments = new List<byte[]>();
            Assert.True(VoiceCodec.Fragment(newPayload, newPayload.Length, 51, 51, 0, 2, 11, newFragments));
            receive.SetPeer(new VoicePeerInfo(2, 11, 333));
            Assert.False(receive.RemovePeer(2, 222));
            Assert.True(receive.Receive(1, newFragments[0], 60, 40, out _));
            Assert.False(receive.Receive(1, oldFragments[1], 61, 40, out _));
            Assert.True(receive.Receive(1, newFragments[1], 62, 40, out _));
            var decoded = new List<byte[]>();
            receive.Tick(102, (_, data) => decoded.Add(data));
            Assert.Equal(newPayload, Assert.Single(decoded));

            // 同槽的新流可以从 seq=0 重新开始，即使是同一个 SteamID 重连。
            receive.SetPeer(new VoicePeerInfo(2, 12, 333));
            Assert.True(receive.Receive(1, Encode(2, 12, 0, 3), 120, 40, out _));
            decoded.Clear();
            receive.Tick(160, (_, data) => decoded.Add(data));
            Assert.Equal(new byte[] { 3 }, Assert.Single(decoded));
        }

        [Fact]
        public void Preferences_Follow_SteamId_Or_The_Current_Unresolved_Stream()
        {
            var receive = new VoiceReceiveSession<TestPlayback>();
            const ulong steamId = 76561190000000012;
            receive.SetPeer(new VoicePeerInfo(2, 1, steamId));
            string key = receive.GetPeer(2).PreferenceKey;
            Assert.Equal("76561190000000012", key);
            receive.ApplyRoster(new VoiceRoster(new[] { new VoicePeerInfo(3, 2, steamId), new VoicePeerInfo(2, 3, 123) }));
            Assert.Equal(key, receive.GetPeer(3).PreferenceKey);
            Assert.NotEqual(key, receive.GetPeer(2).PreferenceKey);

            var unknown = new VoicePeerInfo(2, 4, 0);
            receive.SetPeer(unknown);
            var temp = receive.GetPeer(2).TemporaryPreference;
            Assert.Null(receive.GetPeer(2).PreferenceKey);
            temp.Muted = true;
            temp.Volume = 0.2f;
            receive.ApplyRoster(new VoiceRoster(new[] { unknown }));
            Assert.Same(temp, receive.GetPeer(2).TemporaryPreference);
            Assert.Null(receive.GetPeer(3));
            receive.SetPeer(new VoicePeerInfo(2, 5, 0));
            Assert.False(receive.GetPeer(2).TemporaryPreference.Muted);
            Assert.Equal(1f, receive.GetPeer(2).TemporaryPreference.Volume);
        }

        [Fact]
        public void Roster_Control_Updates_Identity_And_Round_End_Clears_Queued_Frames()
        {
            using var h = new SessionHarness(maxPlayers: 3);
            var client = h.AddClient(1);
            h.StartGame();
            var receive = new VoiceReceiveSession<TestPlayback>();
            client.Session.VoiceRosterReceived += receive.ApplyRoster;
            client.Session.StateChanged += state =>
            {
                if (state == SessionState.Lobby || state == SessionState.Closed) receive.Reset();
            };
            var identity = new VoicePeerInfo(2, 0x01020304, 0x05060708090A0B0CUL);
            var roster = new VoiceRoster(new[] { identity }).Encode();
            Assert.Equal(new byte[] { 0x78, 1, 2, 4, 3, 2, 1, 12, 11, 10, 9, 8, 7, 6, 5 }, roster);
            h.Host.SendControl(1, roster);
            h.Network.DeliverAll();
            Assert.Equal(identity, receive.GetPeer(2).Info);
            Assert.False(VoiceRoster.TryDecode(new PacketReader(roster, 1, roster.Length - 2), out _));
            var duplicate = new VoiceRoster(new[] { identity, identity }).Encode();
            Assert.False(VoiceRoster.TryDecode(new PacketReader(duplicate, 1, duplicate.Length - 1), out _));

            receive.SetEnabled(true);
            Assert.True(receive.Receive(1, Encode(2, identity.StreamId, 0, 7), 0, 40, out _));
            var playback = new TestPlayback();
            receive.Tick(40, (p, _) => p.Playback = playback);
            Assert.True(receive.Receive(1, Encode(2, identity.StreamId, 1, 8), 45, 40, out _));
            Assert.True(h.Host.SuspendSessionToLobby("round ended"));
            h.Network.DeliverAll();
            Assert.Equal(1, playback.DisposeCount);
            Assert.Null(receive.GetPeer(2));

            const uint nextRoundStream = 0x01020305;
            h.Host.SendControl(1, new VoiceRoster(new[] { new VoicePeerInfo(2, nextRoundStream, identity.SteamId) }).Encode());
            h.StartGame();
            receive.SetEnabled(true);
            Assert.False(receive.Receive(1, Encode(2, identity.StreamId, 1, 8), 50, 40, out _));
            Assert.True(receive.Receive(1, Encode(2, nextRoundStream, 0, 9), 50, 40, out _));
            var decoded = new List<byte[]>();
            receive.Tick(90, (_, data) => decoded.Add(data));
            Assert.Equal(new byte[] { 9 }, Assert.Single(decoded));
        }

        [Theory]
        [InlineData(1)] // v18 及更早的游戏会话握手值。
        [InlineData(18)]
        [InlineData(19)]
        [InlineData(20)]
        [InlineData(21)]
        [InlineData(22)]
        [InlineData(23)]
        [InlineData(24)]
        [InlineData(26)]
        public void Older_Protocol_Is_Rejected(byte version)
        {
            Assert.Equal((byte)27, ProtocolConstants.Version);
            using var h = new SessionHarness();
            var client = h.AddClient(1, options => options.ProtocolVersion = version);
            Assert.Equal(SessionState.Closed, client.Session.State);
            Assert.Contains("VersionMismatch", Assert.Single(client.Game.Ended).Message);
        }

        [Fact]
        public void Pcm_Buffer_Is_Bounded_Fades_To_Silence_And_Closes_Immediately()
        {
            var buffer = new VoicePcmBuffer(1000, 2000);
            var pcm = new byte[2000];
            for (int i = 1; i < pcm.Length; i += 2) pcm[i] = 0x40;
            buffer.Enqueue(pcm, pcm.Length);
            var stereo = new float[2400];
            buffer.Read(stereo, channels: 2, gain: 1f);
            Assert.InRange(stereo[0], 0.04f, 0.06f);
            Assert.Equal(stereo[0], stereo[1]);
            Assert.Equal(0.5f, stereo[200]);
            Assert.InRange(stereo[2000], 0.2f, 0.5f);
            Assert.All(stereo.Skip(2040), sample => Assert.Equal(0f, sample));
            buffer.Enqueue(pcm, pcm.Length);
            buffer.Read(stereo, channels: 2, gain: 1f);
            Assert.InRange(stereo[0], 0.04f, 0.06f);
            buffer.Enqueue(pcm, pcm.Length);
            buffer.Clear();
            buffer.Read(stereo, channels: 2, gain: 1f);
            Assert.All(stereo, sample => Assert.Equal(0f, sample));
            buffer.Enqueue(pcm, pcm.Length);
            buffer.Close();
            buffer.Enqueue(pcm, pcm.Length);
            buffer.Read(stereo, channels: 2, gain: 1f);
            Assert.All(stereo, sample => Assert.Equal(0f, sample));
        }

        private static byte[] Encode(byte playerId, uint streamId, ushort seq, byte sample) =>
            new VoicePacket { Sender = playerId, StreamId = streamId, Seq = seq, FrameId = seq, Payload = new[] { sample } }.Encode();

        [Fact]
        public void CaptureWatchdogRequiresContinuousNoDataAndRestartsWithFreshSamples()
        {
            var watchdog = new VoiceCaptureWatchdog();
            Assert.False(watchdog.ObserveNoData(10));
            Assert.False(watchdog.ObserveNoData(14.9));
            watchdog.Reset();
            Assert.False(watchdog.ObserveNoData(20));
            Assert.False(watchdog.ObserveNoData(24.9));
            Assert.True(watchdog.ObserveNoData(25));
            watchdog.Reset();
            Assert.False(watchdog.ObserveNoData(27));
        }

        [Fact]
        public void MutingClearsSpeakingAndDropsOldFramesImmediatelyAndAfterUnmute()
        {
            var receive = new VoiceReceiveSession<TestPlayback>();
            receive.SetPeer(new VoicePeerInfo(2, 10, 222));
            receive.SetEnabled(true);
            var peer = receive.GetPeer(2);
            Assert.True(receive.Receive(1, Encode(2, 10, 1, 7), 0, 40, out _));
            receive.Tick(40, (_, _) => { });
            Assert.True(peer.IsSpeaking(40));
            Assert.True(receive.Receive(1, Encode(2, 10, 2, 8), 45, 40, out _));

            receive.SetMuted(2, true);
            Assert.False(peer.IsSpeaking(45));
            Assert.False(receive.Receive(1, Encode(2, 10, 3, 9), 46, 40, out _));
            receive.Tick(86, (_, _) => Assert.Fail("muted frames reached playback"));

            receive.SetMuted(2, false);
            Assert.False(receive.Receive(1, Encode(2, 10, 3, 9), 87, 40, out _));
            Assert.True(receive.Receive(1, Encode(2, 10, 4, 10), 88, 40, out _));
            var decoded = new List<byte[]>();
            receive.Tick(128, (_, data) => decoded.Add(data));
            Assert.Equal(new byte[] { 10 }, Assert.Single(decoded));
            Assert.True(peer.IsSpeaking(128));
        }

        [Fact]
        public void ClosingReplacedPcmDuringOutputChangeSilencesItAndNewRateStartsEmpty()
        {
            var previous = new VoicePcmBuffer(8000, 48000);
            var replacement = new VoicePcmBuffer(8000, 44100);
            var samples = new byte[] { 0, 64, 0, 64, 0, 64 };
            previous.Enqueue(samples, samples.Length);
            previous.Close();
            var output = new float[128];
            previous.Read(output, 1, 1f);
            Assert.All(output, sample => Assert.Equal(0f, sample));
            replacement.Read(output, 1, 1f);
            Assert.All(output, sample => Assert.Equal(0f, sample));
            replacement.Enqueue(samples, samples.Length);
            replacement.Read(output, 1, 1f);
            Assert.True(output[0] > 0);
        }

        private sealed class TestPlayback : IDisposable
        {
            public int DisposeCount { get; private set; }
            public void Dispose() => DisposeCount++;
        }
    }
}
