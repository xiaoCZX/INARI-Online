using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx;
using InariOnline.Core.Input;
using InariOnline.Core.Protocol;
using InariOnline.Game.Input;
using Steamworks;
using UnityEngine;
using UnityEngine.InputSystem;

namespace InariOnline.Mod
{
    /// <summary>Steam Voice 采集与播放共用本机开关。房主按连接身份转发压缩语音。</summary>
    public static class VoiceEngine
    {
        private enum CaptureTail { None, Send, Discard }
        private enum VoiceStatus { Inactive, Disabled, InGameOnly, WaitingForRoster, Recording, Muted, Idle, Unavailable }

        private static Action<byte[], int> _clientSend;
        private static Action<byte, byte[], int> _hostBroadcastExcept;
        private static readonly VoiceReceiveSession<VoicePlayback> _receive = new VoiceReceiveSession<VoicePlayback>();
        private static readonly VoiceRouter _router = new VoiceRouter();
        private static readonly Action<VoicePeer<VoicePlayback>, byte[]> _playFrame = PlayFrame;
        private static readonly Predicate<VoicePeer<VoicePlayback>> _isMuted = peer => GetPeerPreference(peer).Muted;
        private static readonly VoiceCaptureWatchdog _captureWatchdog = new VoiceCaptureWatchdog();
        private const float CaptureTailSeconds = 1f;
        private static uint _nextStreamId;

        private const string PrefsFileName = "inari.online.voice.json";
        private static readonly Dictionary<string, VoicePreference> _prefsByKey = new Dictionary<string, VoicePreference>();
        private static bool _prefsLoaded;

        private static readonly List<byte[]> _fragBuffer = new List<byte[]>(VoiceConstants.MaxFragments);
        private static byte[] _captureBuf = new byte[8192];
        private static readonly byte[] _pcmBuf = new byte[65536];
        private static uint _optimalRate;
        private static ulong _frameId;
        private static ushort _seq;
        private static bool _sentStart;
        private static CaptureTail _tail;
        private static float _tailDeadline;
        private static float _nextRetryAt;
        private static bool _recording, _captureUnavailable;
        private static bool _loggedUnavailable;
        private static bool _loggedFirstPacket;
        private static bool _loggedFirstDecode;
        private static int _decodeErrorLogs;
        private static float _lastLogAt;

        private static VoiceStatus _status;
        public static string Status => _status switch
        {
            VoiceStatus.Disabled => Localization.T("voice.status.disabled"),
            VoiceStatus.InGameOnly => Localization.T("voice.status.in_game_only"),
            VoiceStatus.WaitingForRoster => Localization.T("voice.status.waiting_for_host"),
            VoiceStatus.Recording => Localization.T("voice.status.recording", InariOnlinePlugin.Cfg.VoicePushToTalkKey.Value ?? "V"),
            VoiceStatus.Muted => Localization.T("voice.status.muted"),
            VoiceStatus.Idle => Localization.T("voice.status.idle"),
            VoiceStatus.Unavailable => Localization.T("voice.status.unavailable"),
            _ => Localization.T("voice.status.inactive")
        };
        public static bool IsRecording => _recording && !_captureUnavailable;
        public static bool SelfMuted { get; private set; }
        public static int ActiveReceivers => CountPeers(peer => peer.HasReceiver);
        public static int ActivePlaybacks => CountPeers(peer => peer.Playback != null);
        public static long PacketsSent { get; private set; }
        public static long PacketsReceived { get; private set; }
        public static long FramesDecoded { get; private set; }
        public static long DecodeErrors { get; private set; }
        public static long PcmBytesDecoded { get; private set; }
        public static long RouterDroppedRate => _router.DroppedRate;

        private static long NowMs => (long)(Time.unscaledTime * 1000f);
        private static byte LocalSenderId => OnlineRuntime.LocalPlayerIdValue;
        private static uint LocalStreamId => _receive.GetPeer(LocalSenderId)?.Info.StreamId ?? 0;

