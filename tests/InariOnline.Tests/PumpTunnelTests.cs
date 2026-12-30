using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using InariOnline.Transport;
using LiteNetLib;
using Xunit;

namespace InariOnline.Tests
{
    public class PumpCodecTests
    {
        [Fact]
        public void Hello_RoundTrips()
        {
            var hello = new PumpHello
            {
                LobbyId = 0x1122334455667788UL,
                SessionNonce = 0xAABBCCDDEEFF0011UL,
                ClientNonce = 42,
                GameFingerprintTag = PumpHello.TagFromHex("242d918f09f6c2ed"),
                ModVersion = "0.1.0",
                PasswordProof = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }
            };
            var bytes = PumpCodec.EncodeHello(hello);
            Assert.True(PumpCodec.TryDecodeHello(bytes, 0, bytes.Length, out var decoded));
            Assert.Equal(hello.LobbyId, decoded.LobbyId);
            Assert.Equal(hello.SessionNonce, decoded.SessionNonce);
            Assert.Equal(hello.ClientNonce, decoded.ClientNonce);
            Assert.Equal(hello.GameFingerprintTag, decoded.GameFingerprintTag);
            Assert.Equal(hello.ModVersion, decoded.ModVersion);
            Assert.Equal(hello.PasswordProof, decoded.PasswordProof);
            Assert.Equal(PumpProtocol.Version, decoded.PumpVersion);
        }

        [Fact]
        public void Welcome_And_Reject_RoundTrip()
        {
            var token = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
            var welcomeBytes = PumpCodec.EncodeWelcome(new PumpWelcome { PlayerId = new PlayerIdValue(2), PumpToken = token, HostTick = 12345 });
            Assert.True(PumpCodec.TryDecodeWelcome(welcomeBytes, 0, welcomeBytes.Length, out var welcome));
            Assert.Equal((byte)2, welcome.PlayerId.Value);
            Assert.Equal(token, welcome.PumpToken);
            Assert.Equal(12345u, welcome.HostTick);

            var rejectBytes = PumpCodec.EncodeReject(new PumpReject { Reason = PumpRejectReason.GameBuildMismatch, Message = "build differs" });
            Assert.True(PumpCodec.TryDecodeReject(rejectBytes, 0, rejectBytes.Length, out var reject));
            Assert.Equal(PumpRejectReason.GameBuildMismatch, reject.Reason);
            Assert.Equal("build differs", reject.Message);
        }

