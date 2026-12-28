using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using InariOnline.Core.GameBuild;
using InariOnline.Game;
using InariOnline.Game.Patches;
using UnityEngine;

namespace InariOnline.Mod
{
    public sealed class PluginState
    {
        public GameBuildFingerprint Fingerprint;
        public VersionGateResult Gate;
        public PatchReport Patches;
        public string ProbeError;
        /// <summary>联机入口是否可用：版本门禁通过 + 必需补丁全部应用 + 模组启用。后续还会叠加 Steam/大厅就绪状态。</summary>
        public bool OnlineEntryAvailable;
    }

    [BepInPlugin(PluginInfo.Guid, PluginInfo.Name, PluginInfo.Version)]
    [BepInProcess("Inari.exe")]
    public sealed class InariOnlinePlugin : BaseUnityPlugin
    {
        internal static InariOnlinePlugin Instance;
        internal static ManualLogSource Log;
        internal static OnlineConfig Cfg;
        internal static PluginState State = new PluginState();
        private Harmony _harmony;

        private void Awake()
        {
            Instance = this;
            Log = Logger;
            Cfg = new OnlineConfig(Config);
            CoopLog.Info = msg => Log.LogInfo(msg);
            CoopLog.Warning = msg => Log.LogWarning(msg);
            CoopLog.Error = msg => Log.LogError(msg);

            Log.LogInfo($"INARI Online {PluginInfo.Version} (protocol {PluginInfo.ProtocolVersion}) loading | Unity {Application.unityVersion} | dataPath={Application.dataPath}");

            _harmony = new Harmony(PluginInfo.Guid);
            State.Patches = PatchRegistry.ApplyAll(_harmony);

            // ---- 游戏版本门禁：M0 已核实为 Mono / Unity 6000.3.9f1 / Steamworks.NET 2025.165.0 ----
            if (GameBuildFingerprint.TryProbe(Application.dataPath, out var fp, out var probeError))
            {
                State.Fingerprint = fp;
                State.Gate = VersionGate.Evaluate(fp, Cfg.AllowUnverifiedGameBuild.Value);
                Log.LogInfo($"[Gate] fingerprint={fp.Fingerprint} short={fp.ShortTag} guid={fp.BuildGuid}");
                Log.LogInfo($"[Gate] runtime={fp.RuntimeSha256}");
                Log.LogInfo($"[Gate] csharp={fp.CSharpSha256}");
                Log.LogInfo($"[Gate] steam_api={fp.SteamApiSha256}");
            }
            else
            {
                State.ProbeError = probeError;
                State.Gate = VersionGate.Evaluate(null, Cfg.AllowUnverifiedGameBuild.Value);
                Log.LogError($"[Gate] 版本探测失败：{probeError}");
            }

            if (State.Gate != null)
            {
                if (State.Gate.OnlineAllowed) Log.LogInfo($"[Gate] {State.Gate.Status}: {State.Gate.Message}");
                else Log.LogWarning($"[Gate] {State.Gate.Status}: {State.Gate.Message}");
            }

            State.OnlineEntryAvailable = Cfg.Enabled.Value && State.Gate != null && State.Gate.OnlineAllowed && State.Patches.AllRequiredApplied;
            Log.LogInfo($"[Gate] onlineEntryAvailable={State.OnlineEntryAvailable} (enabled={Cfg.Enabled.Value}, gate={State.Gate?.Status}, patches={State.Patches.AppliedCount}/{State.Patches.Entries.Count})");

            if (Cfg.Enabled.Value)
            {
                gameObject.AddComponent<NetRunner>();
            }
            Log.LogInfo("INARI Online loaded.");
        }

        private void OnDestroy()
        {
            OnlineRuntime.Shutdown();
            _harmony?.UnpatchSelf();
            CoopRuntime.ResetSession();
            Log.LogInfo("INARI Online unloaded.");
        }
    }
}
