using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace InariOnline.Transport
{
    public enum ClientPumpState
    {
        WaitingForLink,
        HelloSent,
        Open,
        Rejected,
        Closed
    }

    /// <summary>
    /// 客人侧回环数据报泵：
    /// - SNS 连接建立后发送可靠 PumpHello；收到 PumpWelcome 后拿到 playerId 与 pumpToken；
    /// - 绑定一个 127.0.0.1:0 回环 UDP socket 供本机 LiteNetLib 客户端连接（Connect 到 ListenPort + pumpToken）；
    /// - LiteNetLib 发到 ListenPort 的数据报 → SNS 不可靠消息；SNS 收到的数据报 → 回发给 LiteNetLib 的源端点。
    /// </summary>
    public sealed class ClientPump : IDisposable
    {
        internal const string JoinTimeoutReason = "join-timeout";
        private readonly ISnsLink _link;
        private readonly Func<double> _now;
        private readonly byte[] _helloBytes;
        private readonly byte[] _snsBuffer = new byte[PumpProtocol.MaxDatagramBytes];
        private readonly byte[] _loopBuffer = new byte[PumpProtocol.MaxDatagramBytes + 1];
        private Socket _loopback;
        private IPEndPoint _lnlEndPoint;
        private double _deadline;
        private bool _linkEstablished;
        private bool _disposed;

        public ClientPumpState State { get; private set; } = ClientPumpState.WaitingForLink;
        public PlayerIdValue PlayerId { get; private set; }
        public string PumpToken { get; private set; }
        public PumpRejectReason RejectReason { get; private set; }
        public string RejectMessage { get; private set; }
        /// <summary>本地 LiteNetLib 客户端应连接的回环端口。</summary>
        public int ListenPort { get; private set; }
        public TunnelMetrics Metrics { get; } = new TunnelMetrics();
        public IPEndPoint LiteNetEndPoint => _lnlEndPoint;

        public event Action<PlayerIdValue, string> Opened;
        public event Action<PumpRejectReason, string> Rejected;
        public event Action<string> Closed;

        public ClientPump(ISnsLink link, PumpHello hello, Func<double> now = null)
        {
            _link = link ?? throw new ArgumentNullException(nameof(link));
            if (hello == null) throw new ArgumentNullException(nameof(hello));
            _helloBytes = PumpCodec.EncodeHello(hello);
            _now = now ?? (() => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
            _deadline = _now() + PumpProtocol.JoinTimeoutSeconds;

            _loopback = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
            try
            {
                _loopback.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                ListenPort = ((IPEndPoint)_loopback.LocalEndPoint).Port;
            }
            catch { ReleaseSocket(); throw; }
        }

        public void AttachLiteNet(IPEndPoint endpoint)
        {
            if (endpoint == null || !IPAddress.Loopback.Equals(endpoint.Address) || endpoint.Port == 0)
                throw new ArgumentException("LiteNetLib endpoint must be IPv4 loopback", nameof(endpoint));
            if (_lnlEndPoint != null && !_lnlEndPoint.Equals(endpoint)) throw new InvalidOperationException("LiteNetLib endpoint is already fixed");
            _lnlEndPoint = new IPEndPoint(endpoint.Address, endpoint.Port);
        }

        public void Poll()
        {
            if (_disposed) return;
            if (State == ClientPumpState.Rejected || State == ClientPumpState.Closed) return;

            // 外层 SNS 连接可能仍在 Connecting/FindingRoute：此时 IsConnected=false 但 IsClosed=false，必须继续等待，
            // 不能当成断开处理（真实 Steam P2P 建连需要时间；旧实现会在这里误判 sns-closed 导致永远连不上）。
            double now = _now();
            if (State == ClientPumpState.WaitingForLink && _link.IsConnected)
            {
                if (!_linkEstablished)
                {
                    _linkEstablished = true;
                    _deadline = now + PumpProtocol.HelloTimeoutSeconds;
                }
                if (_link.Send(_helloBytes, _helloBytes.Length, reliable: true)) State = ClientPumpState.HelloSent;
            }

            // 先读取连接上已有的消息：即使底层刚刚关闭，也要先把 Reject/Welcome 读出来
            if (State != ClientPumpState.WaitingForLink && DrainLinkMessages()) return;

            if (_link.IsClosed)
            {
                OnLinkClosed();
                return;
            }
            if (now >= _deadline)
            {
                TransitionClosed(JoinTimeoutReason);
                return;
            }
            if (!_link.IsConnected)
            {
                return; // 仍在建立 P2P 连接（Connecting / FindingRoute）
            }

            if (State == ClientPumpState.Open)
            {
                DrainLoopback();
                if (_link.IsClosed || !_link.IsConnected)
                {
                    if (DrainLinkMessages()) return;
                    OnLinkClosed();
                }
            }
        }

        private bool DrainLinkMessages()
        {
            int guard = 0;
            while (guard++ < 256)
            {
                int n;
                bool reliable;
                int lane;
                try
                {
                    n = _link.Receive(_snsBuffer, out reliable, out lane);
                }
                catch (Exception)
                {
                    TransitionClosed("sns-receive-error");
                    return true;
                }
                if (n == 0) return false;
                if (!SnsMessageLimits.Fits(n, _snsBuffer.Length)) { Metrics.DropTooLarge++; continue; }
                if (lane != 0) continue; // 泳道 1 是语音，客户端泵只处理泳道 0
                HandleLinkMessage(reliable, n);
                if (State == ClientPumpState.Rejected || State == ClientPumpState.Closed) return true;
            }
            return false;
        }

        private void HandleLinkMessage(bool reliable, int length)
        {
            if (reliable && PumpCodec.TryDecodeReject(_snsBuffer, 0, length, out var reject))
            {
                Reject(reject.Reason, reject.Message);
                return;
            }
            if (State == ClientPumpState.Open)
            {
                if (reliable) return;
                if (_lnlEndPoint == null)
                {
                    Metrics.DropNotOpen++; // 本地 LiteNetLib 还没发第一个包，不知道回发地址
                    return;
                }
                try
                {
                    _loopback.SendTo(_snsBuffer, 0, length, SocketFlags.None, _lnlEndPoint);
                    Metrics.SnsToLnlMessages++;
                }
                catch (SocketException)
                {
                    Metrics.SnsSendDropped++;
                }
                return;
            }

            if (!reliable)
            {
                Metrics.DropNotOpen++;
                return;
            }

            if (PumpCodec.TryDecodeWelcome(_snsBuffer, 0, length, out var welcome))
            {
                PlayerId = welcome.PlayerId;
                PumpToken = HostPump.ToHex(welcome.PumpToken);
                State = ClientPumpState.Open;
                _deadline = _now() + PumpProtocol.JoinTimeoutSeconds;
                Opened?.Invoke(PlayerId, PumpToken);
                return;
            }
            Reject(PumpRejectReason.InvalidHandshake, "invalid handshake response");
        }

        private void Reject(PumpRejectReason reason, string message)
        {
            RejectReason = reason;
            RejectMessage = message;
            State = ClientPumpState.Rejected;
            ReleaseSocket();
            try { _link.Close(0, message); } catch (Exception) { }
            Rejected?.Invoke(reason, message);
        }

        private void OnLinkClosed()
        {
            int reason = _link.RemoteCloseReason;
            if (reason > 0 && reason <= byte.MaxValue && Enum.IsDefined(typeof(PumpRejectReason), (byte)reason))
                Reject((PumpRejectReason)reason, "host closed the tunnel");
            else
                TransitionClosed("sns-closed");
        }

        private void DrainLoopback()
        {
            if (_loopback == null) return;
            int guard = 0;
            try
            {
                while (guard++ < 256)
                {
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int n;
                    try { n = _loopback.ReceiveFrom(_loopBuffer, ref from); }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize) { Metrics.DropTooLarge++; continue; }
                    if (!(from is IPEndPoint fromEp) || !IPAddress.Loopback.Equals(fromEp.Address) ||
                        (_lnlEndPoint != null && !_lnlEndPoint.Equals(fromEp)))
                    {
                        Metrics.DropUnexpectedSource++;
                        continue;
                    }
                    if (!SnsMessageLimits.Fits(n, _loopBuffer.Length))
                    {
                        Metrics.DropTooLarge++;
                        continue;
                    }
                    _lnlEndPoint ??= fromEp;
                    if (!_link.Send(_loopBuffer, n, reliable: false))
                    {
                        Metrics.SnsSendDropped++;
                    }
                    else
                    {
                        Metrics.LnlToSnsMessages++;
                    }
                }
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void TransitionClosed(string reason)
        {
            if (State == ClientPumpState.Rejected || State == ClientPumpState.Closed) return;
            State = ClientPumpState.Closed;
            ReleaseSocket();
            try { _link.Close(0, reason); } catch (Exception) { }
            Closed?.Invoke(reason);
        }

        /// <summary>JoinAccepted 到达后结束建连计时，后续断线由 SNS/LiteNetLib 检测。</summary>
        public void CompleteJoin()
        {
            if (State == ClientPumpState.Open) _deadline = double.PositiveInfinity;
        }

        public void Close()
        {
            if (_disposed) return;
            if (State != ClientPumpState.Rejected && State != ClientPumpState.Closed)
            {
                State = ClientPumpState.Closed;
            }
            try { _link.Close(0, "client pump closed"); } catch (Exception) { }
            ReleaseSocket();
        }

        public void Dispose()
        {
            if (_disposed) return;
            Close();
            _disposed = true;
        }

        private void ReleaseSocket()
        {
            _loopback?.Dispose();
            _loopback = null;
        }
    }
}
