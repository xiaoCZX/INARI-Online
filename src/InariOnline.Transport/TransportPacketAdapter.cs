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
    public sealed class HostPacketAdapter : IHostPacketTransport, IDisposable
    {
        private sealed class Binding
        {
            public NetPeer Peer;
            public HostConnection Connection;
        }

        private readonly LiteNetTransport _transport;
        private readonly HostPump _pump;
        private readonly Dictionary<byte, Binding> _byPlayer = new Dictionary<byte, Binding>();
        private readonly Dictionary<NetPeer, Binding> _byPeer = new Dictionary<NetPeer, Binding>(LiteNetTransport.PeerComparer.Instance);
        public int ConnectionCount => _byPlayer.Count;
        public long UnmappedPeers { get; private set; }

        public event Action<byte> PeerConnected;
        public event Action<byte, DisconnectReasonCode> PeerDisconnected;
        public event Action<byte, PacketChannel, byte[]> PacketReceived;
        public event Action<HostConnection> ConnectionOpened;
        public event Action<HostConnection, DisconnectReasonCode> ConnectionClosed;
        public event Action<HostConnection, PacketChannel, byte[]> ConnectionPacketReceived;

        public HostPacketAdapter(LiteNetTransport transport, HostPump pump)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _pump = pump ?? throw new ArgumentNullException(nameof(pump));
            _transport.PeerConnected += OnPeerConnected;
            _transport.PeerDisconnected += OnPeerDisconnected;
            _transport.PacketReceived += OnPacket;
            _pump.TunnelClosing += OnTunnelClosing;
        }

        public void Poll()
        {
            _pump.Poll();
            _transport.Poll();
        }

        private void OnPeerConnected(NetPeer peer)
        {
            var endpoint = new IPEndPoint(peer.Address, peer.Port);
            if (_byPeer.ContainsKey(peer)) return;
            if (_transport.TryGetAcceptedToken(peer, out var token) && _pump.TryGetConnection(endpoint, token, out var connection) &&
                !_byPlayer.ContainsKey(connection.PlayerId))
            {
                var binding = new Binding { Peer = peer, Connection = connection };
                _byPlayer.Add(connection.PlayerId, binding);
                _byPeer.Add(peer, binding);
                ConnectionOpened?.Invoke(connection);
                PeerConnected?.Invoke(connection.PlayerId);
            }
            else
            {
                UnmappedPeers++;
                _transport.Disconnect(peer);
            }
        }

        private void OnPeerDisconnected(NetPeer peer, DisconnectReason reason)
        {
            if (peer != null && _byPeer.TryGetValue(peer, out var binding))
                _pump.CloseTunnel(binding.Connection, DisconnectReasonMapper.Map(reason));
        }

        private void OnTunnelClosing(HostConnection connection, DisconnectReasonCode reason)
        {
            if (!_byPlayer.TryGetValue(connection.PlayerId, out var binding) || !binding.Connection.Matches(connection)) return;
            _byPeer.Remove(binding.Peer);
            _byPlayer.Remove(connection.PlayerId);
            try { _transport.Disconnect(binding.Peer); }
            finally
            {
                ConnectionClosed?.Invoke(connection, reason);
                PeerDisconnected?.Invoke(connection.PlayerId, reason);
            }
        }

        private void OnPacket(NetPeer peer, TransportChannel channel, byte[] data)
        {
            if (_byPeer.TryGetValue(peer, out var binding))
            {
                ConnectionPacketReceived?.Invoke(binding.Connection, (PacketChannel)(byte)channel, data);
                if (_byPeer.ContainsKey(peer)) PacketReceived?.Invoke(binding.Connection.PlayerId, (PacketChannel)(byte)channel, data);
            }
        }

        public void CompleteJoin(HostConnection connection) => _pump.CompleteJoin(connection);

        public void RejectJoin(HostConnection connection, JoinRejectReason reason, string message) => _pump.RejectJoin(connection, reason, message);

        public bool TryGetRoundTripTime(byte peerId, out int rttMs)
        {
            if (_byPlayer.TryGetValue(peerId, out var binding)) { rttMs = binding.Peer.RoundTripTime; return true; }
            rttMs = 0;
            return false;
        }

        public void Send(byte peerId, PacketChannel channel, PacketDelivery delivery, byte[] data)
        {
            if (data == null) return;
            if (!_byPlayer.TryGetValue(peerId, out var binding)) return;
            _transport.Send(binding.Peer, (TransportChannel)(byte)channel, (TransportDelivery)(byte)delivery, data, 0, data.Length);
        }

        public void DisconnectPeer(byte peerId, DisconnectReasonCode reason)
        {
            if (_byPlayer.TryGetValue(peerId, out var binding)) _pump.CloseTunnel(binding.Connection, reason);
        }

        public void Dispose()
        {
            _pump.TunnelClosing -= OnTunnelClosing;
            _transport.PacketReceived -= OnPacket;
            _transport.PeerDisconnected -= OnPeerDisconnected;
            _transport.PeerConnected -= OnPeerConnected;
            _byPeer.Clear();
            _byPlayer.Clear();
        }
    }

    /// <summary>客人侧适配器：对端固定为 peer 0（房主）。Poll() 同时驱动 ClientPump 与 LiteNetLib。</summary>
    public sealed class ClientPacketAdapter : IPacketTransport, IDisposable
    {
        private readonly LiteNetTransport _transport;
        private readonly ClientPump _pump;
        private NetPeer _hostPeer;

        public bool IsConnected => _hostPeer != null && _pump.State == ClientPumpState.Open;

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
            _pump.Closed += OnPumpClosed;
            _pump.Rejected += OnPumpRejected;
        }

        public void Poll()
        {
            _pump.Poll();
            _transport.Poll();
        }

        private void OnPeerConnected(NetPeer peer)
        {
            if (_pump.State != ClientPumpState.Open || !_transport.IsCurrentClientPeer(peer) || _hostPeer != null) return;
            _hostPeer = peer;
            PeerConnected?.Invoke(ClientSession.HostPeerId);
        }

        private void OnPeerDisconnected(NetPeer peer, DisconnectReason reason)
        {
            if (_pump.State != ClientPumpState.Open || !_transport.IsCurrentClientPeer(peer)) return;
            _hostPeer = null;
            _pump.Close();
            PeerDisconnected?.Invoke(ClientSession.HostPeerId, DisconnectReasonMapper.Map(reason));
        }

        private void OnPacket(NetPeer peer, TransportChannel channel, byte[] data)
        {
            if (!ReferenceEquals(peer, _hostPeer) || _pump.State != ClientPumpState.Open) return;
            PacketReceived?.Invoke(ClientSession.HostPeerId, (PacketChannel)(byte)channel, data);
        }

        public void Send(byte peerId, PacketChannel channel, PacketDelivery delivery, byte[] data)
        {
            if (data == null || peerId != ClientSession.HostPeerId || _hostPeer == null) return;
            _transport.Send(_hostPeer, (TransportChannel)(byte)channel, (TransportDelivery)(byte)delivery, data, 0, data.Length);
        }

        public void DisconnectPeer(byte peerId, DisconnectReasonCode reason)
        {
            ClosePeer();
            _pump.Close();
        }

        private void OnPumpClosed(string reason)
        {
            ClosePeer();
            PeerDisconnected?.Invoke(ClientSession.HostPeerId, reason == ClientPump.JoinTimeoutReason
                ? DisconnectReasonCode.Timeout : DisconnectReasonCode.TransportClosed);
        }

        private void OnPumpRejected(PumpRejectReason reason, string message) => ClosePeer();

        private void ClosePeer()
        {
            _hostPeer = null;
            _transport.DisconnectClient();
        }

        public void Dispose()
        {
            _pump.Rejected -= OnPumpRejected;
            _pump.Closed -= OnPumpClosed;
            _transport.PacketReceived -= OnPacket;
            _transport.PeerDisconnected -= OnPeerDisconnected;
            _transport.PeerConnected -= OnPeerConnected;
        }
    }
}
