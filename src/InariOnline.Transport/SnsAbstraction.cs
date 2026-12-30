using System;
using System.Collections.Generic;
using System.Threading;

namespace InariOnline.Transport
{
    /// <summary>
    /// 单条 Steam P2P 连接（ISteamNetworkingSockets）的最小抽象：
    /// 一条连接同时承载隧道数据报（泳道 0，不可靠）与语音（泳道 1），
    /// 本接口只处理隧道数据报；握手消息用 Reliable 标志（泳道 0，可靠）。
    /// </summary>
    public interface ISnsLink
    {
        ulong ConnectionId { get; }
        ulong RemoteSteamId { get; }
        bool IsConnected { get; }
        /// <summary>连接是否已经明确关闭/失败（与“仍在 Connecting/FindingRoute 建立中”区分）。</summary>
        bool IsClosed { get; }
        int RemoteCloseReason { get; }
        /// <summary>发送一条有边界的消息。reliable=false 时应使用 Unreliable|NoNagle|NoDelay。</summary>
        bool Send(byte[] data, int length, bool reliable);
        /// <summary>非阻塞取出一条消息。0 表示没有消息，-1 表示消息超过上限并已丢弃。</summary>
        int Receive(byte[] buffer, out bool reliable, out int lane);
        void Close(int reason, string debug, bool linger = false);
    }

    /// <summary>监听端抽象：房主侧接受新连接并把连接交给 HostPump。</summary>
    public interface ISnsLinkListener : IDisposable
    {
        void Poll();
        ISnsLink AcceptPending();
    }

    public sealed class PumpHandshakeRequest
    {
        public PumpHello Hello { get; set; }
        public ulong RemoteSteamId { get; set; }
        public int CurrentGuestCount { get; set; }
        public int MaxPlayers { get; set; }
        public PlayerIdValue FreePlayerId { get; set; }
    }

    public sealed class PumpValidationResult
    {
        public bool Accepted { get; private set; }
        public PlayerIdValue PlayerId { get; private set; }
        public PumpRejectReason Reason { get; private set; }
        public string Message { get; private set; }

        public static PumpValidationResult Accept(PlayerIdValue playerId) =>
            new PumpValidationResult { Accepted = true, PlayerId = playerId };

        public static PumpValidationResult Reject(PumpRejectReason reason, string message) =>
            new PumpValidationResult { Accepted = false, Reason = reason, Message = message ?? string.Empty };
    }

    /// <summary>由上层（大厅/会话层）提供的准入校验：成员身份、nonce、版本、人数等。</summary>
    public interface IPumpHandshakeValidator
    {
        PumpValidationResult Validate(PumpHandshakeRequest request);
    }

    public sealed class DelegatePumpHandshakeValidator : IPumpHandshakeValidator
    {
        private readonly Func<PumpHandshakeRequest, PumpValidationResult> _validate;
        public DelegatePumpHandshakeValidator(Func<PumpHandshakeRequest, PumpValidationResult> validate) => _validate = validate;
        public PumpValidationResult Validate(PumpHandshakeRequest request) => _validate(request);
    }

    public sealed class TunnelMetrics
    {
        public long HandshakesAccepted;
        public long HandshakesRejected;
        public long SnsToLnlMessages;
        public long LnlToSnsMessages;
        public long SnsSendDropped;
        public long DropTooLarge;
        public long DropUnexpectedSource;
        public long DropNotOpen;
    }

    public static class SnsMessageLimits
    {
        public static bool Fits(int length, int bufferLength) => length > 0 && length <= PumpProtocol.MaxDatagramBytes && length <= bufferLength;
    }

    /// <summary>
    /// 内存版 SNS 网络，语义与真实 SNS 的连接消息模型一致（面向连接、消息有边界、可靠/不可靠标志），
    /// 用于在没有 Steam 的情况下对回环泵、LiteNetLib 隧道做可重复的自动化测试。
    /// </summary>
    public sealed class InMemorySnsNetwork
    {
        private readonly object _gate = new object();
        private readonly Queue<InMemorySnsLink> _pending = new Queue<InMemorySnsLink>();
        private ulong _nextConnId = 1;
        private ulong _hostSteamId;

        public InMemorySnsNetwork(ulong hostSteamId = 76561190000000001UL)
        {
            _hostSteamId = hostSteamId;
        }

        public InMemorySnsListener CreateHostListener(ulong hostSteamId)
        {
            _hostSteamId = hostSteamId;
            return new InMemorySnsListener(this);
        }

