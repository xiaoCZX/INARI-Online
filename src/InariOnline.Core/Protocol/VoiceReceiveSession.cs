using System;
using System.Collections.Generic;

namespace InariOnline.Core.Protocol
{
    public sealed class VoicePreference
    {
        public bool Muted;
        public float Volume = 1f;
    }

    public sealed class VoicePeer<TPlayback> where TPlayback : class, IDisposable
    {
        internal VoicePeer(VoicePeerInfo info)
        {
            Info = info;
            PreferenceKey = VoicePeerInfo.PersistentPreferenceKey(info.SteamId);
        }

        public VoicePeerInfo Info { get; }
        public string PreferenceKey { get; }
        // 未知 SteamID 的偏好跟随本连接的槽位和流标识，仅保存在内存中。
        public VoicePreference TemporaryPreference { get; } = new VoicePreference();
        public TPlayback Playback { get; set; }
        public bool HasReceiver => Receiver != null;
        public bool IsSpeaking(long nowMs) => LastVoiceMs.HasValue && nowMs - LastVoiceMs.Value <= 350;

        internal VoiceReceiver Receiver;
        internal bool Muted;
        internal long? LastVoiceMs;
        internal ulong? LatestFrameId;
        internal ulong? DiscardThroughFrameId;

        internal void ClearQueuedAudio()
        {
            Receiver = null;
            LastVoiceMs = null;
            // 清掉已见过的整帧及分片，恢复后也不再重组这些帧。
            DiscardThroughFrameId = LatestFrameId;
        }

        internal void ClearAudio()
        {
            ClearQueuedAudio();
            var playback = Playback;
            Playback = null;
            playback?.Dispose();
        }
    }

    /// <summary>主线程维护的每连接接收、抖动和播放生命周期。</summary>
    public sealed class VoiceReceiveSession<TPlayback> where TPlayback : class, IDisposable
    {
        private readonly VoicePeer<TPlayback>[] _peers = new VoicePeer<TPlayback>[ProtocolConstants.MaxPlayers];
        private readonly List<VoiceFrameData> _frames = new List<VoiceFrameData>(16);

        public bool Enabled { get; private set; }

        public VoicePeer<TPlayback> GetPeer(byte playerId) => playerId < _peers.Length ? _peers[playerId] : null;

        public void SetPeer(VoicePeerInfo info)
        {
            if (info.PlayerId >= _peers.Length || info.StreamId == 0) throw new ArgumentOutOfRangeException(nameof(info));
            var peer = GetPeer(info.PlayerId);
            if (peer?.Info.StreamId == info.StreamId && peer.Info.SteamId == info.SteamId) return;
            RemovePeer(info.PlayerId);
            _peers[info.PlayerId] = new VoicePeer<TPlayback>(info);
        }

        public bool RemovePeer(byte playerId, ulong steamId = 0)
        {
            var peer = GetPeer(playerId);
            if (peer == null || (steamId != 0 && peer.Info.SteamId != steamId)) return false;
            _peers[playerId] = null;
            peer.ClearAudio();
            return true;
        }

        public void ApplyRoster(VoiceRoster roster)
        {
            int present = 0;
            foreach (var info in roster.Peers)
            {
                SetPeer(info);
                present |= 1 << info.PlayerId;
            }
            for (byte id = 0; id < _peers.Length; id++)
                if ((present & (1 << id)) == 0) RemovePeer(id);
        }

        public void SetEnabled(bool enabled)
        {
            if (Enabled == enabled) return;
            Enabled = enabled;
            if (enabled) return;
            foreach (var peer in _peers) peer?.ClearAudio();
            _frames.Clear();
        }

        public void Reset()
        {
            Enabled = false;
            for (byte id = 0; id < _peers.Length; id++) RemovePeer(id);
            _frames.Clear();
        }

        public void SetMuted(byte playerId, bool muted)
        {
            var peer = GetPeer(playerId);
            if (peer == null || peer.Muted == muted) return;
            peer.Muted = muted;
            peer.ClearQueuedAudio();
        }

        public bool Receive(byte localPlayerId, byte[] data, long nowMs, int jitterMs, out byte sender,
            Predicate<VoicePeer<TPlayback>> isMuted = null)
        {
            sender = 0;
            if (!Enabled || data == null || !VoicePacket.TryDecode(data, 0, data.Length, out var packet)) return false;
            var peer = GetPeer(packet.Sender);
            if (peer == null || packet.Sender == localPlayerId || packet.StreamId != peer.Info.StreamId ||
                (peer.DiscardThroughFrameId.HasValue && packet.FrameId <= peer.DiscardThroughFrameId.Value)) return false;

            if (isMuted != null) SetMuted(packet.Sender, isMuted(peer));
            if (!peer.LatestFrameId.HasValue || packet.FrameId > peer.LatestFrameId.Value) peer.LatestFrameId = packet.FrameId;
            if (peer.Muted)
            {
                peer.DiscardThroughFrameId = peer.LatestFrameId;
                return false;
            }
            var receiver = peer.Receiver ?? (peer.Receiver = new VoiceReceiver());
            receiver.TargetDelayMs = jitterMs;
            receiver.OnPacket(packet, nowMs);
            sender = packet.Sender;
            return true;
        }

        public void Tick(long nowMs, Action<VoicePeer<TPlayback>, byte[]> playFrame)
        {
            if (!Enabled) return;
            foreach (var peer in _peers)
            {
                if (peer?.Receiver == null) continue;
                try
                {
                    peer.Receiver.Tick(nowMs, _frames);
                    foreach (var frame in _frames)
                    {
                        if (frame.Payload.Length > 0)
                        {
                            peer.LastVoiceMs = nowMs;
                            playFrame(peer, frame.Payload);
                        }
                        if ((frame.Flags & VoiceConstants.FlagEnd) != 0) peer.LastVoiceMs = null;
                    }
                }
                finally { _frames.Clear(); }
            }
        }
    }
}
