using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using InariOnline.Core.Protocol;
using BepInEx;
using Steamworks;
using UnityEngine;
using UnityEngine.InputSystem;

namespace InariOnline.Mod
{
    /// <summary>
    /// M8 语音：Steam Voice 采集/压缩 → 分片 → 经联机隧道语音通道（PacketChannel.Voice，不可靠保序）发送；
    /// 客人→房主→其他客人星型转发；接收端重组 + 抖动缓冲 + SteamUser.DecompressVoice 解码 → VoicePlayback 播放。
    /// 懒初始化：仅在联机会话 InGame/Loading 且配置开启时访问 Steam Voice；单机/关闭时不触碰麦克风。
    /// </summary>
    public static class VoiceEngine
    {
        public static Action<byte[], int> ClientSendVoice;             // 客人：发给房主
        public static Action<byte, byte[], int> HostBroadcastExcept;   // 房主：发给除 skip pid 外的所有客人
        public static string Status = "语音未启用";
        public static bool IsRecording { get; private set; }
        public static bool SelfMuted { get; private set; }
        /// <summary>由 OnlineRuntime 注入：把 PlayerId 解析为持久化键（优先 SteamID 字符串，解析不到回退 pN）。</summary>
        public static Func<byte, string> ResolveSenderKey;
        private sealed class SenderPref { public bool Muted; public float Volume = 1f; }
        private static Dictionary<string, SenderPref> _prefsByKey = new Dictionary<string, SenderPref>();
        private static bool _prefsLoaded;
        private const string PrefsFileName = "inari.online.voice.json";
        public static int ActiveReceivers => _receivers.Count;
        public static int ActivePlaybacks => _playbacks.Count;
        public static long PacketsSent { get; private set; }
        public static long PacketsReceived { get; private set; }
        public static long FramesDecoded { get; private set; }
        public static long DecodeErrors { get; private set; }
        public static long PcmBytesDecoded { get; private set; }
        private static bool _loggedFirstPacket;
        private static bool _loggedFirstDecode;
        private static int _decodeErrorLogs;
        public static long RouterDroppedRate => _router.DroppedRate;

        private static readonly VoiceRouter _router = new VoiceRouter();
        private static readonly Dictionary<byte, VoiceReceiver> _receivers = new Dictionary<byte, VoiceReceiver>();
        private static readonly Dictionary<byte, VoicePlayback> _playbacks = new Dictionary<byte, VoicePlayback>();
        private static readonly Dictionary<byte, long> _lastVoiceMs = new Dictionary<byte, long>();
        private static readonly List<byte[]> _fragBuffer = new List<byte[]>(16);
        private static readonly List<VoiceFrameData> _frameBuffer = new List<VoiceFrameData>(16);
        private static readonly byte[] _captureBuf = new byte[8192];
        private static readonly byte[] _pcmBuf = new byte[65536];
        private static uint _optimalRate;
        private static ulong _frameId;
        private static ushort _seq;
        private static bool _sentStart;
        private static bool _ending;
        private static bool _steamVoiceUnavailable;
        private static float _nextRetryAt;
        private static bool _loggedUnavailable;
        private static float _lastLogAt;

        private static long NowMs => (long)(Time.unscaledTime * 1000f);
        private static byte LocalSenderId => OnlineRuntime.LocalPlayerIdValue;

        public static void SetHooks(Action<byte[], int> clientSend, Action<byte, byte[], int> hostBroadcastExcept)
        {
            ClientSendVoice = clientSend;
            HostBroadcastExcept = hostBroadcastExcept;
        }

        public static void ClearHooks()
        {
            ClientSendVoice = null;
            HostBroadcastExcept = null;
        }

        public static void Reset()
        {
            try { if (IsRecording) SteamUser.StopVoiceRecording(); } catch (Exception) { }
            IsRecording = false;
            _ending = false;
            _sentStart = false;
            SelfMuted = false;
            _router.Reset();
            _receivers.Clear();
            _lastVoiceMs.Clear();
            foreach (var kv in _playbacks)
            {
                try { if (kv.Value != null) UnityEngine.Object.Destroy(kv.Value.gameObject); } catch (Exception) { }
            }
            _playbacks.Clear();
            Status = "语音未启用";
        }

        public static bool IsSpeaking(byte playerId)
        {
            return _lastVoiceMs.TryGetValue(playerId, out var t) && NowMs - t <= 350;
        }

