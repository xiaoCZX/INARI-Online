using System;
using System.Security.Cryptography;
using System.Text;

namespace InariOnline.Core.Protocol
{
    /// <summary>房间密码校验值为 SHA256(UTF8(password) + 大厅密码盐) 的前 8 字节。迁移后沿用同一个盐。</summary>
    public static class RoomPassword
    {
        public const int ProofBytes = 8;
        public static byte[] ComputeProof(string password, ulong sessionNonce)
        {
            password = password ?? string.Empty;
            var pw = Encoding.UTF8.GetBytes(password);
            var buf = new byte[pw.Length + 8];
            Buffer.BlockCopy(pw, 0, buf, 0, pw.Length);
            for (int i = 0; i < 8; i++) buf[pw.Length + i] = (byte)(sessionNonce >> (8 * i));
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(buf);
                var proof = new byte[ProofBytes];
                Buffer.BlockCopy(hash, 0, proof, 0, ProofBytes);
                return proof;
            }
        }

        public static string ToHex(byte[] proof)
        {
            if (proof == null) return string.Empty;
            var sb = new StringBuilder(proof.Length * 2);
            for (int i = 0; i < proof.Length; i++) sb.Append(proof[i].ToString("x2"));
            return sb.ToString();
        }

        public static bool ProofEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }
}
