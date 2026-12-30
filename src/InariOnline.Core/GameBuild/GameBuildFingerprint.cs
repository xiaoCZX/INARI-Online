using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using InariOnline.Core.Localization;

namespace InariOnline.Core.GameBuild
{
    /// <summary>
    /// 游戏构建指纹：由 boot.config 的 build-guid 与三个关键二进制的 SHA-256 合成。
    /// 任何一项变化都会改变指纹，用于版本门禁与联机兼容性判断。
    /// </summary>
    public sealed class GameBuildFingerprint : IEquatable<GameBuildFingerprint>
    {
        public string BuildGuid { get; }
        public string RuntimeSha256 { get; }
        public string CSharpSha256 { get; }
        public string SteamApiSha256 { get; }
        public string Fingerprint { get; }
        /// <summary>写入 Steam 大厅 io_game 的短标识（前 16 位十六进制）。</summary>
        public string ShortTag => Fingerprint.Substring(0, 16);

        public GameBuildFingerprint(string buildGuid, string runtimeSha256, string csharpSha256, string steamApiSha256)
        {
            BuildGuid = Normalize(buildGuid);
            RuntimeSha256 = Normalize(runtimeSha256);
            CSharpSha256 = Normalize(csharpSha256);
            SteamApiSha256 = Normalize(steamApiSha256);
            Fingerprint = ComputeFingerprint(BuildGuid, RuntimeSha256, CSharpSha256, SteamApiSha256);
        }

        public static string ComputeFingerprint(string buildGuid, string runtimeSha256, string csharpSha256, string steamApiSha256)
        {
            var material = $"{Normalize(buildGuid)}|{Normalize(runtimeSha256)}|{Normalize(csharpSha256)}|{Normalize(steamApiSha256)}";
            return Sha256Hex(Encoding.UTF8.GetBytes(material));
        }

        public static GameBuildFingerprint FromHashes(string buildGuid, string runtimeFile, string csharpFile, string steamApiFile)
        {
            return new GameBuildFingerprint(buildGuid, Sha256HexFile(runtimeFile), Sha256HexFile(csharpFile), Sha256HexFile(steamApiFile));
        }

        /// <summary>
        /// 从游戏的 Inari_Data 目录探测构建指纹。缺文件时返回 false 并给出原因。
        /// </summary>
        public static bool TryProbe(string dataDir, out GameBuildFingerprint fingerprint, out string error) =>
            TryProbe(dataDir, out fingerprint, out error, out _);

        public static bool TryProbe(string dataDir, out GameBuildFingerprint fingerprint, out string error, out LocalizedText errorText)
        {
            fingerprint = null;
            error = null;
            errorText = null;
            if (string.IsNullOrEmpty(dataDir) || !Directory.Exists(dataDir))
            {
                error = $"dataDir not found: {dataDir}";
                errorText = new LocalizedText("gate.probe_data_dir_missing");
                return false;
            }

            try
            {
                var bootConfig = Path.Combine(dataDir, "boot.config");
                var buildGuid = ReadBuildGuid(bootConfig) ?? "unknown";
                var runtime = Path.Combine(dataDir, "Managed", "Inari.Runtime.dll");
                var csharp = Path.Combine(dataDir, "Managed", "Assembly-CSharp.dll");
                var steamApi = Path.Combine(dataDir, "Plugins", "x86_64", "steam_api64.dll");
                foreach (var p in new[] { runtime, csharp, steamApi })
                {
                    if (!File.Exists(p))
                    {
                        error = $"required game file not found: {p}";
                        errorText = new LocalizedText("gate.probe_file_missing", Path.GetFileName(p));
                        return false;
                    }
                }

                fingerprint = FromHashes(buildGuid, runtime, csharp, steamApi);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                errorText = new LocalizedText("gate.probe_read_failed");
                return false;
            }
        }

        public static string ReadBuildGuid(string bootConfigPath)
        {
            if (!File.Exists(bootConfigPath)) return null;
            foreach (var line in File.ReadLines(bootConfigPath))
            {
                var trimmed = line.Trim();
                const string prefix = "build-guid=";
                if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return trimmed.Substring(prefix.Length).Trim();
                }
            }
            return null;
        }

        public static string Sha256HexFile(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(path))
            {
                return ToHex(sha.ComputeHash(stream));
            }
        }

        public static string Sha256Hex(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                return ToHex(sha.ComputeHash(data));
            }
        }

        private static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        private static string Normalize(string value) => (value ?? string.Empty).Trim().ToLowerInvariant();

        public bool Equals(GameBuildFingerprint other) =>
            other != null && string.Equals(Fingerprint, other.Fingerprint, StringComparison.Ordinal);

        public override bool Equals(object obj) => Equals(obj as GameBuildFingerprint);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Fingerprint);
        public override string ToString() => $"{ShortTag} (guid={BuildGuid}, runtime={RuntimeSha256.Substring(0, Math.Min(12, RuntimeSha256.Length))}…)";
    }
}
