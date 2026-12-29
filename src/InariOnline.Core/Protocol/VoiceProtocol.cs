using System;
using System.Collections.Generic;

namespace InariOnline.Core.Protocol
{
    /// <summary>语音协议常量（M8）。语音走独立通道（PacketChannel.Voice=6，不可靠保序），与快照/输入/控制流互不阻塞。</summary>
    public static class VoiceConstants
    {
        public const byte Version = 1;
        public const int HeaderBytes = 20;
        public const int MaxPayloadBytes = 900;
        public const int MaxPacketBytes = HeaderBytes + MaxPayloadBytes; // 920
        public const int MaxFragments = 32;
        public const int MaxPacketsPerSecond = 120;
        public const int ReassemblyTimeoutMs = 100;
        public const int DefaultJitterTargetMs = 80;
        public const int FrameIntervalMs = 20;
        public const byte FlagStart = 1;
        public const byte FlagEnd = 2;
        public const byte FlagSilence = 4;
    }

    /// <summary>
    /// 语音包（压缩的 Steam Voice / Opus 数据或分片）。
    /// 线上布局：version(1) kind(1) flags(1) sender(1) frameId(8) seq(2) fragIndex(2) fragCount(2) payloadLen(2) payload(≤900)。
    /// sender 由房主按连接身份强制重写，不信任客人包内原值。
    /// </summary>
    public sealed class VoicePacket
    {
        public byte Version = VoiceConstants.Version;
        public byte Kind;        // 0=完整帧 1=分片
        public byte Flags;       // bit0 起始说话 bit1 结束说话 bit2 静音占位
        public byte Sender;      // 0=房主 1..3=客人
        public ulong FrameId;
        public ushort Seq;
        public ushort FragIndex;
        public ushort FragCount = 1;
        public byte[] Payload = Array.Empty<byte>();

        public bool IsStart => (Flags & VoiceConstants.FlagStart) != 0;
        public bool IsEnd => (Flags & VoiceConstants.FlagEnd) != 0;

        public byte[] Encode()
        {
            var payload = Payload ?? Array.Empty<byte>();
            int len = Math.Min(payload.Length, VoiceConstants.MaxPayloadBytes);
            var buf = new byte[VoiceConstants.HeaderBytes + len];
            buf[0] = Version;
            buf[1] = Kind;
            buf[2] = Flags;
            buf[3] = Sender;
            WriteU64(buf, 4, FrameId);
            buf[12] = (byte)(Seq & 0xFF); buf[13] = (byte)(Seq >> 8);
            buf[14] = (byte)(FragIndex & 0xFF); buf[15] = (byte)(FragIndex >> 8);
            buf[16] = (byte)(FragCount & 0xFF); buf[17] = (byte)(FragCount >> 8);
            buf[18] = (byte)(len & 0xFF); buf[19] = (byte)(len >> 8);
            if (len > 0) Buffer.BlockCopy(payload, 0, buf, VoiceConstants.HeaderBytes, len);
            return buf;
        }

        public static bool TryDecode(byte[] data, int offset, int length, out VoicePacket pkt)
        {
            pkt = null;
            if (data == null || offset < 0 || length < VoiceConstants.HeaderBytes || offset + length > data.Length) return false;
            byte version = data[offset];
            if (version != VoiceConstants.Version) return false;
            byte kind = data[offset + 1];
            if (kind > 1) return false;
            byte flags = data[offset + 2];
            byte sender = data[offset + 3];
            ulong frameId = ReadU64(data, offset + 4);
            ushort seq = (ushort)(data[offset + 12] | (data[offset + 13] << 8));
            ushort fragIndex = (ushort)(data[offset + 14] | (data[offset + 15] << 8));
            ushort fragCount = (ushort)(data[offset + 16] | (data[offset + 17] << 8));
            ushort payloadLen = (ushort)(data[offset + 18] | (data[offset + 19] << 8));
            if (payloadLen > VoiceConstants.MaxPayloadBytes) return false;
            if (fragCount < 1 || fragCount > VoiceConstants.MaxFragments) return false;
            if (fragIndex >= fragCount) return false;
            if (kind == 0 && (fragIndex != 0 || fragCount != 1)) return false;
            if (length != VoiceConstants.HeaderBytes + payloadLen) return false;
            var payload = payloadLen == 0 ? Array.Empty<byte>() : new byte[payloadLen];
            if (payloadLen > 0) Buffer.BlockCopy(data, offset + VoiceConstants.HeaderBytes, payload, 0, payloadLen);
            pkt = new VoicePacket
            {
                Version = version, Kind = kind, Flags = flags, Sender = sender, FrameId = frameId,
                Seq = seq, FragIndex = fragIndex, FragCount = fragCount, Payload = payload
            };
            return true;
        }

