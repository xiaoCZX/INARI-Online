using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;

namespace InariOnline.Transport
{
    /// <summary>同一线程驱动 SNS 与每位客人的独立回环 UDP 隧道。</summary>
    public sealed class HostPump : IPeerTokenSource, IDisposable
    {
        private sealed class LinkState
        {
            public ISnsLink Link;
            public double Deadline;
            public int BytesRemaining;
            public bool Dead;
            public bool Joined;
            public HostConnection Connection;
            public string Token;
            public Socket Loopback;
            public IPEndPoint EndPoint;
        }

        private readonly ISnsLinkListener _listener;
        private readonly IPumpHandshakeValidator _validator;
        private readonly Func<double> _now;
        private readonly List<LinkState> _links = new List<LinkState>();
        private readonly Dictionary<IPEndPoint, LinkState> _endpoints = new Dictionary<IPEndPoint, LinkState>();
        private readonly LinkState[] _slots;
        private readonly byte[] _snsBuffer = new byte[PumpProtocol.MaxDatagramBytes];
        private readonly byte[] _loopBuffer = new byte[PumpProtocol.MaxDatagramBytes + 1];
        private ulong _generation;
        private bool _disposed;

        public TunnelMetrics Metrics { get; } = new TunnelMetrics();
        public int ActiveTunnelCount { get; private set; }
        public IPEndPoint LiteNetEndPoint { get; private set; }

        public event Action<PlayerIdValue, ulong> PeerOpened;
        public event Action<PlayerIdValue, ulong, string> PeerClosed;
        public event Action<ulong, PumpRejectReason> HandshakeRejected;
        internal event Action<HostConnection, DisconnectReasonCode> TunnelClosing;

