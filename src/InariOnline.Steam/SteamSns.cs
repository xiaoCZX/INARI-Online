using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using InariOnline.Transport;
using Steamworks;

namespace InariOnline.Steam
{
    public sealed class SnsQuality
    {
        public bool Available;
        public int PingMs;
        public bool Relayed;
        public uint PopRelayId;
        public float OutPacketsPerSec;
        public float InPacketsPerSec;
        public int PendingUnreliableBytes;
        public int PendingReliableBytes;
        public override string ToString() =>
            Available ? $"ping={PingMs}ms relayed={Relayed} pop={PopRelayId} out={OutPacketsPerSec:0.0}pkt/s in={InPacketsPerSec:0.0}pkt/s pendingU={PendingUnreliableBytes}B pendingR={PendingReliableBytes}B"
                      : "quality unavailable";
    }

    /// <summary>
    /// 基于游戏自带 Steamworks.NET 2025.165.0（SDK 1.65）的 ISteamNetworkingSockets 监听器。
    /// 每个连接对应一个回环泵隧道（泳道 0）；泳道 1 预留给语音。
    /// 所有 Steam 回调都在主线程的 SteamAPI.RunCallbacks() 中触发。
    /// </summary>
    public sealed class SteamSnsListener : ISnsLinkListener
    {
        private readonly bool _forceRelay;
        private readonly Callback<SteamNetConnectionStatusChangedCallback_t> _statusCallback;
        private readonly Dictionary<ulong, SteamSnsLink> _links = new Dictionary<ulong, SteamSnsLink>();
        private readonly Queue<SteamSnsLink> _pending = new Queue<SteamSnsLink>();
        private HSteamListenSocket _listenSocket = HSteamListenSocket.Invalid;
        private bool _disposed;
        private static int _lastDropLogTick;

        public bool ForceRelay => _forceRelay;
        public bool IsListening => _listenSocket.m_HSteamListenSocket != 0;
        public HSteamListenSocket ListenSocket => _listenSocket;
        public int ActiveLinkCount => _links.Count;

        public SteamSnsListener(bool forceRelay = false)
        {
            _forceRelay = forceRelay;
            _statusCallback = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(OnConnectionStatusChanged);
        }

        public bool CreateListenSocket()
        {
            if (IsListening) return true;
            var options = BuildOptions(_forceRelay);
            _listenSocket = SteamNetworkingSockets.CreateListenSocketP2P(0, options.Length, options);
            bool ok = IsListening;
            SteamGateway.Log(ok ? $"[SNS] 监听 socket 已创建 (vport=0, forceRelay={_forceRelay})" : "[SNS] 创建监听 socket 失败");
            return ok;
        }

        public SteamSnsLink ConnectClient(ulong hostSteamId)
        {
            var link = new SteamSnsLink(this, hostSteamId);
            link.StartConnect(hostSteamId);
            return link;
        }

        internal void Register(SteamSnsLink link)
        {
            if (link.ConnectionId == 0) return;
            _links[link.ConnectionId] = link;
        }

        internal void Unregister(SteamSnsLink link)
        {
            if (_links.TryGetValue(link.ConnectionId, out var current) && ReferenceEquals(link, current)) _links.Remove(link.ConnectionId);
        }

        private void OnConnectionStatusChanged(SteamNetConnectionStatusChangedCallback_t data)
        {
            if (_disposed) return;
            uint connId = data.m_hConn.m_HSteamNetConnection;
            bool inbound = IsListening && data.m_info.m_hListenSocket.m_HSteamListenSocket == _listenSocket.m_HSteamListenSocket;
            var state = data.m_info.m_eState;
            ulong remote = data.m_info.m_identityRemote.GetSteamID64();

            if (inbound && state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting)
            {
                if (_links.ContainsKey(connId)) return;
                if (_links.Count >= PumpProtocol.MaxPendingLinks + 3)
                {
                    SteamNetworkingSockets.CloseConnection(data.m_hConn, 0, "too many connections", false);
                    return;
                }
                var accepted = new SteamSnsLink(this, remote, connId);
                accepted.OnStateChanged(state, remote, 0);
                Register(accepted);
                var result = SteamNetworkingSockets.AcceptConnection(data.m_hConn);
                if (result != EResult.k_EResultOK) accepted.Close(0, "accept failed");
                return;
            }

            if (!_links.TryGetValue(connId, out var link)) return;
            bool wasConnected = link.IsConnected;
            link.OnStateChanged(state, remote, data.m_info.m_eEndReason);
            if (inbound && link.IsConnected && !wasConnected) _pending.Enqueue(link);
        }

        public void Poll()
        {
            if (_disposed || !IsListening) return;
            List<SteamSnsLink> expired = null;
            foreach (var link in _links.Values)
                if (!link.IsConnected && Environment.TickCount - link.CreatedAt >= PumpProtocol.JoinTimeoutSeconds * 1000)
                    (expired ??= new List<SteamSnsLink>()).Add(link);
            if (expired != null)
                foreach (var link in expired) link.Close(0, "SNS connection timed out");
        }

