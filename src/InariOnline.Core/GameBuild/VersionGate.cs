using System;
using InariOnline.Core.Localization;

namespace InariOnline.Core.GameBuild
{
    public enum VersionGateStatus
    {
        /// <summary>命中白名单，可正常联机。</summary>
        Supported,
        /// <summary>不在白名单；默认禁止联机（单机不受影响）。</summary>
        UnsupportedGameBuild,
        /// <summary>不在白名单，但开发配置允许继续；仍只能与完全相同的指纹联机。</summary>
        DevOverride,
        /// <summary>无法读取/计算指纹（游戏文件损坏或目录不对）。</summary>
        ProbeFailed
    }

    public sealed class VersionGateResult
    {
        public VersionGateStatus Status { get; }
        public GameBuildFingerprint Fingerprint { get; }
        public SupportedGameBuild MatchedBuild { get; }
        public string Message { get; }
        public LocalizedText MessageText { get; }
        public bool OnlineAllowed => Status == VersionGateStatus.Supported || Status == VersionGateStatus.DevOverride;

        public VersionGateResult(VersionGateStatus status, GameBuildFingerprint fingerprint, SupportedGameBuild matchedBuild, string message)
            : this(status, fingerprint, matchedBuild, message, null) { }

        internal VersionGateResult(VersionGateStatus status, GameBuildFingerprint fingerprint, SupportedGameBuild matchedBuild,
            string message, LocalizedText messageText)
        {
            Status = status;
            Fingerprint = fingerprint;
            MatchedBuild = matchedBuild;
            Message = message;
            MessageText = messageText;
        }
    }

    public static class VersionGate
    {
        public const int ProtocolVersion = GameBuildCatalog.ProtocolVersion;

        public static VersionGateResult Evaluate(GameBuildFingerprint fingerprint, bool allowUnverifiedBuild) =>
            Evaluate(fingerprint, allowUnverifiedBuild, null);

        public static VersionGateResult Evaluate(GameBuildFingerprint fingerprint, bool allowUnverifiedBuild, LocalizedText probeError)
        {
            if (fingerprint == null)
            {
                return new VersionGateResult(VersionGateStatus.ProbeFailed, null, null,
                    "无法识别当前游戏版本（缺少文件或读取失败），联机功能已禁用。",
                    probeError ?? new LocalizedText("gate.probe_failed"));
            }

            var matched = GameBuildCatalog.Find(fingerprint.Fingerprint);
            if (matched != null)
            {
                return new VersionGateResult(VersionGateStatus.Supported, fingerprint, matched,
                    $"游戏版本受支持：{matched.Label}（{fingerprint.ShortTag}）",
                    new LocalizedText("gate.supported_build", fingerprint.ShortTag));
            }

            if (allowUnverifiedBuild)
            {
                return new VersionGateResult(VersionGateStatus.DevOverride, fingerprint, null,
                    $"当前游戏构建 {fingerprint.ShortTag} 不在受支持列表，已由开发配置放行；只能与相同构建的玩家联机。",
                    new LocalizedText("gate.dev_override_build", fingerprint.ShortTag));
            }

            return new VersionGateResult(VersionGateStatus.UnsupportedGameBuild, fingerprint, null,
                $"当前游戏构建 {fingerprint.ShortTag} 尚未通过联机适配验证（可能是游戏刚更新）。联机功能已禁用，单机不受影响；请等待模组更新。",
                new LocalizedText("gate.unsupported_build", fingerprint.ShortTag));
        }

        public static string GetOnlineEntryBlockReason(bool enabled, VersionGateResult version, bool allRequiredPatchesApplied)
        {
            GetOnlineEntryBlockMessage(enabled, version, allRequiredPatchesApplied, out var reason);
            return reason;
        }

        public static LocalizedText GetOnlineEntryBlockMessage(bool enabled, VersionGateResult version, bool allRequiredPatchesApplied) =>
            GetOnlineEntryBlockMessage(enabled, version, allRequiredPatchesApplied, out _);

        private static LocalizedText GetOnlineEntryBlockMessage(bool enabled, VersionGateResult version, bool allRequiredPatchesApplied,
            out string reason)
        {
            if (!enabled)
            {
                reason = "联机模组已在配置中关闭。";
                return new LocalizedText("gate.disabled_in_config");
            }
            if (version == null)
            {
                reason = "尚未识别当前游戏版本。";
                return new LocalizedText("gate.checking");
            }
            if (!version.OnlineAllowed)
            {
                reason = string.IsNullOrEmpty(version.Message) ? "当前游戏版本不支持联机。" : version.Message;
                return version.MessageText ?? new LocalizedText("gate.unsupported");
            }
            if (!allRequiredPatchesApplied)
            {
                reason = "必需的联机补丁校验或应用失败，详情请查看 F9 或日志。";
                return new LocalizedText("gate.required_patches_failed");
            }
            reason = null;
            return null;
        }

        /// <summary>两端是否允许进入同一会话：协议版本、游戏指纹都必须完全一致。</summary>
        public static bool AreCompatible(int localProtocolVersion, string localFingerprint, int remoteProtocolVersion, string remoteFingerprint)
        {
            return localProtocolVersion == remoteProtocolVersion
                   && !string.IsNullOrEmpty(localFingerprint)
                   && string.Equals(localFingerprint, remoteFingerprint, StringComparison.OrdinalIgnoreCase);
        }
    }
}