        private static void WriteU64(byte[] buf, int off, ulong v)
        {
            for (int i = 0; i < 8; i++) buf[off + i] = (byte)(v >> (8 * i));
        }

        private static ulong ReadU64(byte[] buf, int off)
        {
            ulong v = 0;
            for (int i = 0; i < 8; i++) v |= ((ulong)buf[off + i]) << (8 * i);
            return v;
        }
    }

    /// <summary>把压缩语音块切分为可发送的 VoicePacket（超过 900 字节时按分片发送）。</summary>
    public static class VoiceCodec
    {
        public static bool Fragment(byte[] compressed, int length, ulong frameId, ushort seq, byte flags, byte sender, List<byte[]> output)
        {
            if (output == null) return false;
            if (compressed == null || length < 0 || length > compressed.Length) return false;
            if (length == 0)
            {
                var p = new VoicePacket { Kind = 0, Flags = flags, Sender = sender, FrameId = frameId, Seq = seq, FragIndex = 0, FragCount = 1, Payload = Array.Empty<byte>() };
                output.Add(p.Encode());
                return true;
            }
            int fragCount = (length + VoiceConstants.MaxPayloadBytes - 1) / VoiceConstants.MaxPayloadBytes;
            if (fragCount > VoiceConstants.MaxFragments) return false;
            byte kind = fragCount > 1 ? (byte)1 : (byte)0;
            for (int i = 0; i < fragCount; i++)
            {
                int off = i * VoiceConstants.MaxPayloadBytes;
                int len = Math.Min(VoiceConstants.MaxPayloadBytes, length - off);
                var payload = new byte[len];
                Buffer.BlockCopy(compressed, off, payload, 0, len);
                var p = new VoicePacket
                {
                    Kind = kind, Flags = flags, Sender = sender, FrameId = frameId, Seq = seq,
                    FragIndex = (ushort)i, FragCount = (ushort)fragCount, Payload = payload
                };
                output.Add(p.Encode());
            }
            return true;
        }
    }

    /// <summary>房主端语音路由：校验包格式、按发送者令牌桶限速、强制重写 sender 为连接身份。不信任客人包内 sender。</summary>
    public sealed class VoiceRouter
    {
        private sealed class Bucket
        {
            public double Tokens = VoiceConstants.MaxPacketsPerSecond;
            public long LastMs;
        }

        private readonly Dictionary<byte, Bucket> _buckets = new Dictionary<byte, Bucket>();
        public long Forwarded { get; private set; }
        public long DroppedRate { get; private set; }
        public long DroppedInvalid { get; private set; }

        public void Reset() { _buckets.Clear(); }

        public bool RouteFromGuest(byte peerId, byte[] data, int offset, int length, long nowMs, out byte[] rewritten)
        {
            rewritten = null;
            if (!VoicePacket.TryDecode(data, offset, length, out _)) { DroppedInvalid++; return false; }
            if (!_buckets.TryGetValue(peerId, out var b))
            {
                b = new Bucket { Tokens = VoiceConstants.MaxPacketsPerSecond, LastMs = nowMs };
                _buckets[peerId] = b;
            }
            double elapsed = Math.Max(0.0, (nowMs - b.LastMs) / 1000.0);
            b.LastMs = nowMs;
            b.Tokens = Math.Min(VoiceConstants.MaxPacketsPerSecond, b.Tokens + elapsed * VoiceConstants.MaxPacketsPerSecond);
            if (b.Tokens < 1.0) { DroppedRate++; return false; }
            b.Tokens -= 1.0;
            rewritten = new byte[length];
            Buffer.BlockCopy(data, offset, rewritten, 0, length);
            rewritten[3] = peerId; // 强制 sender = 隧道身份
            Forwarded++;
            return true;
        }
    }