        public static bool HasReceiver(byte playerId) => _receivers.ContainsKey(playerId) || _playbacks.ContainsKey(playerId);

        public static void GetSpeakingSenders(List<byte> dst, int max = 4)
        {
            if (dst == null) return;
            long now = NowMs;
            foreach (var kv in _lastVoiceMs)
            {
                if (dst.Count >= max) break;
                if (now - kv.Value <= 350 && kv.Key != LocalSenderId) dst.Add(kv.Key);
            }
        }

        public static void ToggleSelfMute()
        {
            SelfMuted = !SelfMuted;
            if (SelfMuted && IsRecording)
            {
                try { SteamUser.StopVoiceRecording(); } catch (Exception) { }
                IsRecording = false;
                _ending = true;
            }
        }

        // ------------------------------------------------------------------ 每玩家静音/音量（持久化 inari.online.voice.json）

        private static string KeyFor(byte sender)
        {
            try
            {
                var k = ResolveSenderKey?.Invoke(sender);
                if (!string.IsNullOrEmpty(k)) return k;
            }
            catch (Exception) { }
            return "p" + sender;
        }

        private static string PrefsPath()
        {
            try { return Path.Combine(Paths.ConfigPath, PrefsFileName); }
            catch (Exception) { return PrefsFileName; }
        }

        private static void EnsurePrefsLoaded()
        {
            if (_prefsLoaded) return;
            _prefsLoaded = true;
            try
            {
                string path = PrefsPath();
                if (!File.Exists(path)) return;
                string txt = File.ReadAllText(path);
                int pi = txt.IndexOf("\"players\":{", StringComparison.Ordinal);
                if (pi < 0) return;
                int i = pi + "\"players\":{".Length;
                while (i < txt.Length)
                {
                    int q1 = txt.IndexOf('"', i);
                    if (q1 < 0) break;
                    int q2 = txt.IndexOf('"', q1 + 1);
                    if (q2 < 0) break;
                    string key = txt.Substring(q1 + 1, q2 - q1 - 1);
                    int objEnd = txt.IndexOf('}', q2);
                    if (objEnd < 0) break;
                    string body = txt.Substring(q2 + 1, objEnd - q2 - 1);
                    var pref = new SenderPref();
                    int mi = body.IndexOf("\"muted\":", StringComparison.Ordinal);
                    if (mi >= 0) pref.Muted = body.Substring(mi + 8).TrimStart().StartsWith("true", StringComparison.OrdinalIgnoreCase);
                    int vi = body.IndexOf("\"volume\":", StringComparison.Ordinal);
                    if (vi >= 0)
                    {
                        int vs = vi + 9;
                        int ve = body.IndexOfAny(new[] { ',', '}', ' ' }, vs);
                        string num = ve < 0 ? body.Substring(vs) : body.Substring(vs, ve - vs);
                        if (float.TryParse(num, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v))
                            pref.Volume = Mathf.Clamp01(v);
                    }
                    _prefsByKey[key] = pref;
                    i = objEnd + 1;
                    if (i < txt.Length && txt[i] == ',') i++;
                }
            }
            catch (Exception) { }
        }

        private static SenderPref GetPref(byte sender)
        {
            EnsurePrefsLoaded();
            string key = KeyFor(sender);
            if (!_prefsByKey.TryGetValue(key, out var pref))
            {
                pref = new SenderPref();
                _prefsByKey[key] = pref;
            }
            return pref;
        }

        public static bool IsSenderMuted(byte sender) => GetPref(sender).Muted;
        public static float GetSenderVolume(byte sender) => GetPref(sender).Volume;

        public static void SetSenderMuted(byte sender, bool muted)
        {
            var pref = GetPref(sender);
            pref.Muted = muted;
            if (muted && _playbacks.TryGetValue(sender, out var pb) && pb != null) pb.Clear();
            SavePrefsNow();
        }

        public static void SetSenderVolume(byte sender, float volume)
        {
            var pref = GetPref(sender);
            pref.Volume = Mathf.Clamp01(volume);
            SavePrefsNow();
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
                    string key = (kv.Key ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"");
                    sb.Append('\"').Append(key).Append("\":{\"muted\":").Append(kv.Value.Muted ? "true" : "false")
                      .Append(",\"volume\":").Append(kv.Value.Volume.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append('}');
                }
                sb.Append("}}");
                Directory.CreateDirectory(Path.GetDirectoryName(PrefsPath()) ?? ".");
                File.WriteAllText(PrefsPath(), sb.ToString());
            }
            catch (Exception) { }
        }

