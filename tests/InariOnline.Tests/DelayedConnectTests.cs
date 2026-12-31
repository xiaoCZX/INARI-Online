using System.Net;
using InariOnline.Transport;
using Xunit;

namespace InariOnline.Tests
{
    /// <summary>模拟真实 Steam SNS：ConnectP2P 后先处于 Connecting/FindingRoute（IsConnected=false 但尚未关闭），过一会儿才 Connected。</summary>
    public sealed class DelayedConnectLink : ISnsLink
    {
        private readonly ISnsLink _inner;
        public bool ConnectedFlag;
        public bool ClosedFlag;
        public DelayedConnectLink(ISnsLink inner) => _inner = inner;
        public void SetConnected() => ConnectedFlag = true;
        public void SetClosed() { ClosedFlag = true; ConnectedFlag = false; }
        public ulong ConnectionId => _inner.ConnectionId;
        public ulong RemoteSteamId => _inner.RemoteSteamId;
        public bool IsConnected => ConnectedFlag && _inner.IsConnected;
        public bool IsClosed => ClosedFlag || (ConnectedFlag && _inner.IsClosed);
        public bool Send(byte[] data, int length, bool reliable) => ConnectedFlag && _inner.Send(data, length, reliable);
        public int Receive(byte[] buffer, out bool reliable, out int lane) => _inner.Receive(buffer, out reliable, out lane);
        public int RemoteCloseReason => _inner.RemoteCloseReason;
        public void Close(int reason, string debug, bool linger = false) => _inner.Close(reason, debug, linger);
    }

    public class DelayedConnectTests
    {
        [Fact]
        public void ClientPump_Waits_While_SteamP2P_IsFindingRoute_Instead_Of_Closing()
        {
            var network = new InMemorySnsNetwork(1001UL);
            var listener = network.CreateHostListener(1001UL);
            var hostPump = new HostPump(listener, new DelegatePumpHandshakeValidator(req =>
                req.RemoteSteamId == 2002UL ? PumpValidationResult.Accept(new PlayerIdValue(1)) : PumpValidationResult.Reject(PumpRejectReason.NotMember, "x")), 2);
            hostPump.AttachLiteNet(new IPEndPoint(IPAddress.Loopback, 59999)); // 不需要真实 LNL，仅验证握手

            var raw = network.Connect(2002UL, 1001UL);
            var delayed = new DelayedConnectLink(raw);
            var hello = new PumpHello { LobbyId = 42, SessionNonce = 7, ClientNonce = 1, ModVersion = "0.1.0" };
            var pump = new ClientPump(delayed, hello);
            bool closedEvent = false;
            pump.Closed += _ => closedEvent = true;

            // ConnectP2P 刚返回：仍在 Connecting/FindingRoute
            hostPump.Poll();
            pump.Poll();
            pump.Poll();
            Assert.Equal(ClientPumpState.WaitingForLink, pump.State);
            Assert.False(closedEvent);

            // SNS 变为 Connected：发送 Hello → 房主回 Welcome → Open
            delayed.SetConnected();
            pump.Poll();
            Assert.Equal(ClientPumpState.HelloSent, pump.State);
            hostPump.Poll();
            pump.Poll();
            Assert.Equal(ClientPumpState.Open, pump.State);
            Assert.Equal((byte)1, pump.PlayerId.Value);
            Assert.Equal(32, pump.PumpToken.Length);
            Assert.True(hostPump.ActiveTunnelCount == 1);
            Assert.False(closedEvent);
            pump.Dispose();
            hostPump.Dispose();
        }

        [Fact]
        public void ClientPump_Closes_When_Sns_Connection_Fails_Before_Connected()
        {
            var network = new InMemorySnsNetwork(1001UL);
            var raw = network.Connect(2002UL, 1001UL);
            var delayed = new DelayedConnectLink(raw);
            var pump = new ClientPump(delayed, new PumpHello { LobbyId = 42, SessionNonce = 7 });
            string reason = null;
            pump.Closed += r => reason = r;
            pump.Poll();
            Assert.Equal(ClientPumpState.WaitingForLink, pump.State);
            delayed.SetClosed();
            pump.Poll();
            Assert.Equal(ClientPumpState.Closed, pump.State);
            Assert.Equal("sns-closed", reason);
            pump.Dispose();
        }

        [Theory]
        [InlineData(ClientPumpState.WaitingForLink, PumpProtocol.JoinTimeoutSeconds)]
        [InlineData(ClientPumpState.HelloSent, PumpProtocol.HelloTimeoutSeconds)]
        [InlineData(ClientPumpState.Open, PumpProtocol.JoinTimeoutSeconds)]
        public void EachUnfinishedClientHandshakePhaseTimesOut(ClientPumpState phase, int seconds)
        {
            var network = new InMemorySnsNetwork(1001UL);
            var listener = network.CreateHostListener(1001UL);
            var delayed = new DelayedConnectLink(network.Connect(2002UL, 1001UL));
            double now = 0;
            using var pump = new ClientPump(delayed, new PumpHello { LobbyId = 42, SessionNonce = 7 }, () => now);
            if (phase != ClientPumpState.WaitingForLink) delayed.SetConnected();
            pump.Poll();
            if (phase == ClientPumpState.Open)
            {
                var welcome = PumpCodec.EncodeWelcome(new PumpWelcome { PlayerId = new PlayerIdValue(1) });
                Assert.True(listener.AcceptPending().Send(welcome, welcome.Length, reliable: true));
                pump.Poll();
            }
            Assert.Equal(phase, pump.State);
            now = seconds - 0.1;
            pump.Poll();
            Assert.Equal(phase, pump.State);
            now = seconds;
            pump.Poll();
            Assert.Equal(ClientPumpState.Closed, pump.State);
        }
    }
}