    /// <summary>一帧完整解码前的压缩语音块（由 VoiceReceiver 按 seq 顺序输出）。</summary>
    public struct VoiceFrameData
    {
        public byte Sender;
        public ulong FrameId;
        public ushort Seq;
        public byte Flags;
        public byte[] Payload;
    }

    /// <summary>
    /// 单个远端说话者的语音重组 + 抖动缓冲：
    /// - 分片按 frameId 重组（100ms 内收齐，缺片丢弃整帧）；
    /// - 完整帧进入按 seq 排序的抖动缓冲，目标提前量默认 80ms，按 20ms 节拍输出；
    /// - 迟到/重复帧丢弃；seq 跳跃（丢包）等待约 80ms 后跳到下一可用帧继续播放。
    /// 非线程安全：仅在主线程调用。
    /// </summary>
    public sealed class VoiceReceiver
    {
        private sealed class Frag
        {
            public byte[][] Parts;
            public byte Flags;
            public ushort Seq;
            public long FirstMs;
            public int Received;
        }

        private sealed class Done
        {
            public ulong FrameId;
            public ushort Seq;
            public byte Flags;
            public byte[] Payload;
        }

        private readonly Dictionary<ulong, Frag> _frags = new Dictionary<ulong, Frag>();
        private readonly List<Done> _queue = new List<Done>(32);
        private ushort _nextSeq;
        private bool _started;
        private long _dueMs;
        private long _emptySince;
        private long _firstArrivalMs;
        private long _lastEnqueueMs = -1;
        private double _intervalEmaMs = VoiceConstants.FrameIntervalMs;
        private int _targetDelayMs = VoiceConstants.DefaultJitterTargetMs;

        public int TargetDelayMs { get => _targetDelayMs; set => _targetDelayMs = Math.Max(40, Math.Min(150, value)); }
        public long FramesCompleted { get; private set; }
        public long FramesEmitted { get; private set; }
        public long FramesDropped { get; private set; }
        public long FragmentsDropped { get; private set; }
        public int QueueCount => _queue.Count;
        public int PendingFragments => _frags.Count;

        private static bool SeqLess(ushort a, ushort b) => (short)(a - b) < 0;

        public void Reset()
        {
            _frags.Clear(); _queue.Clear(); _started = false; _dueMs = 0; _emptySince = 0;
            _lastEnqueueMs = -1; _intervalEmaMs = VoiceConstants.FrameIntervalMs;
        }

        public void OnPacket(VoicePacket pkt, long nowMs)
        {
            if (pkt == null) return;
            if (pkt.Kind == 0)
            {
                Enqueue(pkt.FrameId, pkt.Seq, pkt.Flags, pkt.Payload, nowMs);
                return;
            }
            if (!_frags.TryGetValue(pkt.FrameId, out var frag))
            {
                if (_frags.Count >= 32) PurgeFragments(nowMs);
                if (_frags.Count >= 32) { FragmentsDropped++; return; }
                frag = new Frag
                {
                    Parts = new byte[pkt.FragCount][],
                    Flags = pkt.Flags, Seq = pkt.Seq, FirstMs = nowMs
                };
                _frags[pkt.FrameId] = frag;
            }
            if (frag.Parts.Length != pkt.FragCount || frag.Parts[pkt.FragIndex] != null) return; // 参数不一致或重复分片
            var raw = pkt.Payload ?? Array.Empty<byte>();
            var copy = new byte[raw.Length];
            if (raw.Length > 0) Buffer.BlockCopy(raw, 0, copy, 0, raw.Length);
            frag.Parts[pkt.FragIndex] = copy;
            frag.Received++;
            if (frag.Received >= frag.Parts.Length)
            {
                _frags.Remove(pkt.FrameId);
                int total = 0;
                for (int i = 0; i < frag.Parts.Length; i++) total += frag.Parts[i]?.Length ?? 0;
                var payload = new byte[total];
                int off = 0;
                for (int i = 0; i < frag.Parts.Length; i++)
                {
                    var part = frag.Parts[i];
                    if (part != null && part.Length > 0) { Buffer.BlockCopy(part, 0, payload, off, part.Length); off += part.Length; }
                }
                Enqueue(pkt.FrameId, frag.Seq, frag.Flags, payload, nowMs);
            }
        }