        public static void SetHooks(Action<byte[], int> clientSend, Action<byte, byte[], int> hostBroadcastExcept)
        {
            _clientSend = clientSend;
            _hostBroadcastExcept = hostBroadcastExcept;
        }

        public static void Reset()
        {
            EndRound();
            _clientSend = null;
            _hostBroadcastExcept = null;
            SelfMuted = false;
            _nextRetryAt = 0f;
        }

        public static void EndRound()
        {
            AbortCapture();
            _receive.Reset();
            _router.Reset();
            _frameId = 0;
            _seq = 0;
            _nextRetryAt = 0f;
            _captureUnavailable = false;
            _loggedUnavailable = _loggedFirstPacket = _loggedFirstDecode = false;
            _decodeErrorLogs = 0;
            _lastLogAt = float.NegativeInfinity;
            PacketsSent = PacketsReceived = FramesDecoded = DecodeErrors = PcmBytesDecoded = 0;
            _status = VoiceStatus.Inactive;
        }

        public static void BindHostPeer(byte playerId, ulong steamId)
        {
            _router.RemovePeer(playerId);
            _receive.SetPeer(new VoicePeerInfo(playerId, ++_nextStreamId, steamId));
        }

        public static bool RemovePeer(byte playerId, ulong steamId = 0)
        {
            if (!_receive.RemovePeer(playerId, steamId)) return false;
            _router.RemovePeer(playerId);
            return true;
        }

        public static VoiceRoster GetRoster()
        {
            var peers = new List<VoicePeerInfo>(ProtocolConstants.MaxPlayers);
            for (byte id = 0; id < ProtocolConstants.MaxPlayers; id++)
            {
                var peer = _receive.GetPeer(id);
                if (peer != null) peers.Add(peer.Info);
            }
            return new VoiceRoster(peers);
        }

        public static void ApplyRoster(VoiceRoster roster)
        {
            uint oldLocalStream = LocalStreamId;
            _receive.ApplyRoster(roster);
            if (oldLocalStream == LocalStreamId) return;
            AbortCapture();
            _frameId = 0;
            _seq = 0;
        }

        public static bool HasPeer(byte playerId) => _receive.GetPeer(playerId) != null;
        public static ulong GetPeerSteamId(byte playerId) => _receive.GetPeer(playerId)?.Info.SteamId ?? 0;

        private static int CountPeers(Predicate<VoicePeer<VoicePlayback>> predicate)
        {
            int count = 0;
            for (byte id = 0; id < ProtocolConstants.MaxPlayers; id++)
            {
                var peer = _receive.GetPeer(id);
                if (peer != null && predicate(peer)) count++;
            }
            return count;
        }

        public static bool IsSpeaking(byte playerId) => _receive.GetPeer(playerId)?.IsSpeaking(NowMs) == true;

        public static void GetSpeakingSenders(List<byte> dst, int max = 4)
        {
            if (dst == null) return;
            long now = NowMs;
            byte localId = LocalSenderId;
            for (byte id = 0; id < ProtocolConstants.MaxPlayers && dst.Count < max; id++)
                if (id != localId && _receive.GetPeer(id)?.IsSpeaking(now) == true) dst.Add(id);
        }

        public static bool IsAnyRemoteSpeaking()
        {
            long now = NowMs;
            for (byte id = 0; id < ProtocolConstants.MaxPlayers; id++)
                if (_receive.GetPeer(id)?.IsSpeaking(now) == true) return true;
            return false;
        }

        public static void ToggleSelfMute()
        {
            SelfMuted = !SelfMuted;
            if (SelfMuted) StopRecording();
        }

        private static string PrefsPath() => Path.Combine(Paths.ConfigPath, PrefsFileName);

