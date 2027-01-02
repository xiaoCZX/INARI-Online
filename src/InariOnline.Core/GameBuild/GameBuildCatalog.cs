using System;
using System.Collections.Generic;
using System.Linq;

namespace InariOnline.Core.GameBuild
{
    public sealed class SupportedGameBuild
    {
        public string Fingerprint { get; }
        public string BuildGuid { get; }
        public string Label { get; }
        public string Notes { get; }

        public SupportedGameBuild(string fingerprint, string buildGuid, string label, string notes = "")
        {
            Fingerprint = fingerprint;
            BuildGuid = buildGuid;
            Label = label;
            Notes = notes;
        }
    }

    /// <summary>
    /// 经过验证的游戏构建白名单。游戏更新后必须先在这里登记新指纹并完成回归，
    /// 否则联机入口会被版本门禁拦截（单机不受影响）。
    /// </summary>
    public static class GameBuildCatalog
    {
        public const int ProtocolVersion = 27;
        public const string ProductVersion = "0.1.1";
        public const string WireCompatibleVersion = "0.1.0";
        public const string ModVersion = WireCompatibleVersion;

        public static bool IsWireCompatibleVersion(string version) =>
            string.Equals(version, WireCompatibleVersion, StringComparison.Ordinal);

        public static readonly IReadOnlyList<SupportedGameBuild> Supported = new[]
        {
            new SupportedGameBuild(
                fingerprint: "242d918f09f6c2edb9dbd364414520e6f47b925fca79f79db0ae717d906fcba0",
                buildGuid: "1a13d9bb45d4432b948d44dee6106dc0",
                label: "Playtest 2026-12-27 文件构建（Unity 6000.3.9f1）",
                notes: "Inari.Runtime.dll cd4f0c6f3dbb… / Assembly-CSharp.dll f19cdab9c190… / steam_api64.dll e6d9bafb9a41…")
        };

        public static SupportedGameBuild Find(string fingerprint)
        {
            if (string.IsNullOrEmpty(fingerprint)) return null;
            return Supported.FirstOrDefault(b => string.Equals(b.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase));
        }
    }
}
