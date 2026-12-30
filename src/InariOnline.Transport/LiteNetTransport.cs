using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using InariOnline.Core.Protocol;
using LiteNetLib;
using LiteNetLib.Utils;

namespace InariOnline.Transport
{
    /// <summary>LiteNetLib 通道号（与协议文档一致）。</summary>
    public enum TransportChannel : byte
    {
        Control = 0,
        Events = 1,
        Snapshots = 2,
        Input = 3,
        Baseline = 4,
        Avatar = 5,
        Voice = 6
    }

    public enum TransportDelivery : byte
    {
        /// <summary>
        /// LiteNetLib 的 Sequenced：不可靠、按通道去重保序、旧包直接丢弃。
        /// 注意：LiteNetLib 1.3.5 的 DeliveryMethod.Unreliable 不携带通道号（总是在通道 0 收到），
        /// 因此需要独立通道的不可靠数据（输入、快照）统一使用本模式，映射到 DeliveryMethod.Sequenced。
        /// </summary>
        UnreliableSequenced = 0,
        ReliableOrdered = 1,
        ReliableUnordered = 2
    }

    /// <summary>房主侧把 LiteNetLib 连接 key 映射到回环泵隧道（由 HostPump 实现）。</summary>
    public interface IPeerTokenSource
    {
        bool TryGetToken(IPEndPoint remoteEndPoint, out string token);
    }

    public interface ITransport : IDisposable
    {
        bool IsHost { get; }
        int LocalPort { get; }
        event Action<NetPeer> PeerConnected;
        event Action<NetPeer, DisconnectReason> PeerDisconnected;
        event Action<NetPeer, TransportChannel, byte[]> PacketReceived;
        void Poll();
        NetPeer Connect(string address, int port, string key);
        void Send(NetPeer peer, TransportChannel channel, TransportDelivery delivery, byte[] data, int offset, int length);
        void Stop();
    }

    /// <summary>
    /// LiteNetLib 1.3.5 的薄封装：只用于本机回环地址（127.0.0.1），外层由回环泵接到 Steam P2P。
    /// 强制 MTU=1024、关闭 MTU 发现，保证每个 UDP 数据报都能装进 Steam 的单个不可靠消息。
    /// </summary>
    public sealed class LiteNetTransport : INetEventListener, ITransport
    {
        internal sealed class PeerComparer : IEqualityComparer<NetPeer>
        {
            public static readonly PeerComparer Instance = new PeerComparer();
            public bool Equals(NetPeer a, NetPeer b) => ReferenceEquals(a, b);
            public int GetHashCode(NetPeer peer) => RuntimeHelpers.GetHashCode(peer);
        }

        public const int Mtu = 1024;
        public const byte ChannelCount = 7; // Control/Events/Snapshots/Input/Baseline/Avatar/Voice

        private NetManager _net;
        private IPeerTokenSource _tokens;
        private NetPeer _pendingClientPeer;
        private readonly Dictionary<NetPeer, string> _acceptedTokens = new Dictionary<NetPeer, string>(PeerComparer.Instance);
        private bool _disposed;

        public bool IsHost { get; private set; }
        public int LocalPort { get; private set; }
        public NetManager Manager => _net;
        public long PacketsReceived { get; private set; }
        public long PacketsSent { get; private set; }
        public long BytesReceived { get; private set; }
        public long BytesSent { get; private set; }
        public int RejectedConnectionRequests { get; private set; }

        public event Action<NetPeer> PeerConnected;
        public event Action<NetPeer, DisconnectReason> PeerDisconnected;
        public event Action<NetPeer, TransportChannel, byte[]> PacketReceived;

        private NetManager CreateManager()
        {
            return new NetManager(this)
            {
                IPv6Enabled = false,
                MtuOverride = Mtu,
                MtuDiscovery = false,
                ChannelsCount = ChannelCount,
                AutoRecycle = true,
                UpdateTime = 15,
                PingInterval = 1000,
                DisconnectTimeout = 15000, // 场景切换/加载卡顿可能超过 5 秒，放宽到 15 秒避免误判断线（真正断线由重连与 owner 检测兜底）
                SimulatePacketLoss = false,
                SimulateLatency = false
            };
        }

        /// <summary>房主：绑定 127.0.0.1 的临时端口。成功后把 LocalPort 交给 HostPump.AttachLiteNet。</summary>
        public void StartHost(IPeerTokenSource tokenSource)
        {
            ThrowIfStarted();
            _tokens = tokenSource ?? throw new ArgumentNullException(nameof(tokenSource));
            IsHost = true;
            _net = CreateManager();
            if (!_net.Start(IPAddress.Loopback, IPAddress.IPv6Any, 0))
                throw new InvalidOperationException("LiteNetLib failed to bind loopback UDP port");
            LocalPort = _net.LocalPort;
        }

