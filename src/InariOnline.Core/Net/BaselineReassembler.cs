using System;
using InariOnline.Core.Protocol;

namespace InariOnline.Core.Net
{
    /// <summary>基线（全量世界状态）分片重组 + CRC32 校验。分片走可靠无序通道，允许乱序/重复到达。</summary>
    public sealed class BaselineReassembler
    {
        private uint _baselineId;
        private uint _hostTick;
        private uint _expectedSize;
        private uint _expectedCrc;
        private ushort _chunkCount;
        private byte[][] _chunks;
        private int _received;
        private bool _endReceived;
        private bool _active;

        public bool IsActive => _active;
        public uint CurrentBaselineId => _baselineId;
        public int ReceivedCount => _received;
        public int ChunkCount => _chunkCount;

        public void Reset()
        {
            _active = false;
            _baselineId = 0;
            _chunks = null;
            _received = 0;
            _endReceived = false;
        }

        public bool Begin(BaselineBeginMsg msg)
        {
            Reset();
            if (msg == null) return false;
            if (msg.ChunkCount < 1 || msg.ChunkCount > ProtocolConstants.MaxBaselineChunks) return false;
            if (msg.UncompressedSize > ProtocolConstants.MaxBaselineBytes) return false;
            if (msg.Compressed) return false; // v1 暂不启用压缩（保留标志位）
            _baselineId = msg.BaselineId;
            _hostTick = msg.HostTick;
            _expectedSize = msg.UncompressedSize;
            _expectedCrc = msg.Crc32;
            _chunkCount = msg.ChunkCount;
            _chunks = new byte[_chunkCount][];
            _received = 0;
            _endReceived = false;
            _active = true;
            return true;
        }

        public bool AddChunk(BaselineChunkMsg msg)
        {
            if (!_active || msg == null || msg.BaselineId != _baselineId) return false;
            if (msg.Index >= _chunkCount) return false;
            if (msg.Data == null || msg.Data.Length > ProtocolConstants.MaxBaselineChunkBytes) return false;
            if (_chunks[msg.Index] != null) return true; // 重复分片忽略
            _chunks[msg.Index] = msg.Data;
            _received++;
            return true;
        }

        public bool MarkEnd(BaselineEndMsg msg)
        {
            if (!_active || msg == null || msg.BaselineId != _baselineId) return false;
            _endReceived = true;
            return true;
        }

        public bool IsComplete => _active && _endReceived && _received == _chunkCount;

        /// <summary>收齐且收到 End 时拼接并校验；成功返回基线字节，失败返回 null 并结束本次重组。</summary>
        public byte[] TryAssemble(out string error)
        {
            error = null;
            if (!IsComplete)
            {
                error = "incomplete";
                return null;
            }

            int total = 0;
            for (int i = 0; i < _chunkCount; i++)
            {
                if (_chunks[i] == null) { error = "missing chunk " + i; Reset(); return null; }
                total += _chunks[i].Length;
            }
            if (total != _expectedSize)
            {
                error = $"size mismatch {total} != {_expectedSize}";
                Reset();
                return null;
            }
            var result = new byte[total];
            int pos = 0;
            for (int i = 0; i < _chunkCount; i++)
            {
                Buffer.BlockCopy(_chunks[i], 0, result, pos, _chunks[i].Length);
                pos += _chunks[i].Length;
            }
            uint crc = Crc32.Compute(result);
            if (crc != _expectedCrc)
            {
                error = $"crc mismatch {crc:x8} != {_expectedCrc:x8}";
                Reset();
                return null;
            }
            Reset();
            return result;
        }

        /// <summary>房主侧把一份基线字节切成分片（每片 ≤ MaxBaselineChunkBytes）。</summary>
        public static byte[][] Split(byte[] baseline, out ushort chunkCount)
        {
            if (baseline == null) baseline = Array.Empty<byte>();
            int chunkSize = ProtocolConstants.MaxBaselineChunkBytes;
            int count = Math.Max(1, (baseline.Length + chunkSize - 1) / chunkSize);
            if (count > ProtocolConstants.MaxBaselineChunks) throw new InvalidOperationException("baseline too large");
            chunkCount = (ushort)count;
            var chunks = new byte[count][];
            for (int i = 0; i < count; i++)
            {
                int offset = i * chunkSize;
                int len = Math.Min(chunkSize, baseline.Length - offset);
                var data = new byte[len];
                if (len > 0) Buffer.BlockCopy(baseline, offset, data, 0, len);
                chunks[i] = data;
            }
            return chunks;
        }
    }
}