        [Fact]
        public void Decoders_Reject_Garbage_And_Truncated_Input()
        {
            var bytes = PumpCodec.EncodeHello(new PumpHello { ModVersion = "0.1.0" });
            Assert.False(PumpCodec.TryDecodeHello(bytes, 0, bytes.Length - 1, out _));
            Assert.False(PumpCodec.TryDecodeHello(bytes, 0, 3, out _));
            var garbage = (byte[])bytes.Clone();
            garbage[0] ^= 0xFF;
            Assert.False(PumpCodec.TryDecodeHello(garbage, 0, garbage.Length, out _));
            Assert.False(PumpCodec.TryDecodeWelcome(new byte[10], 0, 10, out _));
            Assert.False(PumpCodec.TryDecodeReject(new byte[10], 0, 10, out _));
        }
    }

    public sealed class PumpTunnelHarness : IDisposable
    {
        public const ulong HostSteamId = 76561190000000001UL;
        public const ulong P1SteamId = 76561190000000011UL;
        public const ulong P2SteamId = 76561190000000012UL;
        public const ulong P3SteamId = 76561190000000013UL;
        public const ulong LobbyId = 0x1111222233334444UL;
        public const ulong SessionNonce = 0xDEADBEEFCAFEBABEUL;
        public static readonly byte[] GameTag = PumpHello.TagFromHex("242d918f09f6c2ed");

        public sealed class Node
        {
            public ulong SteamId;
            public InMemorySnsLink Link;
            public ClientPump Pump;
            public LiteNetTransport Transport;
            public NetPeer Peer;
            public bool Connected;
            public bool Disconnected;
            public readonly List<(TransportChannel Channel, byte[] Data)> Received = new List<(TransportChannel, byte[])>();
            public readonly List<(TransportChannel Channel, byte[] Data)> ReceivedOther = new List<(TransportChannel, byte[])>();
        }

        public readonly InMemorySnsNetwork Network = new InMemorySnsNetwork(HostSteamId);
        public readonly InMemorySnsListener Listener;
        public readonly HostPump HostPump;
        public readonly LiteNetTransport HostTransport = new LiteNetTransport();
        public readonly List<NetPeer> HostPeers = new List<NetPeer>();
        public readonly List<NetPeer> HostDisconnectedPeers = new List<NetPeer>();
        public readonly List<(PlayerIdValue Player, ulong Steam, string Reason)> ClosedTunnels = new List<(PlayerIdValue, ulong, string)>();
        public readonly List<(TransportChannel Channel, byte[] Data)> HostReceived = new List<(TransportChannel, byte[])>();
        public readonly List<(PlayerIdValue Player, TransportChannel Channel, byte[] Data)> HostReceivedFrom = new List<(PlayerIdValue, TransportChannel, byte[])>();
        public readonly List<Node> NodeList = new List<Node>();
        public int MaxPlayers = 4;

        public PumpTunnelHarness(int maxPlayers = 4)
        {
            MaxPlayers = maxPlayers;
            Listener = Network.CreateHostListener(HostSteamId);
            HostPump = new HostPump(Listener, new DelegatePumpHandshakeValidator(ValidateHello), maxPlayers);
            HostTransport.StartHost(HostPump);
            HostPump.AttachLiteNet(new IPEndPoint(IPAddress.Loopback, HostTransport.LocalPort));
            HostTransport.PeerConnected += p => HostPeers.Add(p);
            HostTransport.PeerDisconnected += (p, r) => HostDisconnectedPeers.Add(p);
            HostTransport.PacketReceived += (p, ch, data) =>
            {
                HostReceived.Add((ch, data));
                if (HostPump.TryGetPlayerId(new IPEndPoint(p.Address, p.Port), out var player))
                {
                    HostReceivedFrom.Add((player, ch, data));
                }
            };
            HostPump.PeerClosed += (player, steam, reason) => ClosedTunnels.Add((player, steam, reason));
        }

        private PumpValidationResult ValidateHello(PumpHandshakeRequest req)
        {
            if (!req.Hello.GameFingerprintTag.SequenceEqual(GameTag))
                return PumpValidationResult.Reject(PumpRejectReason.GameBuildMismatch, "game build mismatch");
            if (req.Hello.LobbyId != LobbyId || req.Hello.SessionNonce != SessionNonce)
                return PumpValidationResult.Reject(PumpRejectReason.StaleSession, "stale session");
            if (req.Hello.ModVersion != "0.1.0")
                return PumpValidationResult.Reject(PumpRejectReason.VersionMismatch, "mod version mismatch");
            if (req.CurrentGuestCount >= req.MaxPlayers - 1)
                return PumpValidationResult.Reject(PumpRejectReason.LobbyFull, "room is full");
            switch (req.RemoteSteamId)
            {
                case P1SteamId: return PumpValidationResult.Accept(new PlayerIdValue(1));
                case P2SteamId: return PumpValidationResult.Accept(new PlayerIdValue(2));
                case P3SteamId: return PumpValidationResult.Accept(new PlayerIdValue(3));
                default: return PumpValidationResult.Reject(PumpRejectReason.NotMember, "not a lobby member");
            }
        }

        public Node CreateClient(ulong steamId, ulong sessionNonce = SessionNonce, byte[] gameTag = null, string modVersion = "0.1.0", bool connectLnlWhenOpen = true)
        {
            var link = Network.Connect(steamId, HostSteamId);
            var hello = new PumpHello
            {
                LobbyId = LobbyId,
                SessionNonce = sessionNonce,
                ClientNonce = steamId,
                GameFingerprintTag = gameTag ?? GameTag,
                ModVersion = modVersion
            };
            var node = new Node { SteamId = steamId, Link = link, Pump = new ClientPump(link, hello), Transport = new LiteNetTransport() };
            node.Transport.StartClient();
            node.Pump.Opened += (player, token) =>
            {
                if (connectLnlWhenOpen)
                {
                    node.Peer = node.Transport.Connect("127.0.0.1", node.Pump.ListenPort, node.Pump.PumpToken);
                }
            };
            node.Transport.PeerConnected += p => { node.Peer = p; node.Connected = true; };
            node.Transport.PeerDisconnected += (p, r) => { node.Disconnected = true; };
            node.Transport.PacketReceived += (p, ch, data) => node.Received.Add((ch, data));
            NodeList.Add(node);
            return node;
        }

        public void PumpAll()
        {
            HostPump.Poll();
            HostTransport.Poll();
            foreach (var n in NodeList)
            {
                n.Pump.Poll();
                n.Transport.Poll();
            }
        }

        public bool WaitUntil(Func<bool> condition, int timeoutMs = 8000, string what = "condition")
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                PumpAll();
                if (condition()) return true;
                Thread.Sleep(2);
            }
            PumpAll();
            return condition();
        }

        public Node ConnectClient(ulong steamId)
        {
            var node = CreateClient(steamId);
            Assert.True(WaitUntil(() => node.Pump.State == ClientPumpState.Open && node.Connected, 8000, "client open+connected"), $"client {steamId} did not connect: state={node.Pump.State} reason={node.Pump.RejectReason}");
            return node;
        }

        public void PumpFor(int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { PumpAll(); Thread.Sleep(2); }
        }

        public void Dispose()
        {
            foreach (var n in NodeList)
            {
                try { n.Pump.Dispose(); } catch { }
                try { n.Transport.Dispose(); } catch { }
            }
            try { HostPump.Dispose(); } catch { }
            try { HostTransport.Dispose(); } catch { }
            try { Listener.Dispose(); } catch { }
        }
    }

    public class PumpTunnelIntegrationTests
    {
        private static byte[] Bytes(int len, byte seed = 1)
        {
            var b = new byte[len];
            for (int i = 0; i < len; i++) b[i] = (byte)(seed + i * 31);
            return b;
        }

        [Fact]
        public void HostPump_PerPeerLoopbackPorts_LetLiteNetLibDistinguishTwoGuests()
        {
            using var h = new PumpTunnelHarness(maxPlayers: 4);
            var n1 = h.ConnectClient(PumpTunnelHarness.P1SteamId);
            var n2 = h.ConnectClient(PumpTunnelHarness.P2SteamId);

            Assert.Equal((byte)1, n1.Pump.PlayerId.Value);
            Assert.Equal((byte)2, n2.Pump.PlayerId.Value);
            Assert.Equal(32, n1.Pump.PumpToken.Length);
            Assert.NotEqual(n1.Pump.PumpToken, n2.Pump.PumpToken);
            Assert.Equal(2, h.HostPeers.Count);
            Assert.Equal(2, h.HostPump.ActiveTunnelCount);
            Assert.Equal(2, h.HostPeers.Select(p => p.Port).Distinct().Count());

            var sw = Stopwatch.StartNew();
            h.PumpAll();
            Assert.True(sw.ElapsedMilliseconds < 8000);

            // 两端都应被映射回正确的 PlayerId
            var mapped = h.HostPeers.Select(p => { h.HostPump.TryGetPlayerId(new IPEndPoint(p.Address, p.Port), out var id); return id.Value; }).OrderBy(v => v).ToArray();
            Assert.Equal(new byte[] { 1, 2 }, mapped);
        }

        [Fact]
        public void Packets_Flow_BothWays_OnCorrectChannels_AndChunkedReliablePayload()
        {
            using var h = new PumpTunnelHarness(maxPlayers: 4);
            var n1 = h.ConnectClient(PumpTunnelHarness.P1SteamId);
            var n2 = h.ConnectClient(PumpTunnelHarness.P2SteamId);
            var hostPeerForP1 = h.HostPeers.Single(p => { h.HostPump.TryGetPlayerId(new IPEndPoint(p.Address, p.Port), out var id); return id.Value == 1; });
            var hostPeerForP2 = h.HostPeers.Single(p => { h.HostPump.TryGetPlayerId(new IPEndPoint(p.Address, p.Port), out var id); return id.Value == 2; });

            // P1 → 房主：不可靠输入通道
            var input = Bytes(24, 3);
            n1.Transport.Send(n1.Peer, TransportChannel.Input, TransportDelivery.UnreliableSequenced, input, 0, input.Length);
            // P2 → 房主：可靠事件通道
            var evt = Bytes(40, 7);
            n2.Transport.Send(n2.Peer, TransportChannel.Events, TransportDelivery.ReliableOrdered, evt, 0, evt.Length);
            // P1 → 房主：8 KB 大消息走可靠有序（LNL 自动分片，经隧道逐数据报传送）
            var big = Bytes(8192, 11);
            n1.Transport.Send(n1.Peer, TransportChannel.Baseline, TransportDelivery.ReliableUnordered, big, 0, big.Length);
            // P1 → 房主：客人权威姿态通道（Avatar=5，不可靠保序）
            var avatar = Bytes(32, 13);
            n1.Transport.Send(n1.Peer, TransportChannel.Avatar, TransportDelivery.UnreliableSequenced, avatar, 0, avatar.Length);

            Assert.True(h.WaitUntil(() =>
                h.HostReceivedFrom.Any(x => x.Player.Value == 1 && x.Channel == TransportChannel.Input) &&
                h.HostReceivedFrom.Any(x => x.Player.Value == 2 && x.Channel == TransportChannel.Events) &&
                h.HostReceivedFrom.Any(x => x.Player.Value == 1 && x.Channel == TransportChannel.Avatar) &&
                h.HostReceivedFrom.Any(x => x.Player.Value == 1 && x.Channel == TransportChannel.Baseline && x.Data.Length == 8192), 8000, "all packets"), "host did not receive all packets: " + string.Join(", ", h.HostReceivedFrom.Select(x => $"P{x.Player.Value}/{x.Channel}/{x.Data.Length}")) + " | all=" + string.Join(", ", h.HostReceived.Select(x => $"{x.Channel}/{x.Data.Length}")));
            var fromP1Input = h.HostReceivedFrom.Single(x => x.Player.Value == 1 && x.Channel == TransportChannel.Input);
            Assert.Equal(input, fromP1Input.Data);
            var fromP2Event = h.HostReceivedFrom.Single(x => x.Player.Value == 2 && x.Channel == TransportChannel.Events);
            Assert.Equal(evt, fromP2Event.Data);
            var fromP1Big = h.HostReceivedFrom.Single(x => x.Player.Value == 1 && x.Channel == TransportChannel.Baseline);
            Assert.Equal(8192, fromP1Big.Data.Length);
            Assert.Equal(big, fromP1Big.Data);
            Assert.Equal(avatar, h.HostReceivedFrom.Single(x => x.Player.Value == 1 && x.Channel == TransportChannel.Avatar).Data);

            // 房主 → P2：快照（Sequenced）与给 P1 的另一个包互不串线
            var snap = Bytes(300, 21);
            h.HostTransport.Send(hostPeerForP2, TransportChannel.Snapshots, TransportDelivery.UnreliableSequenced, snap, 0, snap.Length);
            var toP1 = Bytes(16, 5);
            h.HostTransport.Send(hostPeerForP1, TransportChannel.Control, TransportDelivery.ReliableOrdered, toP1, 0, toP1.Length);

            Assert.True(h.WaitUntil(() => n2.Received.Any(x => x.Channel == TransportChannel.Snapshots) && n1.Received.Any(x => x.Channel == TransportChannel.Control), 8000), "clients did not receive host packets");
            Assert.Equal(snap, n2.Received.Single(x => x.Channel == TransportChannel.Snapshots).Data);
            Assert.Equal(toP1, n1.Received.Single(x => x.Channel == TransportChannel.Control).Data);
            Assert.DoesNotContain(n1.Received, x => x.Channel == TransportChannel.Snapshots);
            Assert.DoesNotContain(n2.Received, x => x.Channel == TransportChannel.Control);
        }

        [Fact]
        public void Handshake_With_StaleNonce_IsRejected_WithReason()
        {
            using var h = new PumpTunnelHarness(maxPlayers: 4);
            var bad = h.CreateClient(PumpTunnelHarness.P1SteamId, sessionNonce: PumpTunnelHarness.SessionNonce ^ 1UL);
            Assert.True(h.WaitUntil(() => bad.Pump.State == ClientPumpState.Rejected, 4000));
            Assert.Equal(PumpRejectReason.StaleSession, bad.Pump.RejectReason);
            Assert.False(bad.Connected);
            Assert.Equal(0, h.HostPump.ActiveTunnelCount);
            Assert.True(h.HostPump.Metrics.HandshakesRejected >= 1);
        }

        [Fact]
        public void Handshake_With_GameBuildMismatch_IsRejected()
        {
            using var h = new PumpTunnelHarness(maxPlayers: 4);
            var bad = h.CreateClient(PumpTunnelHarness.P1SteamId, gameTag: PumpHello.TagFromHex("ffffffffffffffff"));
            Assert.True(h.WaitUntil(() => bad.Pump.State == ClientPumpState.Rejected, 4000));
            Assert.Equal(PumpRejectReason.GameBuildMismatch, bad.Pump.RejectReason);
            Assert.Empty(h.HostPeers);
        }

        [Fact]
        public void Handshake_WhenFull_IsRejected_AndThirdGuestCannotEnter()
        {
            using var h = new PumpTunnelHarness(maxPlayers: 2);
            var p1 = h.ConnectClient(PumpTunnelHarness.P1SteamId);
            var p2 = h.CreateClient(PumpTunnelHarness.P2SteamId);
            Assert.True(h.WaitUntil(() => p2.Pump.State == ClientPumpState.Rejected, 4000));
            Assert.Equal(PumpRejectReason.LobbyFull, p2.Pump.RejectReason);
            Assert.Single(h.HostPeers);
            Assert.Equal(1, h.HostPump.ActiveTunnelCount);
        }

        [Fact]
        public void Garbage_Handshake_IsRejected_WithoutCrash()
        {
            using var h = new PumpTunnelHarness(maxPlayers: 4);
            var link = h.Network.Connect(PumpTunnelHarness.P1SteamId, PumpTunnelHarness.HostSteamId);
            var garbage = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
            link.Send(garbage, garbage.Length, reliable: true);
            Assert.True(h.WaitUntil(() => !link.IsConnected, 3000));
            Assert.Empty(h.HostPeers);
            Assert.True(h.HostPump.Metrics.HandshakesRejected >= 1);
        }

        [Fact]
        public void Oversized_TunnelDatagram_FromSns_IsDropped()
        {
            using var h = new PumpTunnelHarness(maxPlayers: 4);
            var n1 = h.ConnectClient(PumpTunnelHarness.P1SteamId);
            var before = h.HostPump.Metrics.DropTooLarge;
            var huge = new byte[PumpProtocol.MaxDatagramBytes + 1];
            n1.Link.Send(huge, huge.Length, reliable: false);
            Assert.True(h.WaitUntil(() => h.HostPump.Metrics.DropTooLarge > before, 3000));
            h.PumpFor(100);
            Assert.DoesNotContain(h.HostReceived, x => x.Data.Length > 1500);
        }

        [Fact]
        public void SnsDisconnect_ClosesTunnel_AndReleasesPeerMapping()
        {
            using var h = new PumpTunnelHarness(maxPlayers: 4);
            var n1 = h.ConnectClient(PumpTunnelHarness.P1SteamId);
            var n2 = h.ConnectClient(PumpTunnelHarness.P2SteamId);
            Assert.Equal(2, h.HostPump.ActiveTunnelCount);

            n1.Link.SimulateDisconnect();
            Assert.True(h.WaitUntil(() => h.ClosedTunnels.Any(t => t.Player.Value == 1), 4000), "host did not observe tunnel close");
            h.PumpFor(100);
            Assert.Equal(1, h.HostPump.ActiveTunnelCount);
            // 剩余连接仍可通信
            var ping = Bytes(12, 9);
            n2.Transport.Send(n2.Peer, TransportChannel.Control, TransportDelivery.ReliableOrdered, ping, 0, ping.Length);
            Assert.True(h.WaitUntil(() => h.HostReceivedFrom.Any(x => x.Player.Value == 2 && x.Channel == TransportChannel.Control), 4000));
        }

        [Fact]
        public void RejectedLiteNetConnection_WithoutValidToken_IsNotAccepted()
        {
            using var h = new PumpTunnelHarness(maxPlayers: 4);
            // 不经过 ClientPump，直接用 LiteNetLib 以错误 key 连房主 LNL 端口：应被拒绝
            using var rogue = new LiteNetTransport();
            rogue.StartClient();
            bool connected = false;
            rogue.PeerConnected += _ => connected = true;
            rogue.Connect("127.0.0.1", h.HostTransport.LocalPort, "wrong-key");
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 600)
            {
                rogue.Poll();
                h.PumpAll();
                Thread.Sleep(5);
            }
            Assert.False(connected);
            Assert.True(h.HostTransport.RejectedConnectionRequests >= 1);
        }
    }
}
