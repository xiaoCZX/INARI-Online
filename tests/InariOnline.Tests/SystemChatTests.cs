using System;
using System.Linq;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class SystemChatTests
    {
        [Fact]
        public void Codec_RoundTrips_At_Limits_And_Rejects_Truncation_And_Trailing_Bytes()
        {
            string key = new string('k', SystemChatMsg.MaxKeyBytes - 6) + "A9_.-z";
            var args = new[] { new string('字', 42) + "ab", "ニア 🦊", "한국어", "" };
            byte[] bytes = new SystemChatMsg { Key = key, Args = args }.Encode();
            Assert.Equal((byte)0x7D, bytes[0]);
            Assert.True(Decode(bytes, out var decoded));
            Assert.Equal(key, decoded.Key);
            Assert.Equal(args, decoded.Args);
            for (int length = 1; length < bytes.Length; length++)
                Assert.False(Decode(bytes.Take(length).ToArray(), out _), $"Truncated at byte {length}.");
            Assert.False(Decode(bytes.Append((byte)0).ToArray(), out _));
        }

        [Theory]
        [InlineData("")]
        [InlineData("chat hello")]
        [InlineData("chat.<hello>")]
        [InlineData("chat.留言")]
        public void Codec_Rejects_Invalid_Keys(string key)
        {
            Assert.Throws<ArgumentException>(() => new SystemChatMsg { Key = key }.Encode());
            Assert.False(Decode(WriteUnchecked(key), out _));
        }

        [Fact]
        public void Codec_Rejects_Oversized_Keys_And_Arguments_And_Invalid_Utf8()
        {
            string key = new string('k', SystemChatMsg.MaxKeyBytes + 1);
            var notice = new SystemChatMsg { Key = key };
            Assert.Throws<ArgumentException>(() => notice.Encode());
            Assert.False(Decode(WriteUnchecked(key), out _));

            notice.Key = "chat.system.player_joined";
            notice.Args = new[] { new string('字', 43) };
            Assert.Throws<ArgumentException>(() => notice.Encode());
            Assert.False(Decode(WriteUnchecked(notice.Key, notice.Args), out _));
            notice.Args = Enumerable.Repeat("a", SystemChatMsg.MaxArgs + 1).ToArray();
            Assert.Throws<ArgumentException>(() => notice.Encode());
            Assert.False(Decode(WriteUnchecked(notice.Key, notice.Args), out _));

            var invalidUtf8 = WriteUnchecked(notice.Key, "a");
            invalidUtf8[invalidUtf8.Length - 1] = 0xFF;
            Assert.False(Decode(invalidUtf8, out _));
        }

        [Fact]
        public void System_Chat_Requires_A_Joined_Client_And_The_Host_Control_Channel()
        {
            using var harness = new SessionHarness(maxPlayers: 3);
            var guest = harness.AddClient(1);
            var other = harness.AddClient(2);
            int received = 0, receivedByOther = 0;
            guest.Session.SystemChatReceived += _ => received++;
            other.Session.SystemChatReceived += _ => receivedByOther++;
            var notice = new SystemChatMsg { Key = "chat.system.host_changed", Args = new[] { "Nia" } };
            var bytes = notice.Encode();

            guest.Session.SendControl(bytes);
            guest.Endpoint.InjectFromHost(PacketChannel.Events, bytes);
            guest.Endpoint.RaisePacket(2, PacketChannel.Control, bytes);
            harness.Network.DeliverAll();
            Assert.Equal(1, harness.Host.InvalidPackets);
            Assert.Equal(0, received);
            Assert.Equal(0, receivedByOther);

            harness.Host.SendSystemChat(1, notice);
            harness.Network.DeliverAll();
            Assert.Equal(1, received);
            Assert.Equal(0, receivedByOther);

            guest.Session.Leave();
            guest.Endpoint.InjectFromHost(PacketChannel.Control, bytes);
            Assert.Equal(1, received);
        }

        [Fact]
        public void V24_Client_Ignores_Notices_Before_Admission_And_Rejects_V23_Acceptance()
        {
            var network = new InMemoryPacketNetwork();
            var endpoint = network.AddClient(1);
            var client = new ClientSession(endpoint, new StubClientGame(), new ClientOptions());
            client.Join();
            Assert.Equal(SessionState.Joining, client.State);

            int received = 0;
            client.SystemChatReceived += _ => received++;
            var notice = new SystemChatMsg { Key = "chat.system.host_started" }.Encode();
            endpoint.InjectFromHost(PacketChannel.Control, notice);
            var oldAccept = new JoinAcceptedMsg { ProtoVersion = 23, PlayerId = 1, Slot = 1 };
            endpoint.InjectFromHost(PacketChannel.Control, oldAccept.Encode());
            endpoint.InjectFromHost(PacketChannel.Control, notice);

            Assert.Equal(0, received);
            Assert.Equal(SessionState.Closed, client.State);
            Assert.Equal(JoinRejectReason.VersionMismatch, client.LastJoinRejection);
            client.Dispose();
        }

        [Fact]
        public void System_Chat_Rate_Refills_Without_Throttling_Player_Chat()
        {
            using var harness = new SessionHarness();
            var guest = harness.AddClient(1);
            var system = new SystemChatMsg { Key = "chat.system.password_set" };
            int received = 0;
            guest.Session.SystemChatReceived += _ => received++;
            string playerText = null;
            guest.Session.ChatBroadcastReceived += message => playerText = message.Text;
            harness.Host.ChatSendRequested += (sender, message) => harness.Host.SendControl(sender,
                new ChatBroadcastMsg { Sender = sender, Text = message.Text }.Encode());

            for (int i = 0; i < 12; i++) harness.Host.BroadcastSystemChat(system);
            const string raw = "chat.system.password_set 你好 🦊 {0}";
            guest.Session.SendControl(new ChatSendMsg { Text = raw }.Encode());
            harness.Network.DeliverAll();
            Assert.Equal(10, received);
            Assert.Equal(2, guest.Session.SystemChatRateLimitedPackets);
            Assert.Equal(raw, playerText);

            harness.TickAll(0.5f, 1);
            for (int i = 0; i < 6; i++) harness.Host.BroadcastSystemChat(system);
            harness.Network.DeliverAll();
            Assert.Equal(15, received);
            Assert.Equal(3, guest.Session.SystemChatRateLimitedPackets);
        }

        private static bool Decode(byte[] bytes, out SystemChatMsg message) =>
            SystemChatMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out message);

        private static byte[] WriteUnchecked(string key, params string[] args)
        {
            var writer = new PacketWriter();
            writer.WriteByte((byte)MsgId.SystemChat);
            writer.WriteString(key, 256);
            writer.WriteByte((byte)args.Length);
            foreach (string arg in args) writer.WriteString(arg, 256);
            return writer.ToArray();
        }
    }
}
