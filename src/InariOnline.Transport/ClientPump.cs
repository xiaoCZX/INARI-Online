using System;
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
        private readonly ISnsLink _link;
        private readonly byte[] _helloBytes;
        private readonly byte[] _snsBuffer = new byte[2048];
        private readonly byte[] _loopBuffer = new byte[2048];
        private Socket _loopback;
        private IPEndPoint _lnlEndPoint;
        private bool _helloSent;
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

        public ClientPump(ISnsLink link, PumpHello hello)
        {
            _link = link ?? throw new ArgumentNullException(nameof(link));
            if (hello == null) throw new ArgumentNullException(nameof(hello));
            _helloBytes = PumpCodec.EncodeHello(hello);

            _loopback = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            {
                Blocking = false,
                SendBufferSize = 1 << 20,
                ReceiveBufferSize = 1 << 20
            };
            _loopback.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            ListenPort = ((IPEndPoint)_loopback.LocalEndPoint).Port;
        }

        public void Poll()
        {
            if (_disposed) return;
            if (State == ClientPumpState.Rejected || State == ClientPumpState.Closed) return;

            // 外层 SNS 连接可能仍在 Connecting/FindingRoute：此时 IsConnected=false 但 IsClosed=false，必须继续等待，
            // 不能当成断开处理（真实 Steam P2P 建连需要时间；旧实现会在这里误判 sns-closed 导致永远连不上）。
            if (!_helloSent && _link.IsConnected)
            {
                if (!_link.Send(_helloBytes, _helloBytes.Length, reliable: true))
                {
                    return; // 发送队列暂时不可用，下次重试
                }
                _helloSent = true;
                State = ClientPumpState.HelloSent;
            }

            // 先读取连接上已有的消息：即使底层刚刚关闭，也要先把 Reject/Welcome 读出来
            if (_helloSent && DrainLinkMessages()) return;

            if (_link.IsClosed)
            {
                TransitionClosed("sns-closed");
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
                    TransitionClosed("sns-closed");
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
                if (n <= 0) return false;
                if (lane != 0) continue; // 泳道 1 是语音，客户端泵只处理泳道 0
                HandleLinkMessage(reliable, n);
                if (State == ClientPumpState.Rejected || State == ClientPumpState.Closed) return true;
            }
            return false;
        }

        private void HandleLinkMessage(bool reliable, int length)
        {
            if (State == ClientPumpState.Open)
            {
                if (_lnlEndPoint == null)
                {
                    Metrics.DropNotOpen++; // 本地 LiteNetLib 还没发第一个包，不知道回发地址
                    return;
                }
                if (length < 1 || length > PumpProtocol.MaxDatagramBytes)
                {
                    Metrics.DropTooLarge++;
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
                PumpToken = ToHex(welcome.PumpToken);
                State = ClientPumpState.Open;
                Opened?.Invoke(PlayerId, PumpToken);
                return;
            }
            if (PumpCodec.TryDecodeReject(_snsBuffer, 0, length, out var reject))
            {
                RejectReason = reject.Reason;
                RejectMessage = reject.Message;
                State = ClientPumpState.Rejected;
                try { _link.Close((int)reject.Reason, reject.Message); } catch { /* ignore */ }
                Rejected?.Invoke(reject.Reason, reject.Message);
                return;
            }

            // 未知/畸形消息：握手阶段直接关闭，避免被错误数据带入 Open
            RejectReason = PumpRejectReason.InvalidHandshake;
            RejectMessage = "invalid handshake response";
            State = ClientPumpState.Rejected;
            try { _link.Close((int)RejectReason, RejectMessage); } catch { /* ignore */ }
            Rejected?.Invoke(RejectReason, RejectMessage);
        }

        private void DrainLoopback()
        {
            if (_loopback == null) return;
            int guard = 0;
            try
            {
                while (guard++ < 256)
                {
                    if (_loopback.Available <= 0) break;
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int n = _loopback.ReceiveFrom(_loopBuffer, ref from);
                    if (n <= 0) break;
                    if (!(from is IPEndPoint fromEp) || !IPAddress.IsLoopback(fromEp.Address))
                    {
                        Metrics.DropUnexpectedSource++;
                        continue;
                    }
                    if (n > PumpProtocol.MaxDatagramBytes)
                    {
                        Metrics.DropTooLarge++;
                        continue;
                    }
                    // 只与本地 LiteNetLib 客户端通信；端点变化（LNL 重连）时更新
                    _lnlEndPoint = fromEp;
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
            Closed?.Invoke(reason);
        }

        public void Close()
        {
            if (_disposed) return;
            if (State != ClientPumpState.Rejected && State != ClientPumpState.Closed)
            {
                State = ClientPumpState.Closed;
            }
            try { _link.Close(0, "client pump closed"); } catch { /* ignore */ }
            try { _loopback?.Dispose(); } catch { /* ignore */ }
            _loopback = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _link.Close(0, "client pump disposed"); } catch { /* ignore */ }
            try { _loopback?.Dispose(); } catch { /* ignore */ }
            _loopback = null;
        }

        private static string ToHex(byte[] bytes)
        {
            var chars = new char[bytes.Length * 2];
            const string alphabet = "0123456789abcdef";
            for (int i = 0; i < bytes.Length; i++)
            {
                chars[i * 2] = alphabet[bytes[i] >> 4];
                chars[i * 2 + 1] = alphabet[bytes[i] & 0xF];
            }
            return new string(chars);
        }
    }
}
