using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using InariOnline.Core.GameBuild;
using InariOnline.Core.Localization;
using InariOnline.Game;
using InariOnline.Game.Patches;
using InariOnline.Transport;
using UnityEngine;

namespace InariOnline.Mod
{
    public sealed class PluginState
    {
        public GameBuildFingerprint Fingerprint;
        public VersionGateResult Gate;
        public PatchReport Patches;
        public string ProbeError;
        internal LocalizedText OnlineEntryBlockMessage { get; set; } = new LocalizedText("gate.checking");
        public string OnlineEntryBlockReason => OnlineEntryAvailable ? null : Localization.Format(OnlineEntryBlockMessage);
        public bool OnlineEntryAvailable => OnlineEntryBlockMessage == null;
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
            Localization.Reload();
            CoopLog.Info = msg => Log.LogInfo(msg);
            CoopLog.Warning = msg => Log.LogWarning(msg);
            CoopLog.Error = msg => Log.LogError(msg);

            Log.LogInfo($"INARI Online {PluginInfo.Version} (protocol {PluginInfo.ProtocolVersion}, Pump {PumpProtocol.Version}) loading | Unity {Application.unityVersion} | dataPath={Application.dataPath}");

            // ---- 游戏版本门禁：M0 已核实为 Mono / Unity 6000.3.9f1 / Steamworks.NET 2025.165.0 ----
            if (GameBuildFingerprint.TryProbe(Application.dataPath, out var fp, out var probeError, out var probeErrorText))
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
                State.Gate = VersionGate.Evaluate(null, Cfg.AllowUnverifiedGameBuild.Value, probeErrorText);
                Log.LogError($"[Gate] 版本探测失败：{probeError}");
            }

            if (State.Gate != null)
            {
                if (State.Gate.OnlineAllowed) Log.LogInfo($"[Gate] {State.Gate.Status}: {State.Gate.Message}");
                else Log.LogWarning($"[Gate] {State.Gate.Status}: {State.Gate.Message}");
            }

            if (Cfg.Enabled.Value && State.Gate.OnlineAllowed)
            {
                _harmony = new Harmony(PluginInfo.Guid);
                State.Patches = PatchRegistry.ApplyAll(_harmony);
                try { GamepadInputGate.Install(_harmony); }
                catch (Exception ex) { Log.LogWarning($"[Input] Could not observe native input locks: {ex.Message}"); }
            }
            State.OnlineEntryBlockMessage = VersionGate.GetOnlineEntryBlockMessage(Cfg.Enabled.Value, State.Gate,
                State.Patches?.AllRequiredApplied == true);
            if (State.OnlineEntryAvailable) Log.LogInfo("[Gate] 联机入口可用，必需补丁已全部应用。");
            else Log.LogWarning("[Gate] 联机入口禁用：" + State.OnlineEntryBlockReason);

            if (Cfg.Enabled.Value)
            {
                gameObject.AddComponent<NetRunner>();
            }
            Log.LogInfo("INARI Online loaded.");
        }

        private void Update()
        {
            if (Cfg.Enabled.Value) Localization.Poll();
        }

        private void OnDestroy()
        {
            OnlineRuntime.Shutdown();
            _harmony?.UnpatchSelf();
            CoopRuntime.ResetSession();
            State = new PluginState();
            Log.LogInfo("INARI Online unloaded.");
        }
    }
}
