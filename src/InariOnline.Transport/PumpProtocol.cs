using System;
using System.Text;
using InariOnline.Core.Protocol;
using LiteNetLib.Utils;

namespace InariOnline.Transport
{
    public static class PumpProtocol
    {
        /// <summary>ASCII "IOP1" 的小端表示。</summary>
        public const uint Magic = 0x314F5049;
        public const ushort Version = 3;
        public const int MaxDatagramBytes = 1500;
        public const int MaxPendingLinks = 8;
        public const int HelloTimeoutSeconds = 5;
        public const int JoinTimeoutSeconds = 12;
        public const int HelloByteBudget = 4 * MaxDatagramBytes;
        public const int JoinByteBudget = 64 * MaxDatagramBytes;
        public const int TokenBytes = 16;
        public const int GameTagBytes = 8;
        public const int MaxModVersionLength = 32;
        public const int MaxRejectMessageLength = 120;
    }

    public enum PumpMessageType : byte
    {
        Hello = 0x01,
        Welcome = 0x02,
        Reject = 0x03
    }

    public enum PumpRejectReason : byte
    {
        VersionMismatch = 1,
        LobbyFull = 2,
        NotMember = 3,
        GameInProgress = 4,
        StaleSession = 5,
        InternalError = 6,
        InvalidHandshake = 7,
        GameBuildMismatch = 8,
        /// <summary>曾被房主踢出的客人已提交加入申请，等待房主在 10 秒内按 Y 同意 / N 拒绝。</summary>
        PendingApproval = 9,
        ApprovalRejected = 10,
        Kicked = 11,
        InvalidPassword = 12,
        SessionClosed = 13,
        ApprovalExpired = 14,
        ApprovalCancelled = 15,
        ApprovalVanished = 16
    }

    public sealed class PumpHello
    {
        public ushort PumpVersion { get; set; } = PumpProtocol.Version;
        public ulong LobbyId { get; set; }
        public ulong SessionNonce { get; set; }
        public ulong ClientNonce { get; set; }
        /// <summary>游戏指纹前 8 字节（对应 16 位十六进制 ShortTag）。</summary>
        public byte[] GameFingerprintTag { get; set; } = new byte[PumpProtocol.GameTagBytes];
        public string ModVersion { get; set; } = string.Empty;
        public byte[] PasswordProof { get; set; } = Array.Empty<byte>();

        public static byte[] TagFromHex(string shortHex16)
        {
            var tag = new byte[PumpProtocol.GameTagBytes];
            if (string.IsNullOrEmpty(shortHex16) || shortHex16.Length < PumpProtocol.GameTagBytes * 2) return tag;
            for (int i = 0; i < tag.Length; i++)
            {
                tag[i] = Convert.ToByte(shortHex16.Substring(i * 2, 2), 16);
            }
            return tag;
        }
    }

    public sealed class PumpWelcome
    {
        public PlayerIdValue PlayerId { get; set; }
        public byte[] PumpToken { get; set; } = new byte[PumpProtocol.TokenBytes];
        public uint HostTick { get; set; }
    }

