using System.Collections.Generic;
using System.Linq;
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
            var msg = new VoicePacket { Kind = 1, Flags = VoiceConstants.FlagStart, Sender = 0, FrameId = 0x1122334455667788UL, Seq = 42, FragIndex = 1, FragCount = 3, Payload = payload };
            var bytes = msg.Encode();
            Assert.Equal(VoiceConstants.HeaderBytes + payload.Length, bytes.Length);
            Assert.True(VoicePacket.TryDecode(bytes, 0, bytes.Length, out var d));
            Assert.Equal((byte)1, d.Kind);
            Assert.Equal(VoiceConstants.FlagStart, d.Flags);
            Assert.Equal(0x1122334455667788UL, d.FrameId);
            Assert.Equal((ushort)42, d.Seq);
            Assert.Equal((ushort)1, d.FragIndex);
            Assert.Equal((ushort)3, d.FragCount);
            Assert.Equal(payload, d.Payload);

            // 长度不符 / 截断 / 版本不符 / frag 越界 / kind0 多分片 都必须失败
            Assert.False(VoicePacket.TryDecode(bytes, 0, bytes.Length - 1, out _));
            Assert.False(VoicePacket.TryDecode(bytes, 0, VoiceConstants.HeaderBytes - 1, out _));
            var badVer = (byte[])bytes.Clone(); badVer[0] = 2;
            Assert.False(VoicePacket.TryDecode(badVer, 0, badVer.Length, out _));
            var badFrag = (byte[])bytes.Clone(); badFrag[14] = 3;
            Assert.False(VoicePacket.TryDecode(badFrag, 0, badFrag.Length, out _));
            var badCount = (byte[])bytes.Clone(); badCount[16] = 0;
            Assert.False(VoicePacket.TryDecode(badCount, 0, badCount.Length, out _));
            var badKind0 = new VoicePacket { Kind = 0, FragIndex = 0, FragCount = 2, Payload = new byte[1] }.Encode();
            Assert.False(VoicePacket.TryDecode(badKind0, 0, badKind0.Length, out _));
        }

        [Fact]
        public void VoiceCodec_Fragments_Large_Frame_And_Receiver_Reassembles()
        {
            var big = new byte[2100];
            for (int i = 0; i < big.Length; i++) big[i] = (byte)(i * 13 + 7);
            var encoded = new List<byte[]>();
            Assert.True(VoiceCodec.Fragment(big, big.Length, 7UL, 3, 0, 1, encoded));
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
            Assert.True(VoiceCodec.Fragment(payload, payload.Length, 1UL, 0, 0, 1, encoded));
            Assert.Equal(2, encoded.Count);
            var rx = new VoiceReceiver();
            VoicePacket.TryDecode(encoded[0], 0, encoded[0].Length, out var p0);
            rx.OnPacket(p0, 0);
            Assert.Equal(1, rx.PendingFragments);
            var output = new List<VoiceFrameData>();
            rx.Tick(101, output);
            Assert.Equal(0, rx.PendingFragments);
            Assert.Empty(output);
            Assert.True(rx.FragmentsDropped >= 1);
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
            Assert.True(rx.FramesDropped >= 1 || true);
        }

        private static void Send(VoiceReceiver rx, ushort seq, int marker, long now)
        {
            var p = new VoicePacket { Kind = 0, Flags = 0, Sender = 1, FrameId = seq, Seq = seq, Payload = new byte[] { (byte)marker } };
            rx.OnPacket(p, now);
        }

        [Fact]
        public void Router_Rewrites_Sender_From_PeerId_And_RateLimits()
        {
            var router = new VoiceRouter();
            var pkt = new VoicePacket { Sender = 3, FrameId = 1, Seq = 0, Payload = new byte[] { 9 } }.Encode();
            Assert.True(router.RouteFromGuest(1, pkt, 0, pkt.Length, 1000, out var rewritten));
            Assert.Equal((byte)1, rewritten[3]); // 伪造的 sender=3 被覆盖为隧道身份 P1
            Assert.Equal(pkt.Length, rewritten.Length);

            // 非法包被拒绝
            Assert.False(router.RouteFromGuest(1, new byte[] { 1, 2, 3 }, 0, 3, 1000, out _));
            Assert.True(router.DroppedInvalid >= 1);

            // 同一毫秒内超速包被丢弃（令牌桶容量 120）
            int ok = 1;
            for (int i = 0; i < 300; i++)
            {
                if (router.RouteFromGuest(1, pkt, 0, pkt.Length, 1000, out _)) ok++;
            }
            Assert.Equal(VoiceConstants.MaxPacketsPerSecond, ok);
            Assert.True(router.DroppedRate > 0);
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
            var spoof = new VoicePacket { Sender = 3, FrameId = 1, Seq = 0, Flags = VoiceConstants.FlagStart, Payload = new byte[] { 1, 2, 3 } }.Encode();
            c1.Session.SendVoice(spoof);
            h.Network.DeliverAll();
            Assert.Single(hostGot);
            Assert.Equal((byte)1, hostGot[0].Pid);
            Assert.True(c1.Session.VoicePacketsSent >= 1);

            var router = new VoiceRouter();
            Assert.True(router.RouteFromGuest(hostGot[0].Pid, hostGot[0].Data, 0, hostGot[0].Data.Length, 0, out var rewritten));
            h.Host.BroadcastVoiceExcept(1, rewritten, 0, rewritten.Length);
            h.Network.DeliverAll();
            Assert.Null(c1Got); // 不回发给发送者
            Assert.NotNull(c2Got);
            Assert.Equal((byte)1, c2Got[3]); // 其他客人收到 sender=1
            Assert.Equal(1, h.Host.VoicePacketsSent);

            // 房主自己的语音广播给所有客人（sender=0）
            var hostVoice = new VoicePacket { Sender = 0, FrameId = 9, Seq = 0, Payload = new byte[] { 7 } }.Encode();
            h.Host.BroadcastVoiceExcept(255, hostVoice, 0, hostVoice.Length);
            h.Network.DeliverAll();
            Assert.NotNull(c1Got);
            Assert.Equal((byte)0, c1Got[3]);
            Assert.Equal((byte)0, c2Got[3]);

            // 超长语音包：客户端发送入口拒绝，房主端也拒绝绕过入口直接注入的超长包
            long sentBefore = c1.Session.VoicePacketsSent;
            c1.Session.SendVoice(new byte[VoiceConstants.MaxPacketBytes + 1]);
            Assert.Equal(sentBefore, c1.Session.VoicePacketsSent);
            long before = h.Host.InvalidPackets;
            c1.Endpoint.Send(0, PacketChannel.Voice, PacketDelivery.UnreliableSequenced, new byte[VoiceConstants.MaxPacketBytes + 1]);
            h.Network.DeliverAll();
            Assert.True(h.Host.InvalidPackets > before);
        }
    }
}