        /// <summary>模拟客户端调用 ConnectP2P(hostSteamId)：立即建立连接（真实 SNS 在 FindingRoute 后 Connected）。</summary>
        public InMemorySnsLink Connect(ulong clientSteamId, ulong hostSteamId, IPumpHandshakeValidator ignored = null)
        {
            var clientSide = new InMemorySnsLink(this, clientSteamId, hostSteamId, 0);
            var hostSide = new InMemorySnsLink(this, hostSteamId, clientSteamId, clientSide.ConnectionId);
            clientSide.Peer = hostSide;
            hostSide.Peer = clientSide;
            clientSide.Connected = true;
            hostSide.Connected = true;
            lock (_gate)
            {
                _pending.Enqueue(hostSide);
            }
            return clientSide;
        }

        internal InMemorySnsLink AcceptPending()
        {
            lock (_gate)
            {
                while (_pending.Count > 0)
                {
                    var link = _pending.Dequeue();
                    if (!link.IsConnected) continue;
                    return link;
                }
                return null;
            }
        }

        internal ulong NextConnectionId()
        {
            lock (_gate) return _nextConnId++;
        }
    }

    public sealed class InMemorySnsListener : ISnsLinkListener
    {
        private readonly InMemorySnsNetwork _network;
        internal InMemorySnsListener(InMemorySnsNetwork network) => _network = network;
        public void Poll() { }
        public ISnsLink AcceptPending() => _network.AcceptPending();
        public void Dispose() { }
    }

    public sealed class InMemorySnsLink : ISnsLink
    {
        private sealed class Message
        {
            public byte[] Data;
            public bool Reliable;
        }

        private readonly InMemorySnsNetwork _network;
        private readonly object _gate = new object();
        private readonly Queue<Message> _inbox = new Queue<Message>();
        private bool _closed;

        internal InMemorySnsLink Peer;

        public ulong ConnectionId { get; }
        public ulong RemoteSteamId { get; }
        public ulong LocalSteamId { get; }
        public int RemoteCloseReason { get; private set; }
        internal bool Connected;

        /// <summary>测试开关：模拟 SNS 发送队列满时丢弃不可靠消息。</summary>
        public bool DropUnreliable { get; set; }
        public bool FailReliableSend { get; set; }

        internal InMemorySnsLink(InMemorySnsNetwork network, ulong localSteamId, ulong remoteSteamId, ulong connectionId)
        {
            _network = network;
            LocalSteamId = localSteamId;
            RemoteSteamId = remoteSteamId;
            ConnectionId = connectionId == 0 ? network.NextConnectionId() : connectionId;
        }

        public bool IsConnected
        {
            get { lock (_gate) return Connected && !_closed && Peer != null && Peer.Connected && !Peer._closed; }
        }

        // 内存链路没有 Connecting/FindingRoute 阶段：未连接即视为已关闭
        public bool IsClosed => !IsConnected;

        public bool Send(byte[] data, int length, bool reliable)
        {
            if (data == null || length <= 0 || length > data.Length) return false;
            if (!IsConnected) return false;
            if (!reliable && DropUnreliable) return false;
            if (reliable && FailReliableSend) return false;
            var peer = Peer;
            var copy = new byte[length];
            Buffer.BlockCopy(data, 0, copy, 0, length);
            lock (peer._gate)
            {
                if (peer._closed) return false;
                peer._inbox.Enqueue(new Message { Data = copy, Reliable = reliable });
            }
            return true;
        }

        public int Receive(byte[] buffer, out bool reliable, out int lane)
        {
            reliable = false;
            lane = 0;
            lock (_gate)
            {
                if (_inbox.Count == 0) return 0;
                var msg = _inbox.Dequeue();
                if (!SnsMessageLimits.Fits(msg.Data.Length, buffer.Length)) return -1;
                Buffer.BlockCopy(msg.Data, 0, buffer, 0, msg.Data.Length);
                reliable = msg.Reliable;
                return msg.Data.Length;
            }
        }

        public void Close(int reason, string debug, bool linger = false)
        {
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                _inbox.Clear();
            }
            Connected = false;
            var p = Peer;
            if (p != null)
            {
                p.RemoteCloseReason = reason;
                p.Connected = false;
            }
        }

        /// <summary>模拟底层连接中断（拔线/对端关闭）。</summary>
        public void SimulateDisconnect()
        {
            Connected = false;
            var p = Peer;
            if (p != null) p.Connected = false;
        }
    }
}
