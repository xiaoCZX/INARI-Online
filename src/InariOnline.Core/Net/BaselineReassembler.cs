using System;
using InariOnline.Core.Protocol;

namespace InariOnline.Core.Net
{
    /// <summary>基线（全量世界状态）分片重组 + CRC32 校验。分片走可靠无序通道，允许乱序/重复到达。</summary>
    public sealed class BaselineReassembler
    {
        private uint _baselineId;
        private uint _roundId;
        private uint _hostTick;
        private int _expectedSize;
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
            _chunkCount = 0;
            _chunks = null;
            _received = 0;
            _endReceived = false;
        }

        public bool Begin(BaselineBeginMsg msg)
        {
            if (msg == null || msg.BaselineId == 0 || msg.Compressed || msg.UncompressedSize > ProtocolConstants.MaxBaselineBytes ||
                msg.ChunkCount != ProtocolConstants.BaselineChunkCount((int)msg.UncompressedSize)) return false;
            Reset();
            _baselineId = msg.BaselineId;
            _roundId = msg.RoundId;
            _hostTick = msg.HostTick;
            _expectedSize = (int)msg.UncompressedSize;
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
            if (!_active || msg == null || msg.BaselineId != _baselineId || msg.RoundId != _roundId) return false;
            if (msg.Index >= _chunkCount) return false;
            int expected = Math.Min(ProtocolConstants.MaxBaselineChunkBytes, _expectedSize - msg.Index * ProtocolConstants.MaxBaselineChunkBytes);
            if (msg.Data == null || msg.Data.Length != expected) return false;
            if (_chunks[msg.Index] != null) return true; // 重复分片忽略
            _chunks[msg.Index] = msg.Data;
            _received++;
            return true;
        }

        public bool MarkEnd(BaselineEndMsg msg)
        {
            if (!_active || msg == null || msg.BaselineId != _baselineId || msg.RoundId != _roundId || msg.HostTick != _hostTick) return false;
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

            var result = new byte[_expectedSize];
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
            if (baseline.Length > ProtocolConstants.MaxBaselineBytes)
                throw new InvalidOperationException($"baseline exceeds {ProtocolConstants.MaxBaselineBytes} bytes");
            int count = ProtocolConstants.BaselineChunkCount(baseline.Length);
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
