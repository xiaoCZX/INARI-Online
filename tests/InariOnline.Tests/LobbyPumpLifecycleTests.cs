using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using InariOnline.Core.GameBuild;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using InariOnline.Transport;
using LiteNetLib;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class LobbyPumpLifecycleTests
    {
        [Theory]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void AllGuestSlotsReachJoinAcceptedWithThePublishedCapacity(int capacity)
        {
            using var room = new Room(capacity);
            for (byte slot = 1; slot < capacity; slot++)
            {
                var guest = room.Add(100UL + slot, autoJoin: true);
                room.WaitFor(() => guest.Session.State == SessionState.Lobby);
                Assert.Equal(slot, guest.Session.LocalPlayerId);
                Assert.Equal(capacity, guest.Session.Rules.MaxPlayers);
            }
            var extra = room.Add(150);
            room.WaitFor(() => extra.Pump.State == ClientPumpState.Rejected);
            Assert.Equal(PumpRejectReason.LobbyFull, extra.Pump.RejectReason);
            Assert.Equal(capacity - 1, room.Session.JoinedPlayerCount);
            Assert.Equal(capacity - 1, room.Pump.ActiveTunnelCount);
            Assert.Equal(capacity, room.Session.Rules.MaxPlayers);
        }

        [Fact]
        public void DefaultRoomLetsP3LateJoinAndDeliversFourPlayerSnapshots()
        {
            using var room = new Room();
            var first = room.Add(101, autoJoin: true);
            room.WaitFor(() => first.Session.State == SessionState.Lobby);
            var second = room.Add(102, autoJoin: true);
            room.WaitFor(() => second.Session.State == SessionState.Lobby);
            Assert.True(room.Session.BeginLoad("SceneX"));
            room.WaitFor(() => first.Session.State == SessionState.InGame && second.Session.State == SessionState.InGame);

            var third = room.Add(103, autoJoin: true);
            room.WaitFor(() => third.Session.State == SessionState.InGame && third.Game.Baselines.Count != 0);
            Assert.Equal(room.Session.RoundId, third.Session.RoundId);
            Assert.Equal(3, third.Session.LocalPlayerId);

            var slots = new byte[] { 0, 1, 2, 3 };
            var roster = new VoiceRoster(slots.Select(id => new VoicePeerInfo(id, id + 1u, Room.HostSteam + id)).ToArray());
            VoiceRoster receivedRoster = null;
            third.Session.VoiceRosterReceived += value => receivedRoster = value;
            room.Session.SendControl(3, roster.Encode());
            room.Session.Tick(0.1f);
            var guests = new[] { first, second, third };
            room.WaitFor(() => receivedRoster != null && guests.All(guest => guest.Game.Snapshots.Count != 0));
            Assert.All(guests, guest =>
            {
                Assert.Equal(4, guest.Game.Rules.MaxPlayers);
                Assert.Equal(slots, guest.Game.Snapshots.Last().Players.Select(player => player.PlayerId));
            });
            Assert.Equal(slots, receivedRoster.Peers.Select(peer => peer.PlayerId));

            var extra = room.Add(104);
            room.WaitFor(() => extra.Pump.State == ClientPumpState.Rejected);
            Assert.Equal(PumpRejectReason.LobbyFull, extra.Pump.RejectReason);
        }

        [Fact]
        public void FullRoomElectsP1ThenP2ThenP3AsEarlierSlotsBecomeIneligible()
        {
            using var room = new Room();
            for (ulong steamId = 101; steamId <= 103; steamId++)
            {
                var guest = room.Add(steamId, autoJoin: true);
                room.WaitFor(() => guest.Session.State == SessionState.Lobby);
            }

            for (byte slot = 1; slot <= 3; slot++)
            {
                var candidate = room.Session.FindMigrationCandidate(room.Members.Contains);
                Assert.NotNull(candidate);
                Assert.Equal(slot, candidate.PlayerId);
                Assert.Equal(100UL + slot, candidate.SteamId);
                room.Members.Remove(candidate.SteamId);
            }
            Assert.Null(room.Session.FindMigrationCandidate(room.Members.Contains));
        }

        [Theory]
        [InlineData(9)]
        [InlineData(10)]
        [InlineData(11)]
        public void DelayedSnsRouteAndWelcomeStillReachJoinAccepted(int routeSeconds)
        {
            using var room = new Room(2);
            room.Listener.RouteReady = false;
            var guest = room.Add(101, autoJoin: true, delayRoute: true);
            room.Poll();
            room.Now = routeSeconds;
            room.Poll();
            Assert.Equal(ClientPumpState.WaitingForLink, guest.Pump.State);

            room.Listener.RouteReady = true;
            guest.DelayedLink.SetConnected();
            room.Poll();
            Assert.Equal(ClientPumpState.HelloSent, guest.Pump.State);
            room.Now += PumpProtocol.HelloTimeoutSeconds - 1;
            Assert.True(room.Now > PumpProtocol.JoinTimeoutSeconds);
            room.WaitFor(() => guest.Session.State == SessionState.Lobby);
            room.Now += PumpProtocol.JoinTimeoutSeconds + 1;
            room.Poll();
            Assert.Equal(ClientPumpState.Open, guest.Pump.State);
            Assert.Equal(1, room.Session.JoinedPlayerCount);
        }

        [Fact]
        public void MigrationElectionSkipsSteamOnlyPendingApprovalAndWelcomeOnlyMembers()
        {
            using var room = new Room(4);
            room.Members.Add(100);
            room.Admission.Kick(101);
            var pending = room.Add(101);
            room.WaitFor(() => pending.Pump.State == ClientPumpState.Rejected);
            Assert.Equal(PumpRejectReason.PendingApproval, pending.Pump.RejectReason);
            var awaitingJoin = room.Add(102);
            room.WaitFor(() => room.Adapter.ConnectionCount == 1);
            Assert.Equal(1, awaitingJoin.Pump.PlayerId.Value);
            Assert.Null(room.Session.FindMigrationCandidate(room.Members.Contains));

            var firstJoined = room.Add(103, autoJoin: true);
            room.WaitFor(() => firstJoined.Session.State == SessionState.Lobby);
            var nextJoined = room.Add(104, autoJoin: true);
            room.WaitFor(() => nextJoined.Session.State == SessionState.Lobby);
            Assert.Equal(103UL, room.Session.FindMigrationCandidate(room.Members.Contains).SteamId);
            Assert.Equal(104UL, room.Session.FindMigrationCandidate(id => id == 104).SteamId);
        }

        [Fact]
        public void KickAfterWelcomeClosesBothLegsAndCannotAdmitTheQueuedJoin()
        {
            using var room = new Room(2);
            var guest = room.Add(101);
            room.WaitFor(() => room.Adapter.ConnectionCount == 1 && guest.Peer.ConnectionState == ConnectionState.Connected);
            guest.SendJoin();
            room.Admission.Kick(guest.SteamId);
            room.Pump.Revoke(guest.SteamId);
            Assert.Equal(0, room.Adapter.ConnectionCount);
            Assert.Equal(0, room.Pump.ActiveTunnelCount);
            Assert.False(room.Session.TryGetPeer(1, out _));
            Assert.True(guest.Link.IsClosed);
            room.WaitFor(() => guest.Pump.State == ClientPumpState.Rejected);
            Assert.Equal(PumpRejectReason.Kicked, guest.Pump.RejectReason);
            Assert.Equal(ConnectionState.Disconnected, guest.Peer.ConnectionState);
            Assert.Empty(room.Game.Joined);
            Assert.Equal(new ulong[] { 101 }, room.Admission.GetKickedSteamIds());
            AssertPortReleased(guest.Pump.ListenPort);
        }

        [Theory]
        [InlineData(PumpRejectReason.Kicked)]
        [InlineData(PumpRejectReason.InvalidPassword)]
        public void JoinRequestRechecksTheAdmissionRecordAndReleasesARejectedReservation(PumpRejectReason expected)
        {
            using var room = new Room(2);
            var guest = room.Add(101);
            room.WaitFor(() => room.Adapter.ConnectionCount == 1 && guest.Peer.ConnectionState == ConnectionState.Connected);
            if (expected == PumpRejectReason.Kicked) room.Admission.Kick(guest.SteamId);
            else room.Admission.SetPassword(RoomPassword.ComputeProof("new password", 7));
            guest.SendJoin();
            room.WaitFor(() => guest.Pump.State == ClientPumpState.Rejected);
            Assert.Equal(expected, guest.Pump.RejectReason);
            Assert.Empty(room.Game.Joined);
            Assert.Equal(0, room.Pump.ActiveTunnelCount);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void EitherLegCanCloseAndDelayedNetPeerEventsCannotAffectTheNextOccupant(bool snsFirst)
        {
            using var room = new Room(2);
            var old = room.Add(101, autoJoin: true);
            room.WaitFor(() => old.Session.State == SessionState.Lobby);
            var oldNetPeer = Assert.Single(room.HostPeers);
            Assert.True(room.Session.TryGetPeer(1, out var oldState));
            oldState.Input.AddFrame(new InputFrame { Samples = new[] { new InputSample { Seq = 25 } } }, 0);
            int chats = 0;
            room.Session.ChatSendRequested += (_, _) => chats++;

            var listener = (INetEventListener)room.Net;
            if (snsFirst) old.Link.SimulateDisconnect();
            else listener.OnPeerDisconnected(oldNetPeer, new DisconnectInfo { Reason = DisconnectReason.Timeout });
            room.WaitFor(() => room.Pump.ActiveTunnelCount == 0);
            Assert.Single(room.Game.Left);
            Assert.True(old.Link.IsClosed);
            Assert.False(room.Session.TryGetPeer(1, out _));
            Assert.Equal(ConnectionState.Disconnected, oldNetPeer.ConnectionState);

            var replacement = room.Add(102, autoJoin: true);
            room.WaitFor(() => replacement.Session.State == SessionState.Lobby);
            Assert.True(room.Session.TryGetPeer(1, out var newState));
            Assert.Equal(102UL, newState.SteamId);
            Assert.NotEqual(oldState.CombatConnection, newState.CombatConnection);
            Assert.NotSame(oldState.Input, newState.Input);
            Assert.Equal(0, newState.Input.PendingCount);

            // Recreate the callbacks already queued by LiteNetLib for the retired NetPeer object.
            var reader = (NetPacketReader)RuntimeHelpers.GetUninitializedObject(typeof(NetPacketReader));
            reader.SetSource(new ChatSendMsg { Text = "old message" }.Encode());
            listener.OnNetworkReceive(oldNetPeer, reader, (byte)TransportChannel.Control, DeliveryMethod.ReliableOrdered);
            listener.OnPeerConnected(oldNetPeer);
            listener.OnPeerDisconnected(oldNetPeer, new DisconnectInfo { Reason = DisconnectReason.Timeout });
            Assert.Equal(0, chats);
            Assert.Single(room.Game.Left);
            Assert.True(newState.Joined);
            Assert.Equal(1, room.Adapter.ConnectionCount);
            Assert.Equal(1, room.Pump.ActiveTunnelCount);
        }

        [Fact]
        public void HostSessionRetiresTheOldMemberBeforeAcceptingAReplacementGeneration()
        {
            var transport = new ScopedTransport();
            var game = new StubHostGame();
            var host = new HostSession(transport, game, new HostOptions());
            var old = new HostConnection(1, 101, 1, 101);
            var replacement = new HostConnection(1, 102, 2, 102);
            var join = new JoinRequestMsg { ModVersion = GameBuildCatalog.ModVersion }.Encode();
            transport.Open(old);
            transport.Deliver(old, join);
            Assert.Equal(1, host.JoinedPlayerCount);
            transport.Open(replacement);
            Assert.Single(game.Left);
            Assert.Equal(0, host.JoinedPlayerCount);
            transport.Deliver(old, join);
            transport.Close(old);
            Assert.Equal(0, host.JoinedPlayerCount);
            transport.Deliver(replacement, join);
            Assert.Equal(1, host.JoinedPlayerCount);
            transport.Close(old);
            transport.Open(old);
            Assert.True(host.TryGetPeer(1, out var peer));
            Assert.Equal(102UL, peer.SteamId);
            Assert.True(peer.Joined);
            Assert.Single(game.Left);
            host.Dispose();
        }

        [Fact]
        public void DeathReportRequiresBothCurrentConnectionAndCurrentRound()
        {
            var transport = new ScopedTransport();
            var host = new HostSession(transport, new StubHostGame(), new HostOptions());
            var old = new HostConnection(1, 101, 1, 101);
            var replacement = new HostConnection(1, 102, 2, 102);
            var join = new JoinRequestMsg { ModVersion = GameBuildCatalog.ModVersion }.Encode();
            transport.Open(old);
            transport.Deliver(old, join);
            Assert.True(host.BeginLoad("SceneX"));
            transport.Deliver(old, new LoadCompleteMsg { RoundId = host.RoundId, SceneId = "SceneX" }.Encode());
            Assert.Equal(SessionState.InGame, host.State);
            uint previousRound = host.RoundId;
            Assert.True(host.SuspendSessionToLobby("next round"));
            Assert.True(host.BeginLoad("SceneX"));
            transport.Deliver(old, new LoadCompleteMsg { RoundId = host.RoundId, SceneId = "SceneX" }.Encode());
            Assert.Equal(SessionState.InGame, host.State);
            Assert.NotEqual(previousRound, host.RoundId);
            transport.Open(replacement);
            transport.Deliver(replacement, join);

            var reports = new List<(byte PlayerId, uint RoundId, uint DeathId)>();
            host.DeathStateReceived += (pid, msg) => reports.Add((pid, msg.RoundId, msg.DeathId));
            var death = new DeathStateMsg { RoundId = host.RoundId, DeathId = 7, State = TeamPlayerObservation.WaitingRespawn };
            transport.Deliver(old, death.Encode());
            death.RoundId = previousRound;
            transport.Deliver(replacement, death.Encode());
            Assert.Empty(reports);

            death.RoundId = host.RoundId;
            transport.Deliver(replacement, death.Encode());
            Assert.Equal(((byte)1, host.RoundId, 7u), Assert.Single(reports));
            host.Dispose();
        }

        [Fact]
        public void FailedGuestCanReconnectAsLateJoinWhileOtherGuestStarts()
        {
            using var room = new Room(3);
            var ready = room.Add(101, autoJoin: true);
            var failed = room.Add(102, autoJoin: true);
            room.WaitFor(() => ready.Session.State == SessionState.Lobby && failed.Session.State == SessionState.Lobby);
            failed.Game.LoadState = ClientLoadState.InvalidScene;
            Assert.True(room.Session.BeginLoad("SceneX"));
            room.WaitFor(() => ready.Session.State == SessionState.InGame && failed.Session.State == SessionState.Closed);
            Assert.Equal(DisconnectReasonCode.Timeout, Assert.Single(room.Game.Left).Reason);

            var retry = room.Add(102, autoJoin: true);
            room.WaitFor(() => retry.Session.State == SessionState.InGame);
            Assert.Equal(room.Session.RoundId, retry.Session.RoundId);
            Assert.Empty(retry.Game.LoadedScenes);
        }

        [Fact]
        public void HelloCountByteBudgetAndTimeoutReleaseUnidentifiedLinks()
        {
            using var room = new Room(2);
            var idle = new List<InMemorySnsLink>();
            for (int i = 0; i <= PumpProtocol.MaxPendingLinks; i++) idle.Add(room.Network.Connect((ulong)i + 100, Room.HostSteam));
            room.Poll();
            Assert.True(idle[PumpProtocol.MaxPendingLinks].IsClosed);
            Assert.False(idle[0].IsClosed);
            var data = new byte[PumpProtocol.MaxDatagramBytes];
            for (int i = 0; i <= PumpProtocol.HelloByteBudget / data.Length; i++) Assert.True(idle[0].Send(data, data.Length, reliable: false));
            room.Poll();
            Assert.True(idle[0].IsClosed);
            room.Now = PumpProtocol.HelloTimeoutSeconds;
            room.Poll();
            Assert.All(idle, link => Assert.True(link.IsClosed));
            Assert.Equal(0, room.Pump.ActiveTunnelCount);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AnUnjoinedTunnelReleasesItsReservationOnTimeOrByteLimit(bool flood)
        {
            using var room = new Room(2);
            var guest = room.Add(101, connectLnl: false);
            room.WaitFor(() => guest.Pump.State == ClientPumpState.Open);
            Assert.Equal(1, room.Pump.ActiveTunnelCount);
            if (flood)
            {
                var data = new byte[PumpProtocol.MaxDatagramBytes];
                for (int i = 0; i <= PumpProtocol.JoinByteBudget / data.Length; i++) Assert.True(guest.Link.Send(data, data.Length, reliable: false));
            }
            else room.Now = PumpProtocol.JoinTimeoutSeconds;
            room.WaitFor(() => guest.Pump.State == ClientPumpState.Closed);
            Assert.Equal(0, room.Pump.ActiveTunnelCount);
            AssertPortReleased(guest.Pump.ListenPort);
            var next = room.Add(102, autoJoin: true);
            room.WaitFor(() => next.Session.State == SessionState.Lobby);
            Assert.Equal(1, next.Session.LocalPlayerId);
        }

        [Fact]
        public void FailedWelcomeDeliveryDoesNotLeakTheOnlySlot()
        {
            using var room = new Room(2);
            room.Listener.FailNextWelcome = true;
            var failed = room.Add(101);
            room.WaitFor(() => failed.Pump.State == ClientPumpState.Rejected);
            Assert.Equal(PumpRejectReason.InternalError, failed.Pump.RejectReason);
            Assert.Equal(0, room.Pump.ActiveTunnelCount);
            Assert.Equal(0, room.Adapter.ConnectionCount);
            var client = room.Add(101, autoJoin: true);
            room.WaitFor(() => client.Session.State == SessionState.Lobby);
            Assert.Equal(1, client.Session.LocalPlayerId);
        }

        [Fact]
        public void OversizeSnsMessagesAreDiscardedWithoutBlockingTheNextFrame()
        {
            Assert.False(SnsMessageLimits.Fits(int.MaxValue, PumpProtocol.MaxDatagramBytes));
            Assert.False(SnsMessageLimits.Fits(PumpProtocol.MaxDatagramBytes + 1, int.MaxValue));
            using var room = new Room(2);
            var guest = room.Add(101, autoJoin: true);
            var data = new byte[PumpProtocol.MaxDatagramBytes + 1];
            Assert.True(guest.Link.Send(data, data.Length, reliable: true));
            room.WaitFor(() => guest.Session.State == SessionState.Lobby);
            Assert.Equal(1, room.Pump.Metrics.DropTooLarge);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ClientEndpointStaysPinnedAndTerminalCloseReleasesThePort(bool configureEndpoint)
        {
            var network = new InMemorySnsNetwork();
            using var listener = network.CreateHostListener(Room.HostSteam);
            var link = network.Connect(101, Room.HostSteam);
            var host = listener.AcceptPending();
            using var client = new ClientPump(link, new PumpHello());
            using var legitimate = BindLoopback();
            using var other = BindLoopback();
            if (configureEndpoint) client.AttachLiteNet((IPEndPoint)legitimate.LocalEndPoint);
            client.Poll();
            var welcome = PumpCodec.EncodeWelcome(new PumpWelcome { PlayerId = new PlayerIdValue(1) });
            Assert.True(host.Send(welcome, welcome.Length, reliable: true));
            client.Poll();
            var endpoint = new IPEndPoint(IPAddress.Loopback, client.ListenPort);
            if (configureEndpoint) other.SendTo(new byte[] { 1 }, endpoint);
            legitimate.SendTo(new byte[] { 2 }, endpoint);
            WaitUntil(() => { client.Poll(); return client.Metrics.LnlToSnsMessages == 1; });
            other.SendTo(new byte[] { 3 }, endpoint);
            WaitUntil(() => { client.Poll(); return client.Metrics.DropUnexpectedSource == (configureEndpoint ? 2 : 1); });
            Assert.Equal(legitimate.LocalEndPoint, client.LiteNetEndPoint);
            Assert.Equal(1, client.Metrics.LnlToSnsMessages);
            host.Close(0, "test close");
            client.Poll();
            Assert.Equal(ClientPumpState.Closed, client.State);
            AssertPortReleased(endpoint.Port);
        }

        private static Socket BindLoopback()
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            return socket;
        }

        private static void AssertPortReleased(int port)
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
        }

        private static void WaitUntil(Func<bool> done)
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 5000)
            {
                if (done()) return;
                Thread.Sleep(2);
            }
            Assert.True(done(), "Loopback operation timed out");
        }

        private sealed class TestListener : ISnsLinkListener
        {
            private readonly InMemorySnsListener _inner;
            public bool FailNextWelcome;
            public bool RouteReady = true;
            public TestListener(InMemorySnsListener inner) => _inner = inner;
            public ISnsLink AcceptPending()
            {
                if (!RouteReady) return null;
                var link = (InMemorySnsLink)_inner.AcceptPending();
                if (link != null && FailNextWelcome)
                {
                    link.FailReliableSend = true;
                    FailNextWelcome = false;
                }
                return link;
            }
            public void Poll() => _inner.Poll();
            public void Dispose() => _inner.Dispose();
        }

        private sealed class ScopedTransport : IHostPacketTransport
        {
            public event Action<HostConnection> ConnectionOpened;
            public event Action<HostConnection, DisconnectReasonCode> ConnectionClosed;
            public event Action<HostConnection, PacketChannel, byte[]> ConnectionPacketReceived;
            event Action<byte> IPacketTransport.PeerConnected { add { } remove { } }
            event Action<byte, DisconnectReasonCode> IPacketTransport.PeerDisconnected { add { } remove { } }
            event Action<byte, PacketChannel, byte[]> IPacketTransport.PacketReceived { add { } remove { } }

            public void Open(HostConnection connection) => ConnectionOpened?.Invoke(connection);
            public void Close(HostConnection connection) => ConnectionClosed?.Invoke(connection, DisconnectReasonCode.Timeout);
            public void Deliver(HostConnection connection, byte[] data) => ConnectionPacketReceived?.Invoke(connection, PacketChannel.Control, data);
            public void Poll() { }
            public void CompleteJoin(HostConnection connection) { }
            public void RejectJoin(HostConnection connection, JoinRejectReason reason, string message) => Assert.Fail(reason + ": " + message);
            public void Send(byte peerId, PacketChannel channel, PacketDelivery delivery, byte[] data) { }
            public void DisconnectPeer(byte peerId, DisconnectReasonCode reason) { }
        }

        private sealed class Room : IDisposable
        {
            public const ulong HostSteam = 51;
            public readonly HashSet<ulong> Members = new HashSet<ulong>();
            public readonly InMemorySnsNetwork Network = new InMemorySnsNetwork(HostSteam);
            public readonly List<NetPeer> HostPeers = new List<NetPeer>();
            public readonly LiteNetTransport Net = new LiteNetTransport();
            public readonly StubHostGame Game = new StubHostGame();
            public readonly LobbyAdmission Admission;
            public readonly TestListener Listener;
            public readonly HostPump Pump;
            public readonly HostPacketAdapter Adapter;
            public readonly HostSession Session;
            public double Now;
            private readonly List<Guest> _guests = new List<Guest>();

            public Room(int capacity = ProtocolConstants.MaxPlayers)
            {
                Admission = new LobbyAdmission(() => Now, Members.Contains, null);
                Listener = new TestListener(Network.CreateHostListener(HostSteam));
                Pump = new HostPump(Listener, new DelegatePumpHandshakeValidator(Validate), capacity, () => Now);
                Net.StartHost(Pump);
                Pump.AttachLiteNet(new IPEndPoint(IPAddress.Loopback, Net.LocalPort));
                Adapter = new HostPacketAdapter(Net, Pump);
                Net.PeerConnected += HostPeers.Add;
                Session = new HostSession(Adapter, Game, new HostOptions { MaxPlayers = (byte)capacity, Admission = Admission });
            }

            private PumpValidationResult Validate(PumpHandshakeRequest req)
            {
                if (!Members.Contains(req.RemoteSteamId)) return PumpValidationResult.Reject(PumpRejectReason.NotMember, "missing");
                if (!Admission.PasswordMatches(req.Hello.PasswordProof)) return PumpValidationResult.Reject(PumpRejectReason.InvalidPassword, "bad password");
                if (Admission.GetApproval(req.RemoteSteamId, req.Hello.ClientNonce) == JoinApprovalState.Pending)
                    return PumpValidationResult.Reject(PumpRejectReason.PendingApproval, "pending");
                if (!Admission.CanUseApproval(req.RemoteSteamId, req.Hello.ClientNonce))
                    return PumpValidationResult.Reject(PumpRejectReason.ApprovalRejected, "denied");
                return req.FreePlayerId.Value != 0 ? PumpValidationResult.Accept(req.FreePlayerId) : PumpValidationResult.Reject(PumpRejectReason.LobbyFull, "full");
            }

            public Guest Add(ulong steamId, bool autoJoin = false, bool connectLnl = true, bool delayRoute = false)
            {
                Members.Add(steamId);
                var guest = new Guest(steamId, Network.Connect(steamId, HostSteam), (byte)Session.Options.MaxPlayers, autoJoin, connectLnl, delayRoute, () => Now);
                _guests.Add(guest);
                return guest;
            }

            public void Poll()
            {
                Adapter.Poll();
                foreach (var guest in _guests) guest.Adapter.Poll();
            }
            public void WaitFor(Func<bool> condition) => WaitUntil(() => { Poll(); return condition(); });
            public void Dispose()
            {
                foreach (var guest in _guests) guest.Dispose();
                Session.Dispose();
                Adapter.Dispose();
                Pump.Dispose();
                Net.Dispose();
                Listener.Dispose();
            }
        }

        private sealed class Guest : IDisposable
        {
            public readonly ulong SteamId;
            public readonly InMemorySnsLink Link;
            public readonly DelayedConnectLink DelayedLink;
            public readonly ClientPump Pump;
            public readonly LiteNetTransport Net = new LiteNetTransport();
            public readonly ClientPacketAdapter Adapter;
            public readonly ClientSession Session;
            public readonly StubClientGame Game = new StubClientGame();
            public NetPeer Peer { get; private set; }

            public Guest(ulong steamId, InMemorySnsLink link, byte maxPlayers, bool autoJoin, bool connectLnl, bool delayRoute, Func<double> now)
            {
                SteamId = steamId;
                Link = link;
                if (delayRoute) DelayedLink = new DelayedConnectLink(link);
                Pump = new ClientPump((ISnsLink)DelayedLink ?? link, new PumpHello { ClientNonce = steamId }, now);
                Net.StartClient();
                Pump.AttachLiteNet(new IPEndPoint(IPAddress.Loopback, Net.LocalPort));
                Adapter = new ClientPacketAdapter(Net, Pump);
                if (autoJoin)
                {
                    Session = new ClientSession(Adapter, Game, new ClientOptions { ClientNonce = steamId, ExpectedMaxPlayers = maxPlayers });
                    Session.Joined += Pump.CompleteJoin;
                }
                if (connectLnl) Pump.Opened += (_, token) => Peer = Net.Connect("127.0.0.1", Pump.ListenPort, token);
            }

            public void SendJoin()
            {
                var data = new JoinRequestMsg { ClientNonce = SteamId, ModVersion = GameBuildCatalog.ModVersion }.Encode();
                Net.Send(Peer, TransportChannel.Control, TransportDelivery.ReliableOrdered, data, 0, data.Length);
            }
            public void Dispose()
            {
                Session?.Dispose();
                Adapter.Dispose();
                Pump.Dispose();
                Net.Dispose();
            }
        }
    }
}