        public static bool IsAnyRemoteSpeaking()
        {
            long now = NowMs;
            foreach (var kv in _lastVoiceMs) if (now - kv.Value <= 350) return true;
            return false;
        }

        // ------------------------------------------------------------------ 接收路径

        /// <summary>房主收到客人语音：校验/限速/重写 sender → 本地播放 → 转发给其他客人。</summary>
        public static void OnHostVoiceFromGuest(byte peerId, byte[] data)
        {
            if (data == null || data.Length == 0) return;
            long now = NowMs;
            if (!_router.RouteFromGuest(peerId, data, 0, data.Length, now, out var rewritten))
            {
                MaybeLog($"[Voice] 丢弃无效/超速语音包：来自 P{peerId}，无效 {_router.DroppedInvalid}，超速 {_router.DroppedRate}");
                return;
            }
            PacketsReceived++;
            LogFirstPacket(peerId, rewritten.Length);
            try { HostBroadcastExcept?.Invoke(peerId, rewritten, rewritten.Length); } catch (Exception) { }
            FeedRaw(rewritten, now);
        }

        /// <summary>客人收到房主转发/房主自身/其他客人的语音包。</summary>
        public static void OnClientVoice(byte[] data)
        {
            if (data == null || data.Length == 0) return;
            long now = NowMs;
            if (!VoicePacket.TryDecode(data, 0, data.Length, out var pkt))
            {
                MaybeLog("[Voice] 客人收到无效语音包，已丢弃");
                return;
            }
            if (pkt.Sender == LocalSenderId) return; // 不回放自己
            PacketsReceived++;
            LogFirstPacket(pkt.Sender, data.Length);
            FeedPacket(pkt, now);
        }

        private static void LogFirstPacket(byte sender, int bytes)
        {
            if (_loggedFirstPacket) return;
            _loggedFirstPacket = true;
            InariOnlinePlugin.Log?.LogInfo($"[Voice] 收到首个语音包：sender=P{sender} bytes={bytes} role={OnlineRuntime.Role}");
        }

        private static void FeedRaw(byte[] data, long now)
        {
            if (!VoicePacket.TryDecode(data, 0, data.Length, out var pkt)) return;
            FeedPacket(pkt, now);
        }

        private static void FeedPacket(VoicePacket pkt, long now)
        {
            if (pkt.Sender == 0 && LocalSenderId == 0) return; // 房主不接收自己的包
            if (!_receivers.TryGetValue(pkt.Sender, out var rx))
            {
                rx = new VoiceReceiver { TargetDelayMs = InariOnlinePlugin.Cfg.VoiceJitterMs.Value };
                _receivers[pkt.Sender] = rx;
            }
            rx.TargetDelayMs = InariOnlinePlugin.Cfg.VoiceJitterMs.Value;
            rx.OnPacket(pkt, now);
            _lastVoiceMs[pkt.Sender] = now;
        }

        // ------------------------------------------------------------------ 采集路径

        private static Key GetPttKey()
        {
            var raw = InariOnlinePlugin.Cfg.VoicePushToTalkKey.Value;
            if (!string.IsNullOrEmpty(raw) && Enum.TryParse<Key>(raw, true, out var k)) return k;
            return Key.V;
        }