        public HostPump(ISnsLinkListener listener, IPumpHandshakeValidator validator, int maxPlayers, Func<double> now = null)
        {
            _listener = listener ?? throw new ArgumentNullException(nameof(listener));
            _validator = validator ?? throw new ArgumentNullException(nameof(validator));
            if (!LobbyPublication.IsCapacity(maxPlayers)) throw new ArgumentOutOfRangeException(nameof(maxPlayers));
            _slots = new LinkState[maxPlayers];
            _now = now ?? (() => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
        }

        public void AttachLiteNet(IPEndPoint lnlEndPoint)
        {
            if (lnlEndPoint == null) throw new ArgumentNullException(nameof(lnlEndPoint));
            if (!IPAddress.IsLoopback(lnlEndPoint.Address)) throw new ArgumentException("LiteNetLib endpoint must be loopback", nameof(lnlEndPoint));
            LiteNetEndPoint = lnlEndPoint;
        }

        public bool TryGetToken(IPEndPoint endpoint, out string token)
        {
            token = null;
            if (endpoint == null || !_endpoints.TryGetValue(endpoint, out var state)) return false;
            token = state.Token;
            return true;
        }

        public bool TryGetPlayerId(IPEndPoint endpoint, out PlayerIdValue playerId)
        {
            playerId = default;
            if (endpoint == null || !_endpoints.TryGetValue(endpoint, out var state)) return false;
            playerId = new PlayerIdValue(state.Connection.PlayerId);
            return true;
        }

        internal bool TryGetConnection(IPEndPoint endpoint, string token, out HostConnection connection)
        {
            connection = default;
            if (!_endpoints.TryGetValue(endpoint, out var state) || state.Token != token) return false;
            connection = state.Connection;
            return true;
        }

        public bool TryGetPlayerIdBySteam(ulong steamId, out PlayerIdValue playerId)
        {
            var state = FindTunnel(steamId);
            playerId = state == null ? default : new PlayerIdValue(state.Connection.PlayerId);
            return state != null;
        }

        public bool TryGetSteamIdByPlayerId(byte playerId, out ulong steamId)
        {
            steamId = playerId < _slots.Length ? _slots[playerId]?.Connection.SteamId ?? 0 : 0;
            return steamId != 0;
        }

        private LinkState FindTunnel(ulong steamId) => Array.Find(_slots, link => link != null && link.Connection.SteamId == steamId);

        internal void CompleteJoin(HostConnection connection)
        {
            var state = _slots[connection.PlayerId];
            if (state != null && state.Connection.Matches(connection)) state.Joined = true;
        }

        public bool Revoke(ulong steamId)
        {
            bool closed = false;
            foreach (var state in _links)
            {
                if (!state.Dead && state.Link.RemoteSteamId == steamId)
                {
                    RejectAndClose(state, PumpRejectReason.Kicked, "removed by host", DisconnectReasonCode.Kicked);
                    closed = true;
                }
            }
            return closed;
        }

        public void MemberLeft(ulong steamId)
        {
            foreach (var state in _links)
                if (!state.Dead && state.Link.RemoteSteamId == steamId)
                    CloseLink(state, DisconnectReasonCode.RemoteClosed, "left Steam lobby");
        }

        internal void CloseTunnel(HostConnection connection, DisconnectReasonCode reason)
        {
            var state = _slots[connection.PlayerId];
            if (state == null || !state.Connection.Matches(connection)) return;
            if (reason == DisconnectReasonCode.Kicked)
                RejectAndClose(state, PumpRejectReason.Kicked, "removed by host", reason);
            else if (reason == DisconnectReasonCode.SessionEnded)
                RejectAndClose(state, PumpRejectReason.SessionClosed, "host closed the room", reason);
            else
                CloseLink(state, reason, reason.ToString());
        }

        internal void RejectJoin(HostConnection connection, JoinRejectReason reason, string message)
        {
            var state = _slots[connection.PlayerId];
            if (state == null || !state.Connection.Matches(connection)) return;
            var pumpReason = reason switch
            {
                JoinRejectReason.VersionMismatch => PumpRejectReason.VersionMismatch,
                JoinRejectReason.GameBuildMismatch => PumpRejectReason.GameBuildMismatch,
                JoinRejectReason.InvalidPassword => PumpRejectReason.InvalidPassword,
                JoinRejectReason.GameInProgress => PumpRejectReason.GameInProgress,
                JoinRejectReason.Kicked => PumpRejectReason.Kicked,
                JoinRejectReason.LobbyFull => PumpRejectReason.LobbyFull,
                _ => PumpRejectReason.InvalidHandshake
            };
            RejectAndClose(state, pumpReason, message, reason == JoinRejectReason.Kicked ? DisconnectReasonCode.Kicked : DisconnectReasonCode.TransportClosed);
        }

        public void Poll()
        {
            if (_disposed) return;
            _listener.Poll();
            double now = _now();
            int pending = 0;
            for (int i = _links.Count - 1; i >= 0; i--)
            {
                var state = _links[i];
                if (!state.Dead) PollLink(state, now);
                if (_disposed) return;
                if (state.Dead) _links.RemoveAt(i);
                else if (state.EndPoint == null) pending++;
            }

            for (int i = 0; i < 2 * PumpProtocol.MaxPendingLinks; i++)
            {
                var accepted = _listener.AcceptPending();
                if (accepted == null) break;
                if (pending >= PumpProtocol.MaxPendingLinks)
                {
                    accepted.Close(0, "too many pending tunnels");
                    continue;
                }
                var state = new LinkState { Link = accepted, Deadline = now + PumpProtocol.HelloTimeoutSeconds, BytesRemaining = PumpProtocol.HelloByteBudget };
                _links.Add(state);
                PollLink(state, now);
                if (_disposed) return;
                if (state.Dead) _links.Remove(state);
                else if (state.EndPoint == null) pending++;
            }
        }

        private void PollLink(LinkState state, double now)
        {
            if (!state.Link.IsConnected || (!state.Joined && now >= state.Deadline))
            {
                CloseLink(state, DisconnectReasonCode.TransportClosed, state.Link.IsConnected ? "handshake timed out" : "sns-closed");
                return;
            }

            for (int i = 0; i < 256 && !state.Dead; i++)
            {
                int length;
                bool reliable;
                int lane;
                try { length = state.Link.Receive(_snsBuffer, out reliable, out lane); }
                catch (Exception)
                {
                    CloseLink(state, DisconnectReasonCode.TransportClosed, "sns-receive-error");
                    return;
                }
                if (length == 0) break;
                if (!ChargePending(state, length < 0 ? PumpProtocol.MaxDatagramBytes : length)) return;
                if (!SnsMessageLimits.Fits(length, _snsBuffer.Length)) { Metrics.DropTooLarge++; continue; }
                if (lane != 0) continue;

                if (state.EndPoint == null)
                {
                    if (!reliable) { Metrics.DropNotOpen++; continue; }
                    if (PumpCodec.TryDecodeHello(_snsBuffer, 0, length, out var hello)) OnHello(state, hello, now);
                    else RejectAndClose(state, PumpRejectReason.InvalidHandshake, "invalid pump hello");
                }
                else if (!reliable)
                {
                    try
                    {
                        state.Loopback.SendTo(_snsBuffer, 0, length, SocketFlags.None, LiteNetEndPoint);
                        Metrics.SnsToLnlMessages++;
                    }
                    catch (SocketException) { Metrics.SnsSendDropped++; }
                }
            }

            if (state.Dead) return;
            if (!state.Link.IsConnected) CloseLink(state, DisconnectReasonCode.TransportClosed, "sns-closed");
            else if (state.Loopback != null) DrainLoopback(state);
        }

        private bool ChargePending(LinkState state, int bytes)
        {
            if (state.Joined) return true;
            state.BytesRemaining -= bytes;
            if (state.BytesRemaining >= 0) return true;
            CloseLink(state, DisconnectReasonCode.TransportClosed, "handshake byte budget exceeded");
            return false;
        }

        private void OnHello(LinkState state, PumpHello hello, double now)
        {
            if (LiteNetEndPoint == null)
            {
                RejectAndClose(state, PumpRejectReason.InternalError, "host transport not ready");
                return;
            }
            if (hello.PumpVersion != PumpProtocol.Version)
            {
                RejectAndClose(state, PumpRejectReason.VersionMismatch, "pump version mismatch");
                return;
            }
            ulong steamId = state.Link.RemoteSteamId;
            if (FindTunnel(steamId) != null)
            {
                RejectAndClose(state, PumpRejectReason.LobbyFull, "this Steam member already has a tunnel");
                return;
            }

            int freeSlot = Array.IndexOf(_slots, null, 1);
            PumpValidationResult result;
            try
            {
                result = _validator.Validate(new PumpHandshakeRequest
                {
                    Hello = hello,
                    RemoteSteamId = steamId,
                    CurrentGuestCount = ActiveTunnelCount,
                    MaxPlayers = _slots.Length,
                    FreePlayerId = new PlayerIdValue(freeSlot < 0 ? (byte)0 : (byte)freeSlot)
                });
            }
            catch (Exception ex)
            {
                RejectAndClose(state, PumpRejectReason.InternalError, "validator error: " + ex.GetType().Name);
                return;
            }
            if (result == null || !result.Accepted)
            {
                RejectAndClose(state, result?.Reason ?? PumpRejectReason.InternalError, result?.Message ?? "rejected");
                return;
            }
            byte player = result.PlayerId.Value;
            if (player == 0 || player >= _slots.Length || _slots[player] != null)
            {
                RejectAndClose(state, PumpRejectReason.LobbyFull, "no free player slot");
                return;
            }

            try
            {
                state.Loopback = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
                state.Loopback.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                var token = new byte[PumpProtocol.TokenBytes];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(token);
                var welcome = PumpCodec.EncodeWelcome(new PumpWelcome { PlayerId = result.PlayerId, PumpToken = token });
                if (!state.Link.Send(welcome, welcome.Length, reliable: true))
                {
                    RejectAndClose(state, PumpRejectReason.InternalError, "failed to send welcome");
                    return;
                }

                state.Connection = new HostConnection(player, steamId, ++_generation, hello.ClientNonce);
                state.Token = ToHex(token);
                state.EndPoint = (IPEndPoint)state.Loopback.LocalEndPoint;
                state.Deadline = now + PumpProtocol.JoinTimeoutSeconds;
                state.BytesRemaining = PumpProtocol.JoinByteBudget;
                _endpoints.Add(state.EndPoint, state);
                _slots[player] = state;
                ActiveTunnelCount++;
                Metrics.HandshakesAccepted++;
            }
            catch (Exception ex)
            {
                RejectAndClose(state, PumpRejectReason.InternalError, "tunnel setup failed: " + ex.GetType().Name);
                return;
            }
            PeerOpened?.Invoke(result.PlayerId, steamId);
        }

        private void RejectAndClose(LinkState state, PumpRejectReason reason, string message, DisconnectReasonCode code = DisconnectReasonCode.TransportClosed)
        {
            Metrics.HandshakesRejected++;
            bool sent = false;
            try
            {
                var bytes = PumpCodec.EncodeReject(new PumpReject { Reason = reason, Message = message });
                sent = state.Link.Send(bytes, bytes.Length, reliable: true);
            }
            catch (Exception) { }
            finally { CloseLink(state, code, message, (int)reason, sent); }
            HandshakeRejected?.Invoke(state.Link.RemoteSteamId, reason);
        }

        private void DrainLoopback(LinkState state)
        {
            for (int i = 0; i < 256; i++)
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int length;
                try { length = state.Loopback.ReceiveFrom(_loopBuffer, ref from); }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize) { Metrics.DropTooLarge++; continue; }
                catch (SocketException) { return; }

                if (!LiteNetEndPoint.Equals(from)) { Metrics.DropUnexpectedSource++; continue; }
                if (!ChargePending(state, length)) return;
                if (!SnsMessageLimits.Fits(length, _loopBuffer.Length)) { Metrics.DropTooLarge++; continue; }
                if (state.Link.Send(_loopBuffer, length, reliable: false)) Metrics.LnlToSnsMessages++;
                else Metrics.SnsSendDropped++;
            }
        }

        private void CloseLink(LinkState state, DisconnectReasonCode reason, string message, int snsReason = 0, bool linger = false)
        {
            if (state.Dead) return;
            state.Dead = true;
            try { state.Link.Close(snsReason, message, linger); } catch (Exception) { }
            state.Loopback?.Dispose();
            if (state.Connection.PlayerId == 0 || _slots[state.Connection.PlayerId] != state) return;

            _endpoints.Remove(state.EndPoint);
            try { TunnelClosing?.Invoke(state.Connection, reason); }
            finally
            {
                _slots[state.Connection.PlayerId] = null;
                ActiveTunnelCount--;
                PeerClosed?.Invoke(new PlayerIdValue(state.Connection.PlayerId), state.Connection.SteamId, message);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var state in _links) CloseLink(state, DisconnectReasonCode.LocalClosed, "pump-disposed");
            _links.Clear();
        }

        internal static string ToHex(byte[] bytes)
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