    public sealed class PumpReject
    {
        public PumpRejectReason Reason { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>轻量玩家编号（与 Core.Rules.PlayerId 同值，避免 Transport 依赖规则层）。</summary>
    public readonly struct PlayerIdValue : IEquatable<PlayerIdValue>
    {
        public byte Value { get; }
        public PlayerIdValue(byte value) => Value = value;
        public bool Equals(PlayerIdValue other) => Value == other.Value;
        public override bool Equals(object obj) => obj is PlayerIdValue other && Equals(other);
        public override int GetHashCode() => Value;
        public override string ToString() => "P" + Value;
        public static bool operator ==(PlayerIdValue a, PlayerIdValue b) => a.Value == b.Value;
        public static bool operator !=(PlayerIdValue a, PlayerIdValue b) => a.Value != b.Value;
    }

    public static class PumpCodec
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        public static byte[] EncodeHello(PumpHello hello)
        {
            var modBytes = Utf8.GetBytes(hello.ModVersion ?? string.Empty);
            if (modBytes.Length > PumpProtocol.MaxModVersionLength) throw new ArgumentException("ModVersion too long");
            var tag = hello.GameFingerprintTag ?? new byte[PumpProtocol.GameTagBytes];
            if (tag.Length != PumpProtocol.GameTagBytes) throw new ArgumentException("GameFingerprintTag must be 8 bytes");
            var w = new NetDataWriter(true, 128);
            w.Put(PumpProtocol.Magic);
            w.Put((byte)PumpMessageType.Hello);
            w.Put(hello.PumpVersion);
            w.Put(hello.LobbyId);
            w.Put(hello.SessionNonce);
            w.Put(hello.ClientNonce);
            w.Put(tag);
            w.Put((byte)modBytes.Length);
            w.Put(modBytes);
            var proof = hello.PasswordProof ?? Array.Empty<byte>();
            if (proof.Length != 0 && proof.Length != RoomPassword.ProofBytes) throw new ArgumentException("invalid password proof length");
            w.Put((byte)proof.Length);
            w.Put(proof);
            return w.CopyData();
        }

        public static bool TryDecodeHello(byte[] data, int offset, int length, out PumpHello hello)
        {
            hello = null;
            try
            {
                var r = new NetDataReader(data, offset, offset + length);
                if (r.AvailableBytes < 41) return false;
                if (r.GetUInt() != PumpProtocol.Magic) return false;
                if (r.GetByte() != (byte)PumpMessageType.Hello) return false;
                var version = r.GetUShort();
                var lobbyId = r.GetULong();
                var sessionNonce = r.GetULong();
                var clientNonce = r.GetULong();
                var tag = new byte[PumpProtocol.GameTagBytes];
                r.GetBytes(tag, PumpProtocol.GameTagBytes);
                int modLen = r.GetByte();
                if (modLen > PumpProtocol.MaxModVersionLength || r.AvailableBytes < modLen) return false;
                var modBytes = new byte[modLen];
                r.GetBytes(modBytes, modLen);
                var mod = Utf8.GetString(modBytes);
                int proofLen = r.GetByte();
                if ((proofLen != 0 && proofLen != RoomPassword.ProofBytes) || r.AvailableBytes != proofLen) return false;
                var proof = new byte[proofLen];
                r.GetBytes(proof, proofLen);
                hello = new PumpHello
                {
                    PumpVersion = version,
                    LobbyId = lobbyId,
                    SessionNonce = sessionNonce,
                    ClientNonce = clientNonce,
                    GameFingerprintTag = tag,
                    ModVersion = mod,
                    PasswordProof = proof
                };
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static byte[] EncodeWelcome(PumpWelcome welcome)
        {
            var token = welcome.PumpToken ?? new byte[PumpProtocol.TokenBytes];
            if (token.Length != PumpProtocol.TokenBytes) throw new ArgumentException("PumpToken must be 16 bytes");
            var w = new NetDataWriter(true, 48);
            w.Put(PumpProtocol.Magic);
            w.Put((byte)PumpMessageType.Welcome);
            w.Put(welcome.PlayerId.Value);
            w.Put(token);
            w.Put(welcome.HostTick);
            return w.CopyData();
        }

        public static bool TryDecodeWelcome(byte[] data, int offset, int length, out PumpWelcome welcome)
        {
            welcome = null;
            try
            {
                var r = new NetDataReader(data, offset, offset + length);
                if (r.AvailableBytes != 26) return false;
                if (r.GetUInt() != PumpProtocol.Magic) return false;
                if (r.GetByte() != (byte)PumpMessageType.Welcome) return false;
                var playerId = r.GetByte();
                var token = new byte[PumpProtocol.TokenBytes];
                r.GetBytes(token, PumpProtocol.TokenBytes);
                var tick = r.GetUInt();
                welcome = new PumpWelcome { PlayerId = new PlayerIdValue(playerId), PumpToken = token, HostTick = tick };
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static byte[] EncodeReject(PumpReject reject)
        {
            var bytes = Utf8.GetBytes(reject.Message ?? string.Empty);
            if (bytes.Length > PumpProtocol.MaxRejectMessageLength)
            {
                int length = PumpProtocol.MaxRejectMessageLength;
                while ((bytes[length] & 0xC0) == 0x80) length--;
                Array.Resize(ref bytes, length);
            }
            var w = new NetDataWriter(true, 32 + bytes.Length);
            w.Put(PumpProtocol.Magic);
            w.Put((byte)PumpMessageType.Reject);
            w.Put((byte)reject.Reason);
            w.Put((ushort)bytes.Length);
            w.Put(bytes);
            return w.CopyData();
        }

        public static bool TryDecodeReject(byte[] data, int offset, int length, out PumpReject reject)
        {
            reject = null;
            try
            {
                var r = new NetDataReader(data, offset, offset + length);
                if (r.AvailableBytes < 8) return false;
                if (r.GetUInt() != PumpProtocol.Magic) return false;
                if (r.GetByte() != (byte)PumpMessageType.Reject) return false;
                var reason = (PumpRejectReason)r.GetByte();
                int msgLen = r.GetUShort();
                if (msgLen > PumpProtocol.MaxRejectMessageLength || r.AvailableBytes != msgLen) return false;
                var bytes = new byte[msgLen];
                if (msgLen > 0) r.GetBytes(bytes, msgLen);
                reject = new PumpReject { Reason = reason, Message = Utf8.GetString(bytes) };
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
