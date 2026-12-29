using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace InariOnline.Transport
{
    /// <summary>
    /// 房主侧回环数据报泵：
    /// - 监听 SNS 连接；通过 PumpHello/PumpWelcome 可靠握手校验并分配 PlayerId 与 pumpToken；
    /// - 为每个通过握手的客人创建一个独立的 127.0.0.1:0 UDP socket 去和本机 LiteNetLib 监听端口通信，
    ///   这样 LiteNetLib 看到的每个 NetPeer 都有唯一的回环源端口；
    /// - SNS 收到的数据报 → 对应客人的回环 socket → LiteNetLib；
    ///   LiteNetLib 回发的数据报 → 对应回环 socket → SNS 不可靠消息。
    /// 所有方法必须在同一线程调用（主线程 Poll 或专用泵线程，二选一）。
    /// </summary>
    public sealed class HostPump : IPeerTokenSource, IDisposable
    {
        private sealed class Tunnel
        {
            public LinkState State;
            public PlayerIdValue PlayerId;
            public ulong RemoteSteamId;
            public string Token;
            public Socket Loopback;
            public IPEndPoint LoopbackEndPoint;
            public IPEndPoint LnlEndPoint;
            public bool OpenNotified;
        }

        private sealed class LinkState
        {
            public ISnsLink Link;
            public Tunnel Tunnel;
            public bool Dead;
        }

        private readonly ISnsLinkListener _listener;
        private readonly IPumpHandshakeValidator _validator;
        private readonly int _maxPlayers;
        private readonly List<LinkState> _links = new List<LinkState>();
        private readonly Dictionary<IPEndPoint, Tunnel> _tunnelsByEndPoint = new Dictionary<IPEndPoint, Tunnel>();
        private readonly Dictionary<ulong, Tunnel> _tunnelsByConn = new Dictionary<ulong, Tunnel>();
        private readonly byte[] _snsBuffer = new byte[2048];
        private readonly byte[] _loopBuffer = new byte[2048];
        private IPEndPoint _lnlEndPoint;
        private bool _disposed;

        public TunnelMetrics Metrics { get; } = new TunnelMetrics();
        public int ActiveTunnelCount => _tunnelsByConn.Count;
        public IPEndPoint LiteNetEndPoint => _lnlEndPoint;

        public event Action<PlayerIdValue, ulong> PeerOpened;
        public event Action<PlayerIdValue, ulong, string> PeerClosed;
        public event Action<ulong, PumpRejectReason> HandshakeRejected;

        public HostPump(ISnsLinkListener listener, IPumpHandshakeValidator validator, int maxPlayers)
        {
            _listener = listener ?? throw new ArgumentNullException(nameof(listener));
            _validator = validator ?? throw new ArgumentNullException(nameof(validator));
            if (maxPlayers < 2 || maxPlayers > 4) throw new ArgumentOutOfRangeException(nameof(maxPlayers), "maxPlayers must be 2..4");
            _maxPlayers = maxPlayers;
        }

        /// <summary>在 LiteNetLib 房主 NetManager 成功绑定回环端口后调用。</summary>
        public void AttachLiteNet(IPEndPoint lnlEndPoint)
        {
            if (lnlEndPoint == null) throw new ArgumentNullException(nameof(lnlEndPoint));
            if (!IPAddress.IsLoopback(lnlEndPoint.Address)) throw new ArgumentException("LiteNetLib endpoint must be loopback", nameof(lnlEndPoint));
            _lnlEndPoint = lnlEndPoint;
        }

        /// <summary>供 LiteNetLib 的 OnConnectionRequest 校验连接 key（pumpToken）。</summary>
        public bool TryGetToken(IPEndPoint remoteEndPoint, out string token)
        {
            token = null;
            if (remoteEndPoint == null) return false;
            if (_tunnelsByEndPoint.TryGetValue(remoteEndPoint, out var tunnel))
            {
                token = tunnel.Token;
                return true;
            }
            return false;
        }

        /// <summary>供上层把 LiteNetLib 的 NetPeer 映射回 PlayerId。</summary>
        public bool TryGetPlayerId(IPEndPoint remoteEndPoint, out PlayerIdValue playerId)
        {
            if (remoteEndPoint != null && _tunnelsByEndPoint.TryGetValue(remoteEndPoint, out var tunnel))
            {
                playerId = tunnel.PlayerId;
                return true;
            }
            playerId = default;
            return false;
        }

        /// <summary>按 SteamID 查当前已通过隧道握手的客人 PlayerId（房主踢人用）。</summary>
        public bool TryGetPlayerIdBySteam(ulong remoteSteamId, out PlayerIdValue playerId)
        {
            foreach (var t in _tunnelsByConn.Values)
            {
                if (t.RemoteSteamId == remoteSteamId) { playerId = t.PlayerId; return true; }
            }
            playerId = default;
            return false;
        }

        /// <summary>按 PlayerId 反查 SteamID（语音设置按 SteamID 持久化静音/音量用）。</summary>
        public bool TryGetSteamIdByPlayerId(byte playerId, out ulong remoteSteamId)
        {
            foreach (var t in _tunnelsByConn.Values)
            {
                if (t.PlayerId.Value == playerId) { remoteSteamId = t.RemoteSteamId; return true; }
            }
            remoteSteamId = 0;
            return false;
        }

        public void Poll()
        {
            if (_disposed) return;
            _listener.Poll();

            ISnsLink accepted;
            while ((accepted = _listener.AcceptPending()) != null)
            {
                _links.Add(new LinkState { Link = accepted });
            }

            for (int i = _links.Count - 1; i >= 0; i--)
            {
                var state = _links[i];
                if (_disposed) return;
                if (state.Dead) { _links.RemoveAt(i); continue; }

                if (!state.Link.IsConnected)
                {
                    CloseLink(state, "sns-closed");
                    _links.RemoveAt(i);
                    continue;
                }

                // 1) 从 SNS 连接读取消息
                int guard = 0;
                while (state.Link.IsConnected && guard++ < 256)
                {
                    int n;
                    bool reliable;
                    int lane;
                    try
                    {
                        n = state.Link.Receive(_snsBuffer, out reliable, out lane);
                    }
                    catch (Exception)
                    {
                        CloseLink(state, "sns-receive-error");
                        break;
                    }
                    if (n <= 0) break;
                    if (lane != 0) continue; // 泳道 1 是语音（由语音层处理），泵只处理泳道 0
                    HandleSnsMessage(state, reliable, n);
                    if (state.Dead) break;
                }

                if (state.Dead)
                {
                    _links.RemoveAt(i);
                    continue;
                }

                // 2) 从 LiteNetLib 方向读取回环数据报并送往 SNS
                if (state.Tunnel != null)
                {
                    DrainLoopback(state.Tunnel);
                    if (!state.Link.IsConnected)
                    {
                        CloseLink(state, "sns-closed");
                        _links.RemoveAt(i);
                    }
                }
            }
        }

        private void HandleSnsMessage(LinkState state, bool reliable, int length)
        {
            if (state.Tunnel != null)
            {
                if (length < 1 || length > PumpProtocol.MaxDatagramBytes)
                {
                    Metrics.DropTooLarge++;
                    return;
                }
                try
                {
                    state.Tunnel.Loopback.SendTo(_snsBuffer, 0, length, SocketFlags.None, state.Tunnel.LnlEndPoint);
                    Metrics.SnsToLnlMessages++;
                }
                catch (SocketException)
                {
                    // 非阻塞 socket 发送队列满：丢弃，LiteNetLib 会重传可靠包
                    Metrics.SnsSendDropped++;
                }
                return;
            }

            // 未 Open：只接受可靠的握手消息
            if (!reliable)
            {
                Metrics.DropNotOpen++;
                return;
            }
            if (!PumpCodec.TryDecodeHello(_snsBuffer, 0, length, out var hello))
            {
                // 畸形握手：直接拒绝，不进入隧道
                RejectAndClose(state, PumpRejectReason.InvalidHandshake, "invalid pump hello");
                return;
            }
            OnHello(state, hello);
        }

        private void OnHello(LinkState state, PumpHello hello)
        {
            if (_lnlEndPoint == null)
            {
                RejectAndClose(state, PumpRejectReason.InternalError, "host transport not ready");
                return;
            }
            if (hello.PumpVersion != PumpProtocol.Version)
            {
                RejectAndClose(state, PumpRejectReason.VersionMismatch, $"pump protocol {hello.PumpVersion} != {PumpProtocol.Version}");
                return;
            }

            PumpValidationResult result;
            try
            {
                result = _validator.Validate(new PumpHandshakeRequest
                {
                    Hello = hello,
                    RemoteSteamId = state.Link.RemoteSteamId,
                    CurrentGuestCount = _tunnelsByConn.Count,
                    MaxPlayers = _maxPlayers
                });
            }
            catch (Exception ex)
            {
                RejectAndClose(state, PumpRejectReason.InternalError, "validator error: " + ex.GetType().Name);
                return;
            }

            if (result == null || !result.Accepted)
            {
                var reason = result?.Reason ?? PumpRejectReason.InternalError;
                RejectAndClose(state, reason, result?.Message ?? "rejected");
                return;
            }
            if (result.PlayerId.Value == 0)
            {
                RejectAndClose(state, PumpRejectReason.InvalidHandshake, "player id 0 is reserved for host");
                return;
            }
            foreach (var existing in _tunnelsByConn.Values)
            {
                if (existing.PlayerId == result.PlayerId)
                {
                    RejectAndClose(state, PumpRejectReason.InvalidHandshake, "player id already in use");
                    return;
                }
            }
            if (_tunnelsByConn.Count >= _maxPlayers - 1)
            {
                RejectAndClose(state, PumpRejectReason.LobbyFull, "room is full");
                return;
            }

            Socket sock = null;
            try
            {
                sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
                {
                    Blocking = false,
                    SendBufferSize = 1 << 20,
                    ReceiveBufferSize = 1 << 20
                };
                sock.Bind(new IPEndPoint(IPAddress.Loopback, 0));

                var tokenBytes = new byte[PumpProtocol.TokenBytes];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(tokenBytes);
                var token = ToHex(tokenBytes);

                var tunnel = new Tunnel
                {
                    State = state,
                    PlayerId = result.PlayerId,
                    RemoteSteamId = state.Link.RemoteSteamId,
                    Token = token,
                    Loopback = sock,
                    LoopbackEndPoint = (IPEndPoint)sock.LocalEndPoint,
                    LnlEndPoint = _lnlEndPoint
                };

                var welcomeBytes = PumpCodec.EncodeWelcome(new PumpWelcome
                {
                    PlayerId = tunnel.PlayerId,
                    PumpToken = tokenBytes,
                    HostTick = 0
                });
                if (!state.Link.Send(welcomeBytes, welcomeBytes.Length, reliable: true))
                {
                    sock.Dispose();
                    RejectAndClose(state, PumpRejectReason.InternalError, "failed to send welcome");
                    return;
                }

                state.Tunnel = tunnel;
                _tunnelsByConn[state.Link.ConnectionId] = tunnel;
                _tunnelsByEndPoint[tunnel.LoopbackEndPoint] = tunnel;
                tunnel.OpenNotified = true;
                Metrics.HandshakesAccepted++;
                PeerOpened?.Invoke(tunnel.PlayerId, tunnel.RemoteSteamId);
            }
            catch (Exception ex)
            {
                sock?.Dispose();
                Metrics.HandshakesRejected++;
                RejectAndClose(state, PumpRejectReason.InternalError, "tunnel setup failed: " + ex.GetType().Name);
            }
        }

        private void RejectAndClose(LinkState state, PumpRejectReason reason, string message)
        {
            Metrics.HandshakesRejected++;
            var bytes = PumpCodec.EncodeReject(new PumpReject { Reason = reason, Message = message });
            try { state.Link.Send(bytes, bytes.Length, reliable: true); } catch { /* ignore */ }
            HandshakeRejected?.Invoke(state.Link.RemoteSteamId, reason);
            try { state.Link.Close((int)reason, message); } catch { /* ignore */ }
            state.Dead = true;
        }

        private void DrainLoopback(Tunnel tunnel)
        {
            if (tunnel.Loopback == null) return;
            int guard = 0;
            try
            {
                while (guard++ < 256)
                {
                    if (tunnel.Loopback.Available <= 0) break;
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int n = tunnel.Loopback.ReceiveFrom(_loopBuffer, ref from);
                    if (n <= 0) break;
                    if (!(from is IPEndPoint fromEp) || !fromEp.Equals(tunnel.LnlEndPoint))
                    {
                        // 只接受 LiteNetLib 监听端点的回包，防止本机其他进程注入
                        Metrics.DropUnexpectedSource++;
                        continue;
                    }
                    if (n > PumpProtocol.MaxDatagramBytes)
                    {
                        Metrics.DropTooLarge++;
                        continue;
                    }
                    if (!tunnel.State.Link.Send(_loopBuffer, n, reliable: false))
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
                // WouldBlock 等：留待下次 Poll
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void CloseLink(LinkState state, string reason)
        {
            state.Dead = true;
            var tunnel = state.Tunnel;
            if (tunnel == null) return;

            _tunnelsByConn.Remove(state.Link.ConnectionId);
            _tunnelsByEndPoint.Remove(tunnel.LoopbackEndPoint);
            state.Tunnel = null;
            try { tunnel.Loopback?.Dispose(); } catch { /* ignore */ }
            if (tunnel.OpenNotified)
            {
                PeerClosed?.Invoke(tunnel.PlayerId, tunnel.RemoteSteamId, reason);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var state in _links)
            {
                if (state.Tunnel != null)
                {
                    CloseLink(state, "pump-disposed");
                }
                try { state.Link.Close(0, "host shutting down"); } catch { /* ignore */ }
            }
            _links.Clear();
            _tunnelsByConn.Clear();
            _tunnelsByEndPoint.Clear();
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