        private static void EnsurePrefsLoaded()
        {
            if (_prefsLoaded) return;
            _prefsLoaded = true;
            try
            {
                string path = PrefsPath();
                if (!File.Exists(path)) return;
                string txt = File.ReadAllText(path);
                const string players = "\"players\":{";
                int pi = txt.IndexOf(players, StringComparison.Ordinal);
                if (pi < 0) return;
                int i = pi + players.Length;
                while (i < txt.Length)
                {
                    int q1 = txt.IndexOf('"', i);
                    if (q1 < 0) break;
                    int q2 = txt.IndexOf('"', q1 + 1);
                    if (q2 < 0) break;
                    int objEnd = txt.IndexOf('}', q2);
                    if (objEnd < 0) break;
                    i = objEnd + 1;
                    string key = txt.Substring(q1 + 1, q2 - q1 - 1);
                    // 旧版 pN 无法映射到连接成员，载入时忽略。
                    if (!ulong.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out ulong steamId) || steamId == 0) continue;
                    string body = txt.Substring(q2 + 1, objEnd - q2 - 1);
                    var pref = new VoicePreference();
                    int mi = body.IndexOf("\"muted\":", StringComparison.Ordinal);
                    if (mi >= 0) pref.Muted = body.Substring(mi + 8).TrimStart().StartsWith("true", StringComparison.OrdinalIgnoreCase);
                    int vi = body.IndexOf("\"volume\":", StringComparison.Ordinal);
                    if (vi >= 0)
                    {
                        int vs = vi + 9;
                        int ve = body.IndexOfAny(new[] { ',', '}', ' ' }, vs);
                        string num = ve < 0 ? body.Substring(vs) : body.Substring(vs, ve - vs);
                        if (float.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && !float.IsNaN(v))
                            pref.Volume = Mathf.Clamp01(v);
                    }
                    _prefsByKey[VoicePeerInfo.PersistentPreferenceKey(steamId)] = pref;
                }
            }
            catch (Exception) { }
        }

        private static VoicePreference GetPref(string key, VoicePeer<VoicePlayback> peer)
        {
            if (key == null) return peer?.TemporaryPreference;
            EnsurePrefsLoaded();
            if (!_prefsByKey.TryGetValue(key, out var pref))
            {
                pref = new VoicePreference();
                _prefsByKey[key] = pref;
            }
            return pref;
        }

        private static VoicePreference GetPref(byte sender) => GetPref(OnlineRuntime.ResolveVoiceSenderKey(sender), _receive.GetPeer(sender));

        private static VoicePreference GetPeerPreference(VoicePeer<VoicePlayback> peer) =>
            GetPref(peer.PreferenceKey ?? OnlineRuntime.ResolveVoiceSenderKey(peer.Info.PlayerId), peer);

        public static bool IsSenderMuted(byte sender) => GetPref(sender)?.Muted == true;
        public static float GetSenderVolume(byte sender) => GetPref(sender)?.Volume ?? 1f;

        public static void SetSenderMuted(byte sender, bool muted)
        {
            var peer = _receive.GetPeer(sender);
            string key = OnlineRuntime.ResolveVoiceSenderKey(sender);
            var pref = GetPref(key, peer);
            if (pref == null) return;
            pref.Muted = muted;
            _receive.SetMuted(sender, muted);
            if (muted && peer?.Playback != null) peer.Playback.Clear();
            if (key != null) SavePrefsNow();
        }

        public static void SetSenderVolume(byte sender, float volume)
        {
            string key = OnlineRuntime.ResolveVoiceSenderKey(sender);
            var pref = GetPref(key, _receive.GetPeer(sender));
            if (pref == null || float.IsNaN(volume)) return;
            pref.Volume = Mathf.Clamp01(volume);
            if (key != null) SavePrefsNow();
        }

