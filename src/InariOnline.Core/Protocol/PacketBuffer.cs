using System;
using System.Buffers.Binary;
using System.Text;

namespace InariOnline.Core.Protocol
{
    internal static class PacketText
    {
        internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    }

    /// <summary>轻量小端二进制写入器（协议统一小端；字符串/字节数组带 ushort 长度前缀）。</summary>
    public sealed class PacketWriter
    {
        private byte[] _buffer;
        private int _position;

        public int Length => _position;
        public byte[] Buffer => _buffer;

        public PacketWriter(int capacity = 256)
        {
            _buffer = new byte[Math.Max(16, capacity)];
        }

        public void Reset() => _position = 0;

        private void Ensure(int additional)
        {
            int need = _position + additional;
            if (need <= _buffer.Length) return;
            int cap = _buffer.Length;
            while (cap < need) cap *= 2;
            Array.Resize(ref _buffer, cap);
        }

        public void WriteByte(byte v) { Ensure(1); _buffer[_position++] = v; }
        public void WriteBool(bool v) => WriteByte(v ? (byte)1 : (byte)0);
        public void WriteUShort(ushort v) { Ensure(2); BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_position, 2), v); _position += 2; }
        public void WriteShort(short v) { Ensure(2); BinaryPrimitives.WriteInt16LittleEndian(_buffer.AsSpan(_position, 2), v); _position += 2; }
        public void WriteUInt(uint v) { Ensure(4); BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_position, 4), v); _position += 4; }
        public void WriteInt(int v) { Ensure(4); BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_position, 4), v); _position += 4; }
        public void WriteULong(ulong v) { Ensure(8); BinaryPrimitives.WriteUInt64LittleEndian(_buffer.AsSpan(_position, 8), v); _position += 8; }
        public void WriteFloat(float v) { Ensure(4); BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_position, 4), BitConverter.SingleToInt32Bits(v)); _position += 4; }

        public void WriteBytes(ReadOnlySpan<byte> data)
        {
            if (data.Length > ushort.MaxValue) throw new ArgumentException("byte array too long for u16 length");
            WriteUShort((ushort)data.Length);
            Ensure(data.Length);
            data.CopyTo(_buffer.AsSpan(_position, data.Length));
            _position += data.Length;
        }

        public void WriteBytesRaw(ReadOnlySpan<byte> data)
        {
            Ensure(data.Length);
            data.CopyTo(_buffer.AsSpan(_position, data.Length));
            _position += data.Length;
        }

        public void WriteString(string value, int maxBytes = 64)
        {
            value = value ?? string.Empty;
            var bytes = Encoding.UTF8.GetBytes(value);
            if (bytes.Length > maxBytes) throw new ArgumentException($"string too long ({bytes.Length} > {maxBytes})");
            WriteBytes(bytes);
        }

        public byte[] ToArray()
        {
            var result = new byte[_position];
            System.Buffer.BlockCopy(_buffer, 0, result, 0, _position);
            return result;
        }
    }

    /// <summary>与 PacketWriter 对应的只读游标；任何越界/非法长度只返回 false，不抛异常（解码统一用 Try 模式）。</summary>
    public struct PacketReader
    {
        private readonly byte[] _data;
        private int _position;
        private readonly int _end;

        public PacketReader(byte[] data, int offset, int length)
        {
            _data = data ?? Array.Empty<byte>();
            _position = Math.Max(0, offset);
            _end = Math.Min(_data.Length, Math.Max(0, offset + length));
        }

        public PacketReader(byte[] data) : this(data, 0, data != null ? data.Length : 0) { }

        public int Remaining => _end - _position;
        public int Position => _position;

        public bool TryReadByte(out byte v)
        {
            v = 0;
            if (Remaining < 1) return false;
            v = _data[_position++];
            return true;
        }

        public bool TryReadBool(out bool v)
        {
            v = false;
            if (!TryReadByte(out var b) || b > 1) return false;
            v = b == 1;
            return true;
        }

        public bool TryReadUShort(out ushort v)
        {
            v = 0;
            if (Remaining < 2) return false;
            v = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(_position, 2));
            _position += 2;
            return true;
        }

        public bool TryReadShort(out short v)
        {
            v = 0;
            if (Remaining < 2) return false;
            v = BinaryPrimitives.ReadInt16LittleEndian(_data.AsSpan(_position, 2));
            _position += 2;
            return true;
        }

        public bool TryReadUInt(out uint v)
        {
            v = 0;
            if (Remaining < 4) return false;
            v = BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(_position, 4));
            _position += 4;
            return true;
        }

        public bool TryReadInt(out int v)
        {
            v = 0;
            if (Remaining < 4) return false;
            v = BinaryPrimitives.ReadInt32LittleEndian(_data.AsSpan(_position, 4));
            _position += 4;
            return true;
        }

        public bool TryReadULong(out ulong v)
        {
            v = 0;
            if (Remaining < 8) return false;
            v = BinaryPrimitives.ReadUInt64LittleEndian(_data.AsSpan(_position, 8));
            _position += 8;
            return true;
        }

        public bool TryReadFloat(out float v)
        {
            v = 0;
            if (Remaining < 4) return false;
            v = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(_data.AsSpan(_position, 4)));
            _position += 4;
            return true;
        }

        public bool TryReadBytes(int count, out byte[] result)
        {
            result = null;
            if (count < 0 || Remaining < count) return false;
            result = new byte[count];
            System.Buffer.BlockCopy(_data, _position, result, 0, count);
            _position += count;
            return true;
        }

        public bool TryReadBytesPrefixed(int maxLength, out byte[] result)
        {
            result = null;
            if (!TryReadUShort(out var len)) return false;
            if (len > maxLength) return false;
            return TryReadBytes(len, out result);
        }

        public bool TryReadString(int maxBytes, out string value)
        {
            value = null;
            if (!TryReadBytesPrefixed(maxBytes, out var bytes)) return false;
            try
            {
                value = PacketText.Utf8.GetString(bytes);
                return true;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }

        public bool TrySkip(int count)
        {
            if (count < 0 || Remaining < count) return false;
            _position += count;
            return true;
        }

        public bool IsAtEnd => Remaining == 0;
    }
}