        private void Enqueue(ulong frameId, ushort seq, byte flags, byte[] payload, long nowMs)
        {
            if (_started && SeqLess(seq, _nextSeq)) { FramesDropped++; return; }
            for (int i = 0; i < _queue.Count; i++)
            {
                if (_queue[i].Seq == seq) { FramesDropped++; return; }
            }
            if (_queue.Count >= 64) { FramesDropped++; return; }
            if (_lastEnqueueMs >= 0)
            {
                long dt = nowMs - _lastEnqueueMs;
                if (dt >= 5 && dt <= 500) _intervalEmaMs = _intervalEmaMs * 0.7 + dt * 0.3; // 自适应 Steam Voice 实际帧间隔（常见约 80–100ms/帧）
            }
            _lastEnqueueMs = nowMs;
            if (_queue.Count == 0) _firstArrivalMs = nowMs;
            _queue.Add(new Done { FrameId = frameId, Seq = seq, Flags = flags, Payload = payload ?? Array.Empty<byte>() });
            FramesCompleted++;
        }

        private void PurgeFragments(long nowMs)
        {
            if (_frags.Count == 0) return;
            List<ulong> dead = null;
            foreach (var kv in _frags)
            {
                if (nowMs - kv.Value.FirstMs > VoiceConstants.ReassemblyTimeoutMs)
                {
                    if (dead == null) dead = new List<ulong>();
                    dead.Add(kv.Key);
                }
            }
            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++) { _frags.Remove(dead[i]); FragmentsDropped++; FramesDropped++; }
        }

        /// <summary>主线程每帧调用：输出到期的完整帧（按 seq 顺序）。</summary>
        public void Tick(long nowMs, List<VoiceFrameData> output)
        {
            PurgeFragments(nowMs);
            if (output == null) return;
            if (_queue.Count == 0)
            {
                if (_started && nowMs - _emptySince > 250) { _started = false; _dueMs = 0; _lastEnqueueMs = -1; }
                return;
            }
            if (!_started)
            {
                ushort minSeq = _queue[0].Seq;
                for (int i = 1; i < _queue.Count; i++) if (SeqLess(_queue[i].Seq, minSeq)) minSeq = _queue[i].Seq;
                _nextSeq = minSeq;
                _started = true;
                _dueMs = _firstArrivalMs + _targetDelayMs;
                if (_dueMs < nowMs) _dueMs = nowMs;
                _emptySince = nowMs;
            }
            int guard = 0;
            while (_queue.Count > 0 && guard++ < 16)
            {
                // 丢弃已过期（小于 nextSeq）的帧
                for (int i = _queue.Count - 1; i >= 0; i--)
                {
                    if (SeqLess(_queue[i].Seq, _nextSeq)) { _queue.RemoveAt(i); FramesDropped++; }
                }
                if (_queue.Count == 0) { _emptySince = nowMs; break; }
                if (nowMs < _dueMs) break;

                int foundIdx = -1;
                ushort minSeq = _queue[0].Seq;
                for (int i = 0; i < _queue.Count; i++)
                {
                    if (_queue[i].Seq == _nextSeq) { foundIdx = i; break; }
                    if (SeqLess(_queue[i].Seq, minSeq)) minSeq = _queue[i].Seq;
                }
                if (foundIdx < 0)
                {
                    // 等待丢失的 seq：超过 80ms 仍没来则跳到下一可用帧继续播放
                    if (nowMs - _dueMs < 80) break;
                    _nextSeq = minSeq;
                    continue;
                }
                var done = _queue[foundIdx];
                _queue.RemoveAt(foundIdx);
                output.Add(new VoiceFrameData { Sender = 0, FrameId = done.FrameId, Seq = done.Seq, Flags = done.Flags, Payload = done.Payload });
                FramesEmitted++;
                _nextSeq = (ushort)(_nextSeq + 1);
                long interval = (long)Math.Round(_intervalEmaMs);
                if (interval < 12) interval = 12;
                if (interval > 150) interval = 150;
                _dueMs += interval;
                if (_dueMs < nowMs) _dueMs = nowMs; // 落后于实时节奏时以当前时间为下一节拍基准，避免用过期 due 立即跳过新缺口
                _emptySince = nowMs;
            }
        }
    }
}