        private static void SavePrefsNow()
        {
            try
            {
                var sb = new StringBuilder();
                sb.Append("{\"version\":1,\"players\":{");
                bool first = true;
                foreach (var kv in _prefsByKey)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append('"').Append(kv.Key).Append("\":{\"muted\":").Append(kv.Value.Muted ? "true" : "false")
                      .Append(",\"volume\":").Append(kv.Value.Volume.ToString("0.###", CultureInfo.InvariantCulture)).Append('}');
                }
                sb.Append("}}");
                Directory.CreateDirectory(Path.GetDirectoryName(PrefsPath()) ?? ".");
                File.WriteAllText(PrefsPath(), sb.ToString());
            }
            catch (Exception) { }
        }

        public static void OnHostVoiceFromGuest(byte peerId, byte[] data)
        {
            var peer = _receive.GetPeer(peerId);
            if (peer == null || data == null || !OnlineRuntime.VoiceAllowed) return;
            long now = NowMs;
            // 转发仅检查包头和连接归属，本机是否接收由语音开关控制。
            if (!_router.RouteFromGuest(peerId, peer.Info.StreamId, data, 0, data.Length, now, out var rewritten))
            {
                MaybeLog($"[Voice] 丢弃语音包 P{peerId}：无效 {_router.DroppedInvalid}，超速 {_router.DroppedRate}");
                return;
            }
            _hostBroadcastExcept?.Invoke(peerId, rewritten, rewritten.Length);
            FeedReceived(rewritten, now);
        }

        public static void OnClientVoice(byte[] data) => FeedReceived(data, NowMs);

        private static void FeedReceived(byte[] data, long now)
        {
            if (!RefreshEnabled() || !_receive.Receive(LocalSenderId, data, now, InariOnlinePlugin.Cfg.VoiceJitterMs.Value, out byte sender, _isMuted)) return;
            PacketsReceived++;
            if (_loggedFirstPacket) return;
            _loggedFirstPacket = true;
            InariOnlinePlugin.Log?.LogInfo($"[Voice] 收到首个语音包：sender=P{sender} bytes={data.Length} role={OnlineRuntime.Role}");
        }

        public static bool RefreshEnabled()
        {
            bool allowed = OnlineRuntime.VoiceAllowed;
            bool enabled = allowed && InariOnlinePlugin.Cfg.VoiceEnabled.Value;
            if (!enabled && _receive.Enabled)
            {
                bool sendEnd = allowed && _sentStart;
                AbortCapture();
                _receive.SetEnabled(false);
                if (sendEnd) SendCaptured(0, VoiceConstants.FlagEnd);
            }
            else
            {
                _receive.SetEnabled(enabled);
            }
            return enabled;
        }

        public static void Tick()
        {
            if (!RefreshEnabled())
            {
                // Steam 停止后仍可能返回短暂的本机尾部数据，读出即丢弃。
                if (_tail == CaptureTail.Discard) ReadCapture();
                _status = OnlineRuntime.VoiceAllowed ? VoiceStatus.Disabled : VoiceStatus.InGameOnly;
                return;
            }

            TickCapture();
            _receive.Tick(NowMs, _playFrame);
            for (byte id = 0; id < ProtocolConstants.MaxPlayers; id++)
            {
                var peer = _receive.GetPeer(id);
                if (peer?.Playback != null) peer.Playback.SetGain(PlaybackGain(peer));
            }
        }

        private static void TickCapture()
        {
            if (Time.unscaledTime < _nextRetryAt) return;
            if (_tail != CaptureTail.None)
            {
                ReadCapture();
                if (_tail != CaptureTail.None) return;
            }
            if (LocalStreamId == 0)
            {
                _status = VoiceStatus.WaitingForRoster;
                return;
            }

            var cfg = InariOnlinePlugin.Cfg;
            bool readHotkeys = !UiInputGate.TextInputActive;
            var keyboard = readHotkeys ? Keyboard.current : null;
            var gamepad = readHotkeys ? NetRunner.GamepadInput : null;
            bool keyboardMute = keyboard != null && keyboard[GetKey(cfg.VoiceSelfMuteKey.Value, Key.M)].wasPressedThisFrame;
            if (keyboardMute || gamepad?.WasPressed(GamepadAction.SelfMute) == true) ToggleSelfMute();
            bool keyboardPtt = keyboard != null && keyboard[GetKey(cfg.VoicePushToTalkKey.Value, Key.V)].isPressed;
            bool held = !SelfMuted && (keyboardPtt || gamepad?.IsHeld(GamepadAction.VoicePushToTalk) == true);
            if (held && !_recording)
            {
                try
                {
                    SteamUser.StartVoiceRecording();
                    _recording = true;
                }
                catch (Exception ex)
                {
                    CaptureFailed(ex.GetType().Name);
                    return;
                }
            }
            else if (!held) StopRecording();

            _status = _recording ? (IsRecording ? VoiceStatus.Recording : VoiceStatus.Unavailable)
                : SelfMuted ? VoiceStatus.Muted : VoiceStatus.Idle;
            if (_recording || _tail != CaptureTail.None) ReadCapture();
        }

        private static Key GetKey(string value, Key fallback) =>
            Enum.TryParse<Key>(value, true, out var key) ? key : fallback;

        private static void StopRecording()
        {
            if (!_recording) return;
            _recording = false;
            _tail = CaptureTail.Send;
            _tailDeadline = Time.unscaledTime + CaptureTailSeconds;
            _captureWatchdog.Reset();
            try { SteamUser.StopVoiceRecording(); }
            catch (Exception ex)
            {
                _tail = CaptureTail.Discard;
                CaptureFailed(ex.GetType().Name);
            }
        }

        private static void AbortCapture()
        {
            StopRecording();
            _captureWatchdog.Reset();
            if (_tail != CaptureTail.None) _tail = CaptureTail.Discard;
            _sentStart = false;
            _fragBuffer.Clear();
        }

        private static void ReadCapture()
        {
            if (Time.unscaledTime < _nextRetryAt) return;
            if (_tail != CaptureTail.None && Time.unscaledTime >= _tailDeadline)
            {
                FinishCaptureTail();
                return;
            }
            try
            {
                var result = SteamUser.GetVoice(true, _captureBuf, (uint)_captureBuf.Length, out uint written);
                if (result == EVoiceResult.k_EVoiceResultBufferTooSmall &&
                    SteamUser.GetAvailableVoice(out uint needed) == EVoiceResult.k_EVoiceResultOK &&
                    needed > _captureBuf.Length && needed <= 256 * 1024)
                {
                    _captureBuf = new byte[needed];
                    result = SteamUser.GetVoice(true, _captureBuf, (uint)_captureBuf.Length, out written);
                }
                if (result == EVoiceResult.k_EVoiceResultOK && written > 0)
                {
                    _captureWatchdog.Reset();
                    if (_recording)
                    {
                        _captureUnavailable = _loggedUnavailable = false;
                        _status = VoiceStatus.Recording;
                    }
                    if (_tail != CaptureTail.Discard && SendCaptured((int)written, _sentStart ? (byte)0 : VoiceConstants.FlagStart))
                        _sentStart = true;
                }
                else if (result == EVoiceResult.k_EVoiceResultNoData || result == EVoiceResult.k_EVoiceResultOK)
                {
                    if (_recording && _captureWatchdog.ObserveNoData(Time.unscaledTime))
                    {
                        if (_sentStart) SendCaptured(0, VoiceConstants.FlagEnd);
                        AbortCapture();
                        CaptureFailed("Steam Voice 连续 NoData 超时");
                    }
                }
                else if (result == EVoiceResult.k_EVoiceResultNotRecording && _tail != CaptureTail.None)
                {
                    FinishCaptureTail();
                }
                else
                {
                    AbortCapture();
                    CaptureFailed(result.ToString());
                }
            }
            catch (Exception ex)
            {
                AbortCapture();
                CaptureFailed(ex.GetType().Name);
            }
        }

        private static void FinishCaptureTail()
        {
            if (_tail == CaptureTail.Send && _sentStart) SendCaptured(0, VoiceConstants.FlagEnd);
            _tail = CaptureTail.None;
            _sentStart = false;
        }

        private static void CaptureFailed(string reason)
        {
            _nextRetryAt = Time.unscaledTime + 2f;
            _captureUnavailable = true;
            _status = VoiceStatus.Unavailable;
            if (_loggedUnavailable) return;
            _loggedUnavailable = true;
            InariOnlinePlugin.Log?.LogWarning("[Voice] Steam Voice 采集异常：" + reason);
        }

        private static bool SendCaptured(int length, byte flags)
        {
            _fragBuffer.Clear();
            byte sender = LocalSenderId;
            if (!VoiceCodec.Fragment(_captureBuf, length, _frameId, _seq, flags, sender, LocalStreamId, _fragBuffer)) return false;
            _frameId++;
            _seq++;
            foreach (var encoded in _fragBuffer)
            {
                if (sender == 0) _hostBroadcastExcept?.Invoke(255, encoded, encoded.Length);
                else _clientSend?.Invoke(encoded, encoded.Length);
                PacketsSent++;
            }
            _fragBuffer.Clear();
            return true;
        }

        private static uint OptimalRate()
        {
            if (_optimalRate != 0) return _optimalRate;
            try { _optimalRate = SteamUser.GetVoiceOptimalSampleRate(); }
            catch (Exception) { }
            if (_optimalRate < 8000 || _optimalRate > 96000) _optimalRate = 48000;
            return _optimalRate;
        }

        private static float PlaybackGain(VoicePeer<VoicePlayback> peer)
        {
            var pref = GetPeerPreference(peer);
            return pref.Muted ? 0f : InariOnlinePlugin.Cfg.VoiceVolume.Value * pref.Volume;
        }

        private static void PlayFrame(VoicePeer<VoicePlayback> peer, byte[] compressed)
        {
            try
            {
                float gain = PlaybackGain(peer);
                if (gain <= 0f) return;
                uint rate = OptimalRate();
                var result = SteamUser.DecompressVoice(compressed, (uint)compressed.Length, _pcmBuf, (uint)_pcmBuf.Length, out uint written, rate);
                if (result != EVoiceResult.k_EVoiceResultOK || written == 0)
                {
                    if (result != EVoiceResult.k_EVoiceResultNoData)
                    {
                        DecodeErrors++;
                        if (_decodeErrorLogs++ < 3)
                            InariOnlinePlugin.Log?.LogWarning($"[Voice] DecompressVoice 失败：res={result} in={compressed.Length}B rate={rate} written={written}");
                    }
                    return;
                }
                FramesDecoded++;
                PcmBytesDecoded += written;
                if (peer.Playback == null) peer.Playback = VoicePlayback.Create(peer.Info.PlayerId, (int)rate, gain);
                peer.Playback.EnqueuePcm16(_pcmBuf, (int)written);
                if (!_loggedFirstDecode)
                {
                    _loggedFirstDecode = true;
                    InariOnlinePlugin.Log?.LogInfo($"[Voice] 首帧解码成功：sender=P{peer.Info.PlayerId} in={compressed.Length}B pcm={written}B rate={rate}");
                }
            }
            catch (Exception ex)
            {
                DecodeErrors++;
                MaybeLog("[Voice] 解码或播放语音失败：" + ex.Message);
            }
        }

        private static void MaybeLog(string message)
        {
            if (Time.unscaledTime - _lastLogAt < 2f) return;
            _lastLogAt = Time.unscaledTime;
            InariOnlinePlugin.Log?.LogWarning(message);
        }
    }
}
