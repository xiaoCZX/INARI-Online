using System;
using Steamworks;

namespace InariOnline.Steam
{
    /// <summary>Steam 基础服务：不负责初始化/关停（由游戏自身 SteamService 持有），只附着使用。</summary>
    public static class SteamGateway
    {
        public static Action<string> LogSink;
        private static bool _relayInitRequested;
        private static int _lastTick = Environment.TickCount;
        private static string _lastDropMessage;
        public static int AppId => (int)SteamUtils.GetAppID().m_AppId;

        public static void Log(string message) => LogSink?.Invoke(message);

        /// <summary>由 Mod 每帧调用一次（与游戏自身 RunCallbacks 重复调用是安全的）。</summary>
        public static void Pump()
        {
            try
            {
                if (SteamAPI.IsSteamRunning()) SteamAPI.RunCallbacks();
            }
            catch (Exception ex)
            {
                LogThrottled("pump", $"[Steam] RunCallbacks 异常：{ex.GetType().Name}: {ex.Message}");
            }
        }

        public static bool IsReady()
        {
            try
            {
                if (!SteamAPI.IsSteamRunning()) return false;
                var id = SteamUser.GetSteamID();
                return id.IsValid();
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>是否已登录并连接到 Steam 服务器（离线模式下为 false；创建/加入大厅前检查）。</summary>
        public static bool IsLoggedOn()
        {
            try { return SteamAPI.IsSteamRunning() && SteamUser.BLoggedOn(); }
            catch (Exception) { return false; }
        }

        public static ulong LocalSteamId => SteamUser.GetSteamID().m_SteamID;

        public static string LocalPersonaName
        {
            get
            {
                try { return SteamFriends.GetPersonaName(); } catch { return "?"; }
            }
        }

        public static string GetPersonaName(ulong steamId)
        {
            try
            {
                if (steamId == 0) return null;
                if (steamId == LocalSteamId) return LocalPersonaName;
                string name = SteamFriends.GetFriendPersonaName(new CSteamID(steamId));
                if (!string.IsNullOrEmpty(name) && name != "[unknown]") return name;
            }
            catch (Exception) { }
            return null;
        }

        public static bool IsOverlayEnabled
        {
            get
            {
                try { return SteamUtils.IsOverlayEnabled(); } catch { return false; }
            }
        }

        /// <summary>请求初始化中继网络访问（幂等）。返回是否已可用及可读状态。</summary>
        public static bool RequestRelayAccess(out string statusText)
        {
            statusText = "not started";
            try
            {
                if (!_relayInitRequested)
                {
                    SteamNetworkingUtils.InitRelayNetworkAccess();
                    _relayInitRequested = true;
                }
                var s = SteamNetworkingUtils.GetRelayNetworkStatus(out var details);
                _ = s;
                var avail = details.m_eAvail;
                statusText = $"{avail} (net={details.m_eAvailNetworkConfig}, relay={details.m_eAvailAnyRelay})";
                return avail == ESteamNetworkingAvailability.k_ESteamNetworkingAvailability_Current;
            }
            catch (Exception ex)
            {
                statusText = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        public static void LogThrottled(string key, string message)
        {
            int now = Environment.TickCount;
            if (key == _lastDropMessage && unchecked(now - _lastTick) < 1000) return;
            _lastDropMessage = key;
            _lastTick = now;
            Log(message);
        }
    }
}