        public ISnsLink AcceptPending()
        {
            while (_pending.Count > 0)
            {
                var link = _pending.Dequeue();
                if (link.IsConnected) return link;
            }
            return null;
        }

        internal static SteamNetworkingConfigValue_t[] BuildOptions(bool forceRelay)
        {
            if (!forceRelay) return Array.Empty<SteamNetworkingConfigValue_t>();
            // 仅测试用：关闭 ICE 直连，强制走 Steam Datagram Relay 中继
            return new[]
            {
                new SteamNetworkingConfigValue_t
                {
                    m_eValue = ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_P2P_Transport_ICE_Enable,
                    m_eDataType = ESteamNetworkingConfigDataType.k_ESteamNetworkingConfig_Int32,
                    m_val = new SteamNetworkingConfigValue_t.OptionValue { m_int32 = 0 }
                }
            };
        }

        public static void LogDropThrottled(string message)
        {
            int now = Environment.TickCount;
            if (unchecked(now - _lastDropLogTick) < 1000) return;
            _lastDropLogTick = now;
            SteamGateway.Log(message);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var link in new List<SteamSnsLink>(_links.Values))
            {
                try { link.Close(0, "listener disposed"); } catch { /* ignore */ }
            }
            _links.Clear();
            _pending.Clear();
            if (IsListening)
            {
                try { SteamNetworkingSockets.CloseListenSocket(_listenSocket); } catch { /* ignore */ }
                _listenSocket = HSteamListenSocket.Invalid;
            }
            _statusCallback.Dispose();
        }
    }

    public sealed class SteamSnsLink : ISnsLink
    {
        // Steam reserves 1000–1999 for application-defined connection end reasons.
        private const int AppReasonBase = 1000;
        private struct Received
        {
            public byte[] Data;
            public bool Reliable;
            public int Lane;
        }

        private readonly SteamSnsListener _listener;
        private readonly Queue<Received> _inbox = new Queue<Received>();
        private readonly IntPtr[] _ptrs = new IntPtr[16];
        private HSteamNetConnection _conn = HSteamNetConnection.Invalid;
        private ESteamNetworkingConnectionState _state = ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_None;
        private ulong _remoteSteamId;
        private uint _connectionId;

        internal int CreatedAt { get; } = Environment.TickCount;

        public ulong ConnectionId => _connectionId;
        public ulong RemoteSteamId => _remoteSteamId;
        public int RemoteCloseReason { get; private set; }
        public bool IsConnected => _state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected;
        public bool IsClosed => _state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer ||
                                _state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally ||
                                (_conn.m_HSteamNetConnection == 0);
        public ESteamNetworkingConnectionState State => _state;

        internal SteamSnsLink(SteamSnsListener listener, ulong remoteSteamId, uint connectionId = 0)
        {
            _listener = listener;
            _remoteSteamId = remoteSteamId;
            _connectionId = connectionId;
            _conn = new HSteamNetConnection(connectionId);
        }

        internal void StartConnect(ulong hostSteamId)
        {
            var identity = new SteamNetworkingIdentity();
            identity.SetSteamID64(hostSteamId);
            var options = SteamSnsListener.BuildOptions(_listener.ForceRelay);
            _conn = SteamNetworkingSockets.ConnectP2P(ref identity, 0, options.Length, options);
            _connectionId = _conn.m_HSteamNetConnection;
            _state = _connectionId == 0
                ? ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally
                : ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting;
            if (_connectionId != 0) _listener.Register(this);
            SteamGateway.Log($"[SNS] ConnectP2P -> host={hostSteamId} conn={_connectionId} forceRelay={_listener.ForceRelay}");
            if (_connectionId == 0)
            {
                SteamGateway.Log("[SNS] ConnectP2P 返回无效连接句柄（Steam 未就绪或主机 ID 无效）");
            }
        }

        internal void OnStateChanged(ESteamNetworkingConnectionState state, ulong remoteSteamId, int endReason)
        {
            var prev = _state;
            _state = state;
            if (remoteSteamId != 0) _remoteSteamId = remoteSteamId;
            if (prev != state && (state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected ||
                                  state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer ||
                                  state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally))
            {
                SteamGateway.Log($"[SNS] conn={_connectionId} remote={_remoteSteamId} state {prev} -> {state}");
            }
            if (state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer ||
                state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally)
            {
                if (state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer &&
                    endReason > AppReasonBase && endReason <= AppReasonBase + byte.MaxValue)
                    RemoteCloseReason = endReason - AppReasonBase;
                try { if (_inbox.Count == 0) PumpIncoming(); }
                finally { ReleaseHandle(0, "peer disconnected", false); }
            }
        }

        public bool Send(byte[] data, int length, bool reliable)
        {
            if (!IsConnected || data == null || !SnsMessageLimits.Fits(length, data.Length)) return false;
            IntPtr native = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.Copy(data, 0, native, length);
                int flags = reliable ? Constants.k_nSteamNetworkingSend_ReliableNoNagle : Constants.k_nSteamNetworkingSend_UnreliableNoDelay;
                var result = SteamNetworkingSockets.SendMessageToConnection(_conn, native, (uint)length, flags, out _);
                if (result != EResult.k_EResultOK && result != EResult.k_EResultIgnored)
                {
                    SteamSnsListener.LogDropThrottled($"[SNS] SendMessageToConnection 失败 conn={_connectionId} result={result}");
                }
                return result == EResult.k_EResultOK;
            }
            catch (Exception ex)
            {
                SteamGateway.Log($"[SNS] Send 异常：{ex.GetType().Name}: {ex.Message}");
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(native);
            }
        }

        private void PumpIncoming()
        {
            if (_conn.m_HSteamNetConnection == 0) return;
            int count = SteamNetworkingSockets.ReceiveMessagesOnConnection(_conn, _ptrs, _ptrs.Length);
            for (int i = 0; i < count; i++)
            {
                IntPtr ptr = _ptrs[i];
                try
                {
                    var msg = SteamNetworkingMessage_t.FromIntPtr(ptr);
                    byte[] bytes = null;
                    if (SnsMessageLimits.Fits(msg.m_cbSize, PumpProtocol.MaxDatagramBytes) && msg.m_pData != IntPtr.Zero)
                    {
                        bytes = new byte[msg.m_cbSize];
                        Marshal.Copy(msg.m_pData, bytes, 0, msg.m_cbSize);
                    }
                    bool reliable = (msg.m_nFlags & Constants.k_nSteamNetworkingSend_Reliable) != 0;
                    _inbox.Enqueue(new Received { Data = bytes, Reliable = reliable, Lane = msg.m_idxLane });
                }
                finally { SteamNetworkingMessage_t.Release(ptr); }
            }
        }

        public int Receive(byte[] buffer, out bool reliable, out int lane)
        {
            reliable = false;
            lane = 0;
            if (buffer == null) return 0;
            if (_inbox.Count == 0) PumpIncoming();
            if (_inbox.Count == 0) return 0;
            var msg = _inbox.Dequeue();
            if (msg.Data == null || msg.Data.Length > buffer.Length) return -1;
            Buffer.BlockCopy(msg.Data, 0, buffer, 0, msg.Data.Length);
            reliable = msg.Reliable;
            lane = msg.Lane;
            return msg.Data.Length;
        }

        public void Close(int reason, string debug, bool linger = false)
        {
            _inbox.Clear();
            _state = ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer;
            ReleaseHandle(reason, debug, linger);
        }

        private void ReleaseHandle(int reason, string debug, bool linger)
        {
            var handle = _conn;
            _conn = HSteamNetConnection.Invalid;
            _listener.Unregister(this);
            if (handle.m_HSteamNetConnection == 0) return;
            int steamReason = reason > 0 && reason <= byte.MaxValue ? AppReasonBase + reason : 0;
            try { SteamNetworkingSockets.CloseConnection(handle, steamReason, debug ?? string.Empty, linger); }
            catch (Exception ex) { SteamSnsListener.LogDropThrottled("[SNS] CloseConnection: " + ex.Message); }
        }

        public SnsQuality GetQuality()
        {
            var q = new SnsQuality();
            if (_conn.m_HSteamNetConnection == 0) return q;
            try
            {
                if (SteamNetworkingSockets.GetConnectionInfo(_conn, out var info))
                {
                    q.Relayed = (info.m_nFlags & Constants.k_nSteamNetworkConnectionInfoFlags_Relayed) != 0;
                    q.PopRelayId = info.m_idPOPRelay.m_SteamNetworkingPOPID;
                }
                var status = new SteamNetConnectionRealTimeStatus_t();
                var lanes = new SteamNetConnectionRealTimeLaneStatus_t();
                if (SteamNetworkingSockets.GetConnectionRealTimeStatus(_conn, ref status, 0, ref lanes) == EResult.k_EResultOK)
                {
                    q.Available = true;
                    q.PingMs = status.m_nPing;
                    q.OutPacketsPerSec = status.m_flOutPacketsPerSec;
                    q.InPacketsPerSec = status.m_flInPacketsPerSec;
                    q.PendingUnreliableBytes = status.m_cbPendingUnreliable;
                    q.PendingReliableBytes = status.m_cbPendingReliable;
                }
            }
            catch (Exception)
            {
                // 连接刚关闭时查询可能失败，忽略
            }
            return q;
        }
    }
}