        /// <summary>由 OnlineRuntime.Poll 每帧调用。</summary>
        public static void Tick()
        {
            long now = NowMs;
            var cfg = InariOnlinePlugin.Cfg;
            bool allowed = OnlineRuntime.VoiceAllowed;
            bool enabled = cfg.VoiceEnabled.Value && allowed;

            if (!enabled)
            {
                if (IsRecording)
                {
                    try { SteamUser.StopVoiceRecording(); } catch (Exception) { }
                    IsRecording = false;
                    _ending = true;
                }
                if (_ending) DrainTailAndSend();
                Status = allowed ? (cfg.VoiceEnabled.Value ? "语音就绪" : "语音已关闭（在设置→语音中开启）") : "语音未启用（仅在联机游戏中进行）";
                DecodeAndPlay(now, cfg.VoiceVolume.Value);
                return;
            }

            if (_steamVoiceUnavailable)
            {
                if (Time.unscaledTime < _nextRetryAt) { DecodeAndPlay(now, cfg.VoiceVolume.Value); return; }
                _steamVoiceUnavailable = false;
            }

            var kb = Keyboard.current;
            if (kb != null)
            {
                Key muteKey = Key.M;
                if (!string.IsNullOrEmpty(cfg.VoiceSelfMuteKey.Value) && Enum.TryParse<Key>(cfg.VoiceSelfMuteKey.Value, true, out var mk)) muteKey = mk;
                if (kb[muteKey].wasPressedThisFrame) ToggleSelfMute();
            }
            bool held = !SelfMuted && kb != null && kb[GetPttKey()].isPressed;
            if (!held && IsRecording && !SelfMuted) { /* 松开处理在下面同一分支 */ }
            if (held && !IsRecording)
            {
                try
                {
                    SteamUser.StartVoiceRecording();
                    IsRecording = true;
                    _sentStart = false;
                    Status = $"语音：按住 {cfg.VoicePushToTalkKey.Value} 说话中";
                }
                catch (Exception ex)
                {
                    _steamVoiceUnavailable = true;
                    _nextRetryAt = Time.unscaledTime + 2f;
                    Status = "语音不可用：" + ex.Message;
                }
            }
            else if (!held && IsRecording)
            {
                try { SteamUser.StopVoiceRecording(); } catch (Exception) { }
                IsRecording = false;
                _ending = true;
                Status = SelfMuted ? "语音：自己已静音（按静音键取消）" : "语音：安静";
            }

            if (IsRecording || _ending)
            {
                DrainTailAndSend();
            }
            else if (Status == "语音未启用") Status = SelfMuted ? "语音：自己已静音（按静音键取消）" : "语音：安静";
            else if (Status != "语音：安静" && !IsRecording) Status = SelfMuted ? "语音：自己已静音（按静音键取消）" : "语音：安静";

            DecodeAndPlay(now, cfg.VoiceVolume.Value);
        }

        private static void DrainTailAndSend()
        {
            if (_steamVoiceUnavailable) { _ending = false; return; }
            try
            {
                bool gotAny = false;
                for (int guard = 0; guard < 8; guard++)
                {
                    var avail = SteamUser.GetAvailableVoice(out uint compressedBytes);
                    if (avail == EVoiceResult.k_EVoiceResultOK && compressedBytes > 0)
                    {
                        var got = SteamUser.GetVoice(true, _captureBuf, (uint)_captureBuf.Length, out uint written);
                        if (got == EVoiceResult.k_EVoiceResultOK && written > 0)
                        {
                            byte flags = 0;
                            if (!_sentStart) { flags |= VoiceConstants.FlagStart; _sentStart = true; }
                            SendCaptured(_captureBuf, (int)written, flags);
                            gotAny = true;
                            continue;
                        }
                    }
                    if (avail == EVoiceResult.k_EVoiceResultNoData || avail == EVoiceResult.k_EVoiceResultNotInitialized)
                    {
                        if (_ending)
                        {
                            // 结束标记：空负载包（仅当本次说话发过包头或至少一轮轮询）
                            var p = new VoicePacket { Kind = 0, Flags = VoiceConstants.FlagEnd, Sender = LocalSenderId, FrameId = _frameId++, Seq = _seq++, Payload = Array.Empty<byte>() };
                            SendEncoded(p.Encode());
                            _ending = false;
                            _sentStart = false;
                        }
                        break;
                    }
                    if (avail == EVoiceResult.k_EVoiceResultNotRecording)
                    {
                        if (_ending)
                        {
                            var p = new VoicePacket { Kind = 0, Flags = VoiceConstants.FlagEnd, Sender = LocalSenderId, FrameId = _frameId++, Seq = _seq++, Payload = Array.Empty<byte>() };
                            SendEncoded(p.Encode());
                            _ending = false;
                            _sentStart = false;
                        }
                        break;
                    }
                    break; // 其它错误：结束本轮，不发送结束包以免空转
                }
                if (!gotAny && _ending) { /* 下一帧继续；若持续无数据最多再等 20 帧由调用方处理 */ }
            }
            catch (Exception ex)
            {
                _ending = false;
                _steamVoiceUnavailable = true;
                _nextRetryAt = Time.unscaledTime + 2f;
                if (!_loggedUnavailable)
                {
                    _loggedUnavailable = true;
                    InariOnlinePlugin.Log?.LogWarning("[Voice] Steam Voice 采集异常（可能没有麦克风或权限被拒）：" + ex.Message);
                }
            }
        }

