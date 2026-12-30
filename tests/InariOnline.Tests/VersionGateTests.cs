using System.IO;
using InariOnline.Core.GameBuild;
using Xunit;

namespace InariOnline.Tests
{
    public class VersionGateTests
    {
        private static GameBuildFingerprint Make(string suffix = "a") =>
            new GameBuildFingerprint("guid" + suffix, new string('1', 64), new string('2', 64), new string('3', 64));

        [Fact]
        public void Fingerprint_Is_Deterministic_And_Sensitive_To_Every_Component()
        {
            var a = Make("a");
            var a2 = Make("a");
            var b = Make("b");
            Assert.Equal(a.Fingerprint, a2.Fingerprint);
            Assert.NotEqual(a.Fingerprint, b.Fingerprint);
            Assert.Equal(64, a.Fingerprint.Length);
            Assert.Equal(16, a.ShortTag.Length);
            Assert.Equal(64, a.Fingerprint.Length);
        }

        [Fact]
        public void Catalog_Contains_Verified_Playtest_Build()
        {
            var build = GameBuildCatalog.Find("242d918f09f6c2edb9dbd364414520e6f47b925fca79f79db0ae717d906fcba0");
            Assert.NotNull(build);
            Assert.Equal("1a13d9bb45d4432b948d44dee6106dc0", build.BuildGuid);
        }

        [Fact]
        public void Evaluate_Supported_Allows_Online()
        {
            var fp = new GameBuildFingerprint(
                "1a13d9bb45d4432b948d44dee6106dc0",
                "cd4f0c6f3dbb2123b922de27c0e304247c1e89437c519e90112ee6b0c853350f",
                "f19cdab9c19035c854728997d557077695b71521136479ce798f7dadf77f4ab8",
                "e6d9bafb9a41e42fba7b21553db49f8719027af3f0deb23ff86cfc44d60e776d");
            Assert.Equal("242d918f09f6c2edb9dbd364414520e6f47b925fca79f79db0ae717d906fcba0", fp.Fingerprint);

            var result = VersionGate.Evaluate(fp, allowUnverifiedBuild: false);
            Assert.Equal(VersionGateStatus.Supported, result.Status);
            Assert.True(result.OnlineAllowed);
            Assert.NotNull(result.MatchedBuild);
        }

        [Fact]
        public void Evaluate_UnknownBuild_IsBlocked_Unless_DevOverride()
        {
            var fp = Make("z");
            var blocked = VersionGate.Evaluate(fp, allowUnverifiedBuild: false);
            Assert.Equal(VersionGateStatus.UnsupportedGameBuild, blocked.Status);
            Assert.False(blocked.OnlineAllowed);

            var overridden = VersionGate.Evaluate(fp, allowUnverifiedBuild: true);
            Assert.Equal(VersionGateStatus.DevOverride, overridden.Status);
            Assert.True(overridden.OnlineAllowed);
            Assert.Null(overridden.MatchedBuild);
        }

        [Fact]
        public void Evaluate_NullFingerprint_ReportsProbeFailed()
        {
            var result = VersionGate.Evaluate(null, allowUnverifiedBuild: true);
            Assert.Equal(VersionGateStatus.ProbeFailed, result.Status);
            Assert.False(result.OnlineAllowed);
        }

        [Theory]
        [InlineData(true, VersionGateStatus.Supported, true, false)]
        [InlineData(true, VersionGateStatus.Supported, false, true)]
        [InlineData(true, VersionGateStatus.DevOverride, true, false)]
        [InlineData(true, VersionGateStatus.DevOverride, false, true)]
        [InlineData(true, VersionGateStatus.UnsupportedGameBuild, true, true)]
        [InlineData(true, VersionGateStatus.ProbeFailed, true, true)]
        [InlineData(true, null, true, true)]
        [InlineData(false, VersionGateStatus.Supported, true, true)]
        public void OnlineEntry_RequiresEnabledCompatibleBuildAndRequiredPatches(
            bool enabled, VersionGateStatus? status, bool requiredPatchesApplied, bool blocked)
        {
            var version = status.HasValue ? new VersionGateResult(status.Value, Make(), null, "版本检查详情") : null;
            var reason = VersionGate.GetOnlineEntryBlockReason(enabled, version, requiredPatchesApplied);
            Assert.Equal(blocked, !string.IsNullOrWhiteSpace(reason));
        }

        [Fact]
        public void Compatibility_Requires_Exact_Protocol_And_Fingerprint()
        {
            var a = Make("x");
            var b = Make("y");
            const int protocol = VersionGate.ProtocolVersion;
            Assert.Equal(23, protocol);
            Assert.True(VersionGate.AreCompatible(protocol, a.Fingerprint, protocol, a.Fingerprint.ToUpperInvariant()));
            Assert.False(VersionGate.AreCompatible(protocol, a.Fingerprint, 22, a.Fingerprint));
            Assert.False(VersionGate.AreCompatible(protocol, a.Fingerprint, 24, a.Fingerprint));
            Assert.False(VersionGate.AreCompatible(protocol, a.Fingerprint, protocol, b.Fingerprint));
            Assert.False(VersionGate.AreCompatible(protocol, null, protocol, null));
        }

        [Fact]
        public void TryProbe_ComputesFingerprint_FromDataDirectoryLayout()
        {
            var root = Path.Combine(Path.GetTempPath(), "inari-gate-" + System.Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "Managed"));
                Directory.CreateDirectory(Path.Combine(root, "Plugins", "x86_64"));
                File.WriteAllText(Path.Combine(root, "boot.config"), "gfx-threading-mode=6\nbuild-guid=abc123\n");
                File.WriteAllBytes(Path.Combine(root, "Managed", "Inari.Runtime.dll"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(root, "Managed", "Assembly-CSharp.dll"), new byte[] { 4, 5, 6 });
                File.WriteAllBytes(Path.Combine(root, "Plugins", "x86_64", "steam_api64.dll"), new byte[] { 7, 8, 9 });

                Assert.True(GameBuildFingerprint.TryProbe(root, out var fp, out var error), error);
                Assert.Equal("abc123", fp.BuildGuid);
                var expected = GameBuildFingerprint.FromHashes(
                    "abc123",
                    Path.Combine(root, "Managed", "Inari.Runtime.dll"),
                    Path.Combine(root, "Managed", "Assembly-CSharp.dll"),
                    Path.Combine(root, "Plugins", "x86_64", "steam_api64.dll"));
                Assert.Equal(expected.Fingerprint, fp.Fingerprint);

                // 修改任一关键文件哈希即改变指纹
                File.WriteAllBytes(Path.Combine(root, "Managed", "Inari.Runtime.dll"), new byte[] { 9, 9, 9 });
                Assert.True(GameBuildFingerprint.TryProbe(root, out var fp2, out _));
                Assert.NotEqual(fp.Fingerprint, fp2.Fingerprint);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [Fact]
        public void TryProbe_MissingFiles_ReturnsFalseWithReason()
        {
            var root = Path.Combine(Path.GetTempPath(), "inari-gate-missing-" + System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                Assert.False(GameBuildFingerprint.TryProbe(root, out var fp, out var error));
                Assert.Null(fp);
                Assert.Contains("not found", error);
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }
    }
}