        /// <summary>客人：绑定 127.0.0.1 临时端口，后续调用 Connect 连到本机 ClientPump.ListenPort。</summary>
        public void StartClient()
        {
            ThrowIfStarted();
            IsHost = false;
            _net = CreateManager();
            if (!_net.Start(IPAddress.Loopback, IPAddress.IPv6Any, 0))
                throw new InvalidOperationException("LiteNetLib failed to bind loopback UDP port");
            LocalPort = _net.LocalPort;
        }

        public NetPeer Connect(string address, int port, string key)
        {
            if (_net == null) throw new InvalidOperationException("Transport not started");
            if (IsHost) throw new InvalidOperationException("Host cannot call Connect");
            _pendingClientPeer = _net.Connect(address, port, key);
            return _pendingClientPeer;
        }

        public void Poll()
        {
            if (_disposed || _net == null) return;
            _net.PollEvents();
        }

        internal bool IsCurrentClientPeer(NetPeer peer) => peer != null && ReferenceEquals(_pendingClientPeer, peer);
        internal bool TryGetAcceptedToken(NetPeer peer, out string token) => _acceptedTokens.TryGetValue(peer, out token);

        internal void Disconnect(NetPeer peer)
        {
            _acceptedTokens.Remove(peer);
            _net?.DisconnectPeerForce(peer);
        }

        internal void DisconnectClient()
        {
            var peer = _pendingClientPeer;
            _pendingClientPeer = null;
            if (peer != null) Disconnect(peer);
        }

        public void Send(NetPeer peer, TransportChannel channel, TransportDelivery delivery, byte[] data, int offset, int length)
        {
            if (_disposed || _net == null) return;
            if (peer == null) throw new ArgumentNullException(nameof(peer));
            if ((byte)channel >= ChannelCount) throw new ArgumentOutOfRangeException(nameof(channel));
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (offset < 0 || length < 0 || offset + length > data.Length) throw new ArgumentOutOfRangeException(nameof(length));
            // 可靠发送窗口之外只保留少量待发语音分片，弱网下由接收端丢弃未完成的帧。
            if (channel == TransportChannel.Voice && delivery == TransportDelivery.ReliableUnordered &&
                peer.GetPacketsCountInReliableQueue((byte)channel, ordered: false) >= VoiceConstants.MaxFragments) return;
            peer.Send(data, offset, length, (byte)channel, ToDeliveryMethod(delivery));
            PacketsSent++;
            BytesSent += length;
        }

        public void Stop()
        {
            if (_net == null) return;
            try { _net.Stop(); } catch { /* ignore */ }
            _net = null;
            _pendingClientPeer = null;
            _acceptedTokens.Clear();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
        }

        private void ThrowIfStarted()
        {
            if (_net != null) throw new InvalidOperationException("Transport already started");
            if (_disposed) throw new ObjectDisposedException(nameof(LiteNetTransport));
        }

        private static DeliveryMethod ToDeliveryMethod(TransportDelivery delivery)
        {
            switch (delivery)
            {
                case TransportDelivery.UnreliableSequenced: return DeliveryMethod.Sequenced;
                case TransportDelivery.ReliableOrdered: return DeliveryMethod.ReliableOrdered;
                case TransportDelivery.ReliableUnordered: return DeliveryMethod.ReliableUnordered;
                default: throw new ArgumentOutOfRangeException(nameof(delivery));
            }
        }

        // ---- INetEventListener ----

        void INetEventListener.OnPeerConnected(NetPeer peer)
        {
            PeerConnected?.Invoke(peer);
        }

        void INetEventListener.OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            if (peer != null) _acceptedTokens.Remove(peer);
            PeerDisconnected?.Invoke(peer, disconnectInfo.Reason);
        }

        void INetEventListener.OnNetworkError(IPEndPoint endPoint, SocketError socketError)
        {
        }

        void INetEventListener.OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            var payload = reader.GetRemainingBytes();
            PacketsReceived++;
            BytesReceived += payload.Length;
            if (channelNumber < ChannelCount)
            {
                PacketReceived?.Invoke(peer, (TransportChannel)channelNumber, payload);
            }
        }

        void INetEventListener.OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
        {
        }

        void INetEventListener.OnNetworkLatencyUpdate(NetPeer peer, int latency)
        {
        }

        void INetEventListener.OnConnectionRequest(ConnectionRequest request)
        {
            if (!IsHost || _tokens == null)
            {
                RejectedConnectionRequests++;
                request.Reject();
                return;
            }
            try
            {
                if (_tokens.TryGetToken(request.RemoteEndPoint, out var token) && !string.IsNullOrEmpty(token))
                {
                    var peer = request.AcceptIfKey(token);
                    if (peer != null) _acceptedTokens[peer] = token;
                }
                else
                {
                    RejectedConnectionRequests++;
                    request.Reject();
                }
            }
            catch (Exception)
            {
                RejectedConnectionRequests++;
                try { request.Reject(); } catch { /* ignore */ }
            }
        }
    }
}