        private static void SendCaptured(byte[] buf, int length, byte flags)
        {
            _fragBuffer.Clear();
            if (!VoiceCodec.Fragment(buf, length, _frameId, _seq, flags, LocalSenderId, _fragBuffer)) return;
            _frameId++;
            _seq++;
            for (int i = 0; i < _fragBuffer.Count; i++) SendEncoded(_fragBuffer[i]);
        }

        private static void SendEncoded(byte[] encoded)
        {
            if (encoded == null || encoded.Length == 0) return;
            try
            {
                if (LocalSenderId == 0)
                {
                    HostBroadcastExcept?.Invoke(255, encoded, encoded.Length);
                }
                else
                {
                    ClientSendVoice?.Invoke(encoded, encoded.Length);
                }
                PacketsSent++;
            }
            catch (Exception) { }
        }

        // ------------------------------------------------------------------ 解码与播放

        private static uint OptimalRate()
        {
            if (_optimalRate != 0) return _optimalRate;
            try
            {
                _optimalRate = SteamUser.GetVoiceOptimalSampleRate();
            }
            catch (Exception) { }
            if (_optimalRate < 8000 || _optimalRate > 96000) _optimalRate = 48000;
            return _optimalRate;
        }

        private static void DecodeAndPlay(long now, float volume)
        {
            if (_receivers.Count == 0) return;
            List<byte> deadSenders = null;
            foreach (var kv in _receivers)
            {
                _frameBuffer.Clear();
                kv.Value.Tick(now, _frameBuffer);
                for (int i = 0; i < _frameBuffer.Count; i++)
                {
                    var frame = _frameBuffer[i];
                    if (frame.Payload == null || frame.Payload.Length == 0) continue;
                    var pref = GetPref(kv.Key);
                    if (pref.Muted) continue;
                    DecodeFrame(kv.Key, frame.Payload, volume * pref.Volume);
                }
            }
            if (deadSenders != null) foreach (var pid in deadSenders) _receivers.Remove(pid);
            // 音量实时生效（总音量 × 每玩家音量；静音玩家保持 0）
            foreach (var kv in _playbacks)
            {
                if (kv.Value == null) continue;
                var pref = GetPref(kv.Key);
                kv.Value.SetGain(pref.Muted ? 0f : volume * pref.Volume);
            }
        }

        private static void DecodeFrame(byte sender, byte[] compressed, float volume)
        {
            try
            {
                uint rate = OptimalRate();
                var res = SteamUser.DecompressVoice(compressed, (uint)compressed.Length, _pcmBuf, (uint)_pcmBuf.Length, out uint written, rate);
                if (res != EVoiceResult.k_EVoiceResultOK || written == 0)
                {
                    if (res != EVoiceResult.k_EVoiceResultNoData)
                    {
                        DecodeErrors++;
                        if (_decodeErrorLogs++ < 3)
                            InariOnlinePlugin.Log?.LogWarning($"[Voice] DecompressVoice 失败：res={res} in={compressed.Length}B outBuf={_pcmBuf.Length}B rate={rate} written={written}");
                    }
                    return;
                }
                FramesDecoded++;
                PcmBytesDecoded += written;
                if (!_loggedFirstDecode)
                {
                    _loggedFirstDecode = true;
                    InariOnlinePlugin.Log?.LogInfo($"[Voice] 首帧解码成功：sender=P{sender} in={compressed.Length}B pcm={written}B rate={rate} 播放器数={_playbacks.Count}");
                }
                var pb = GetPlayback(sender, (int)rate, volume);
                if (pb != null) pb.EnqueuePcm16(_pcmBuf, (int)written);
            }
            catch (Exception ex)
            {
                DecodeErrors++;
                MaybeLog("[Voice] 解码语音失败：" + ex.Message);
            }
        }

        private static VoicePlayback GetPlayback(byte sender, int rate, float volume)
        {
            if (_playbacks.TryGetValue(sender, out var pb) && pb != null) return pb;
            try
            {
                pb = VoicePlayback.Create(sender, rate, volume);
                _playbacks[sender] = pb;
                return pb;
            }
            catch (Exception ex)
            {
                MaybeLog("[Voice] 创建播放器异常：" + ex.Message);
                return null;
            }
        }

        private static void MaybeLog(string msg)
        {
            if (Time.unscaledTime - _lastLogAt < 2f) return;
            _lastLogAt = Time.unscaledTime;
            InariOnlinePlugin.Log?.LogWarning(msg);
        }
    }
}
