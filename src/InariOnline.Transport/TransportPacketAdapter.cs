using System;
using System.Collections.Generic;
using System.Net;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using LiteNetLib;

namespace InariOnline.Transport
{
    /// <summary>LNL DisconnectReason → 协议 DisconnectReasonCode。</summary>
    public static class DisconnectReasonMapper
    {
        public static DisconnectReasonCode Map(DisconnectReason reason)
        {
            switch (reason)
            {
                case DisconnectReason.Timeout: return DisconnectReasonCode.Timeout;
                case DisconnectReason.RemoteConnectionClose: return DisconnectReasonCode.RemoteClosed;
                case DisconnectReason.DisconnectPeerCalled: return DisconnectReasonCode.LocalClosed;
                case DisconnectReason.ConnectionRejected:
                case DisconnectReason.ConnectionFailed: return DisconnectReasonCode.RemoteClosed;
                default: return DisconnectReasonCode.TransportClosed;
            }
        }
    }

    /// <summary>
    /// 房主侧适配器：把「回环泵 + LiteNetLib（NetPeer）」适配为会话层使用的 IPacketTransport。
    /// PlayerId 由 HostPump 在隧道握手时分派，LiteNetLib 连接建立后按回环端点反查 PlayerId 并建立映射。
    /// Poll() 同时驱动回环泵与 LiteNetLib。
    /// </summary>
    public sealed class HostPacketAdapter : IPacketTransport
    {
        private readonly LiteNetTransport _transport;
        private readonly HostPump _pump;
        private readonly Dictionary<byte, NetPeer> _peerByPlayer = new Dictionary<byte, NetPeer>();
        private readonly Dictionary<NetPeer, byte> _playerByPeer = new Dictionary<NetPeer, byte>();
        public long UnmappedPeers { get; private set; }

        public event Action<byte> PeerConnected;
        public event Action<byte, DisconnectReasonCode> PeerDisconnected;
        public event Action<byte, PacketChannel, byte[]> PacketReceived;

        public HostPacketAdapter(LiteNetTransport transport, HostPump pump)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _pump = pump ?? throw new ArgumentNullException(nameof(pump));
            _transport.PeerConnected += OnPeerConnected;
            _transport.PeerDisconnected += OnPeerDisconnected;
            _transport.PacketReceived += OnPacket;
        }

        public void Poll()
        {
            _pump.Poll();
            _transport.Poll();
        }

        private void OnPeerConnected(NetPeer peer)
        {
            var endpoint = new IPEndPoint(peer.Address, peer.Port);
            if (_pump.TryGetPlayerId(endpoint, out var pid) && pid.Value != 0)
            {
                _peerByPlayer[pid.Value] = peer;
                _playerByPeer[peer] = pid.Value;
                PeerConnected?.Invoke(pid.Value);
            }
            else
            {
                UnmappedPeers++;
            }
        }

        private void OnPeerDisconnected(NetPeer peer, DisconnectReason reason)
        {
            if (!_playerByPeer.TryGetValue(peer, out var pid)) return;
            _playerByPeer.Remove(peer);
            if (_peerByPlayer.TryGetValue(pid, out var mapped) && ReferenceEquals(mapped, peer)) _peerByPlayer.Remove(pid);
            PeerDisconnected?.Invoke(pid, DisconnectReasonMapper.Map(reason));
        }

        private void OnPacket(NetPeer peer, TransportChannel channel, byte[] data)
        {
            if (_playerByPeer.TryGetValue(peer, out var pid))
            {
                PacketReceived?.Invoke(pid, (PacketChannel)(byte)channel, data);
            }
        }

        public bool TryGetRoundTripTime(byte peerId, out int rttMs)
        {
            if (_peerByPlayer.TryGetValue(peerId, out var peer)) { rttMs = peer.RoundTripTime; return true; }
            rttMs = 0;
            return false;
        }

        public void Send(byte peerId, PacketChannel channel, PacketDelivery delivery, byte[] data)
        {
            if (data == null) return;
            if (!_peerByPlayer.TryGetValue(peerId, out var peer)) return;
            _transport.Send(peer, (TransportChannel)(byte)channel, (TransportDelivery)(byte)delivery, data, 0, data.Length);
        }

        public void DisconnectPeer(byte peerId, DisconnectReasonCode reason)
        {
            if (_peerByPlayer.TryGetValue(peerId, out var peer))
            {
                try { _transport.Manager?.DisconnectPeer(peer); } catch { /* ignore */ }
            }
        }
    }

    /// <summary>客人侧适配器：对端固定为 peer 0（房主）。Poll() 同时驱动 ClientPump 与 LiteNetLib。</summary>
    public sealed class ClientPacketAdapter : IPacketTransport
    {
        private readonly LiteNetTransport _transport;
        private readonly ClientPump _pump;
        private NetPeer _hostPeer;
        private bool _raisedConnected;

        public event Action<byte> PeerConnected;
        public event Action<byte, DisconnectReasonCode> PeerDisconnected;
        public event Action<byte, PacketChannel, byte[]> PacketReceived;

        public ClientPacketAdapter(LiteNetTransport transport, ClientPump pump)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _pump = pump ?? throw new ArgumentNullException(nameof(pump));
            _transport.PeerConnected += OnPeerConnected;
            _transport.PeerDisconnected += OnPeerDisconnected;
            _transport.PacketReceived += OnPacket;
        }

        public void Poll()
        {
            _pump.Poll();
            _transport.Poll();
        }

        private void OnPeerConnected(NetPeer peer)
        {
            _hostPeer = peer;
            if (_raisedConnected) return;
            _raisedConnected = true;
            PeerConnected?.Invoke(ClientSession.HostPeerId);
        }

        private void OnPeerDisconnected(NetPeer peer, DisconnectReason reason)
        {
            if (!ReferenceEquals(peer, _hostPeer) && _hostPeer != null) return;
            _hostPeer = null;
            PeerDisconnected?.Invoke(ClientSession.HostPeerId, DisconnectReasonMapper.Map(reason));
        }

        private void OnPacket(NetPeer peer, TransportChannel channel, byte[] data)
        {
            if (_hostPeer != null && !ReferenceEquals(peer, _hostPeer)) return;
            PacketReceived?.Invoke(ClientSession.HostPeerId, (PacketChannel)(byte)channel, data);
        }

        public void Send(byte peerId, PacketChannel channel, PacketDelivery delivery, byte[] data)
        {
            if (data == null || peerId != ClientSession.HostPeerId || _hostPeer == null) return;
            _transport.Send(_hostPeer, (TransportChannel)(byte)channel, (TransportDelivery)(byte)delivery, data, 0, data.Length);
        }

        public void DisconnectPeer(byte peerId, DisconnectReasonCode reason)
        {
            if (_hostPeer != null)
            {
                try { _transport.Manager?.DisconnectPeer(_hostPeer); } catch { /* ignore */ }
            }
        }
    }
}
