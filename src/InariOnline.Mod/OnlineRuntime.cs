using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Tasks;
using BepInEx.Logging;
using InariOnline.Core.GameBuild;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using InariOnline.Game;
using InariOnline.Game.Coop;
using InariOnline.Steam;
using InariOnline.Transport;
using LiteNetLib;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace InariOnline.Mod
{
    /// <summary>
    /// 联机运行时（M2 大厅 + M3 回环隧道的最小闭环）：
    /// 房主创建大厅 → 创建 SNS 监听与 HostPump/LiteNetLib；客人搜索/加入大厅 → SNS ConnectP2P → ClientPump 握手 → LiteNetLib 连接。
    /// 全部在主线程 Update 中轮询，不阻塞游戏。
    /// 目前只建立“可用的 P2P 隧道”，游戏世界同步（M4+）尚未接入。
    /// </summary>
    public static class OnlineRuntime
    {
        private sealed class LobbyValidator : IPumpHandshakeValidator
        {
            private readonly SteamLobbyService _lobby;
            private readonly LobbyAdmission _admission;

            public LobbyValidator(SteamLobbyService lobby, LobbyAdmission admission)
            {
                _lobby = lobby;
                _admission = admission;
            }

            public PumpValidationResult Validate(PumpHandshakeRequest req)
            {
                if (_lobby.Role != LobbyRole.Host || req.Hello.LobbyId != _lobby.CurrentLobbyId || req.Hello.SessionNonce != _lobby.SessionNonce)
                    return PumpValidationResult.Reject(PumpRejectReason.StaleSession, "lobby generation mismatch");
                if (!string.Equals(req.Hello.ModVersion, GameBuildCatalog.ModVersion, StringComparison.Ordinal))
                    return PumpValidationResult.Reject(PumpRejectReason.VersionMismatch, "mod version mismatch");
                var fp = InariOnlinePlugin.State.Fingerprint;
                if (fp == null || !req.Hello.GameFingerprintTag.AsSpan().SequenceEqual(PumpHello.TagFromHex(fp.ShortTag)))
                    return PumpValidationResult.Reject(PumpRejectReason.GameBuildMismatch, "game build mismatch");
                if (req.RemoteSteamId == _lobby.HostSteamId || !_lobby.IsMember(req.RemoteSteamId))
                    return PumpValidationResult.Reject(PumpRejectReason.NotMember, "not a guest in this lobby");
                ulong owner = _lobby.GetCurrentOwnerSteamId();
                if (_admission.Paused || (owner != 0 && owner != _lobby.HostSteamId))
                    return PumpValidationResult.Reject(PumpRejectReason.GameInProgress, "host handoff in progress");
                if (!_admission.PasswordMatches(req.Hello.PasswordProof))
                    return PumpValidationResult.Reject(PumpRejectReason.InvalidPassword, "room password required");
                var approval = _admission.GetApproval(req.RemoteSteamId, req.Hello.ClientNonce);
                if (approval != JoinApprovalState.Approved || !_admission.CanUseApproval(req.RemoteSteamId, req.Hello.ClientNonce))
                {
                    var reason = approval switch
                    {
                        JoinApprovalState.Pending => PumpRejectReason.PendingApproval,
                        JoinApprovalState.Rejected => PumpRejectReason.ApprovalRejected,
                        JoinApprovalState.Cancelled => PumpRejectReason.ApprovalCancelled,
                        JoinApprovalState.Vanished => PumpRejectReason.ApprovalVanished,
                        _ => PumpRejectReason.ApprovalExpired
                    };
                    return PumpValidationResult.Reject(reason, reason.ToString());
                }
                return req.FreePlayerId.Value != 0 ? PumpValidationResult.Accept(req.FreePlayerId) :
                    PumpValidationResult.Reject(PumpRejectReason.LobbyFull, "room is full");
            }
        }

        internal static JoinApproval PendingJoinRequest => Role == LobbyRole.Host && _admission?.Paused == false ? _admission.EarliestPending() : null;

        internal static void RespondJoinRequestFromUi(JoinApproval request, bool accept)
        {
            if (request == null || Role != LobbyRole.Host) return;
            if (_admission?.Respond(request.SteamId, request.Id, accept) != true)
            {
                Status = "加入申请已失效";
                return;
            }
            string name = SteamGateway.GetPersonaName(request.SteamId);
            Status = accept ? $"已同意 {name} 的加入申请，等待连接" : $"已拒绝 {name} 的加入申请";
            HostBroadcastSystemChat(Status);
        }

        public static bool Attached { get; private set; }
        public static bool OnlineEntryReady => InariOnlinePlugin.State.OnlineEntryAvailable && Attached && Lobby != null;
        public static bool RelayReady { get; private set; }
        public static string RelayStatus { get; private set; } = "未初始化";
        private static string _status = "Steam 连接中…";
        public static string Status
        {
            get => InariOnlinePlugin.State.OnlineEntryBlockReason ?? _status;
            private set => _status = value;
        }
        public static string TunnelInfo { get; private set; } = string.Empty;
        public static bool TunnelReady { get; private set; }
        public static bool HostListening => _snsListener != null && _snsListener.IsListening;
        public static bool HostInGame => _hostSession != null && _hostSession.State == SessionState.InGame;
        public static bool HostInLoading => _hostSession != null && _hostSession.State == SessionState.Loading;
        public static bool ClientInGame => _clientSession != null && _clientSession.State == SessionState.InGame;
        public static bool ClientInLobby => _clientSession != null && _clientSession.State == SessionState.Lobby;
        public static int HostPeerCount => _hostSession?.JoinedPlayerCount ?? 0;
        public static bool Busy { get; private set; }
        public static List<LobbySummary> SearchResults { get; private set; } = new List<LobbySummary>();
        public static LobbyRole Role => Lobby != null ? Lobby.Role : LobbyRole.None;
        public static SteamLobbyService Lobby { get; private set; }

        private static SteamSnsListener _snsListener;
        private static LobbyAdmission _admission;
        private static HostPump _hostPump;
        private static LiteNetTransport _hostTransport;

        private static SteamSnsListener _clientSnsListener;
        private static SteamSnsLink _clientLink;
        private static ClientPump _clientPump;
        private static LiteNetTransport _clientTransport;

        private static HostPacketAdapter _hostAdapter;
        private static HostSession _hostSession;
        private static CoopHostGame _hostGame;
        private static bool _hostWasInGameMode;
        private static bool _hostBeginLoadPending;
        private static ClientPacketAdapter _clientAdapter;
        private static ClientSession _clientSession;
        private static CoopClientGame _clientGame;

        // ---- BOSS 战召集 / 前往 BOSS 战 ----
        private static readonly GatherRuleEngine _gather = new GatherRuleEngine();
        private static readonly Dictionary<byte, byte> _lastGatherStateSent = new Dictionary<byte, byte>();
        private static readonly Dictionary<byte, CatchUpStateMsg> _lastCatchUpStateSent = new Dictionary<byte, CatchUpStateMsg>();
        private static ulong _kickedLobbyId;
        private static string _pendingRemoteCutsceneKey;
        private static float _pendingRemoteCutsceneUntil;
        private static HostMigratingMsg _hostHandoffNotice;
        private static string _pendingHostGoneReason;
        private static readonly Dictionary<byte, bool> _guestDead = new Dictionary<byte, bool>();
        private static readonly Dictionary<byte, bool> _guestPresent = new Dictionary<byte, bool>();
        private static readonly Dictionary<byte, float> _guestAvatarAt = new Dictionary<byte, float>();
        private static bool _teamWipeTriggered;
        private sealed class CutsceneGate
        {
            public readonly HashSet<byte> Expected = new HashSet<byte>();
            public readonly HashSet<byte> Triggered = new HashSet<byte>();
            public float Deadline;
        }
        private static readonly Dictionary<string, CutsceneGate> _cutsceneGates = new Dictionary<string, CutsceneGate>();
        private static readonly HashSet<string> _cutscenePlayedKeys = new HashSet<string>();
        private static bool _migrationWaiting;
        private static float _migrationDeadline;
        private static float _migrationReconnectDeadline;
        private static float _nextGuestHandoffPoll;
        private static LobbyHandoff _outgoingHandoff;
        private static float _handoffDeadline, _handoffRetryAt;
        private static bool _transferRequested, _handoffAborting;
        private static string _handoffLeaveStatus;
        private static LobbyHandoff _guestHandoff;
        private static bool _guestHandoffFailed;
        private static LobbyHandoff _hostAwaitingOldLeave;
        private static bool _migratedHostAwaitingTitle;
        private static byte[] _localRuleSettings;
        private static ulong _joinedHostNonce, _joinAttemptId;
        private static float _nextLobbyMetaMaintain;
        private static readonly Dictionary<byte, bool> _guestBossFight = new Dictionary<byte, bool>(); // 客人本机上报的“在 BOSS 战中”状态
        private static readonly Dictionary<byte, string> _guestSceneNames = new Dictionary<byte, string>(); // 客人本机上报的当前关卡场景名

        private sealed class PendingLocalTeleport
        {
            public bool Active;
            public string Scene = string.Empty;
            public float X, Y;
            public float Deadline;
            public float ReadyAt;
            public bool MoveRequested;
            public bool IsInvite;
            public byte InviteId;
            public bool GoToBoss;
            public bool IsCatchUp;
            public bool Forced;
            public string RoleTag = string.Empty;
            public float RetryUntil;
        }
        private static readonly PendingLocalTeleport _pendingHostTp = new PendingLocalTeleport();
        private static readonly PendingLocalTeleport _pendingGuestTp = new PendingLocalTeleport();
        // ---- 追赶传送 ----
        private static RespawnRuleEngine _catchUpEngine;
        private static float _nextCatchUpPoll;
        private static int _latestRespawnIndex;
        private static string _latestRespawnScene = string.Empty;
        private static float _latestRespawnX, _latestRespawnY;
        public static bool CatchUpCanUse { get; private set; }
        public static int CatchUpRemainingUses { get; private set; }
        public static int CatchUpGap { get; private set; }
        public static bool CatchUpForceActive { get; private set; }
        public static float CatchUpForceRemaining { get; private set; }
        public static int CatchUpSelfIndex { get; private set; }
        public static int CatchUpActiveIndex { get; private set; }
        private static readonly List<PlayerId> _hostBossScratch = new List<PlayerId>(4);
        private static int _lastBossFightCount = -1;
        private static readonly List<byte> _joinedScratch = new List<byte>();
        private static float _nextBossScan;
        private static bool _hostSelfInBoss;
        private static float _gatherNoticeUntil;
        private static float _guestAutoLeaveAt;
        private static string _guestAutoLeaveStatus = "房主已退出，已离开房间";
        private static bool? _guestPresenceInGame;
        private static readonly HashSet<byte> _hostStorySyncedPeers = new HashSet<byte>(); // 本轮已向哪些客人发送过剧情同步（同一轮重发基线不重复发送）
        private static float _nextAvatarSendAt;
        private static ushort _avatarSeq;
        private static int _clientConnectAttempts;
        private const int MaxClientConnectAttempts = 6;
        private static float _clientRetryAt;
        private static bool _clientRetryScheduled;
        private static int _hostLostChecks;
        // ---- 房间公开/密码/踢人 ----
        private static bool _roomIsPublic;
        private static string _roomPassword = string.Empty;
        private static float _joinApprovalRetryAt;
        private static bool _joinApprovalWaiting;
        private static float _joinApprovalStartedAt;
        public static Action<ulong, string> JoinPasswordPrompt;
        public static bool RoomIsPublic => _roomIsPublic;
        /// <summary>本机是否被该大厅的房主踢出过（在加入前直接拦截，避免反复加入大厅再被隧道握手拒绝）。</summary>
        public static bool IsKickedFromLobby(ulong lobbyId) => _kickedLobbyId != 0 && lobbyId == _kickedLobbyId;
        public static bool RoomPasswordSet => !string.IsNullOrEmpty(_roomPassword) || (Role == LobbyRole.Host && Lobby != null && Lobby.HasPassword);
        public static bool SelfInBossFight { get; private set; }
        public static bool BossFightActive { get; private set; }
        public static bool CanGoToBoss { get; private set; }
        public static GatherInviteMsg PendingInvite { get; private set; }
        public static float PendingInviteDeadline { get; private set; }
        public static string GatherNotice { get; private set; } = string.Empty;
        public static float GatherNoticeUntil => _gatherNoticeUntil;
        public static float ActiveGatherRemaining => _gather.ActiveInvite != null ? _gather.ActiveInvite.Remaining(Time.unscaledTime) : 0f;
        public static byte ActiveGatherSummoner => _gather.ActiveInvite != null ? _gather.ActiveInvite.Summoner.Value : (byte)255;
        // ---- 留言板 / 头顶气泡 / 信号 ----
        private static readonly ChatLog _chat = new ChatLog();
        private static readonly string[] _bubbleText = new string[4];
        private static readonly float[] _bubbleUntil = new float[4];
        public static byte LocalPlayerIdValue => Role == LobbyRole.Host ? (byte)0 : (_clientSession != null ? _clientSession.LocalPlayerId : (byte)255);

        /// <summary>语音是否允许收发：联机会话进行中（InGame/Loading）。大厅/单机/关闭时不触碰麦克风。</summary>
        public static bool VoiceAllowed =>
            Role == LobbyRole.Host ? (_hostSession != null && (_hostSession.State == SessionState.InGame || _hostSession.State == SessionState.Loading)) :
            Role == LobbyRole.Guest ? (_clientSession != null && (_clientSession.State == SessionState.InGame || _clientSession.State == SessionState.Loading)) : false;

        /// <summary>语音偏好用 SteamID 持久化。未知身份的偏好随当前语音流清除。</summary>
        public static string ResolveVoiceSenderKey(byte playerId) => VoicePeerInfo.PersistentPreferenceKey(ResolveVoiceSenderSteamId(playerId));

        private static ulong ResolveVoiceSenderSteamId(byte playerId)
        {
            if (Role == LobbyRole.None) return 0;
            if (playerId == LocalPlayerIdValue) return SteamGateway.LocalSteamId;
            if (Role == LobbyRole.Guest && playerId == 0) return Lobby?.HostSteamId ?? 0;
            if (VoiceEngine.HasPeer(playerId)) return VoiceEngine.GetPeerSteamId(playerId);
            return Role == LobbyRole.Host ? HostVoiceSteamId(playerId) : 0;
        }

        private static ulong HostVoiceSteamId(byte playerId) => playerId == 0 ? Lobby?.HostSteamId ?? 0 :
            _hostPump != null && _hostPump.TryGetSteamIdByPlayerId(playerId, out var steamId) ? steamId : 0;

        public static string GetVoicePeerDisplayName(byte playerId)
        {
            ulong steamId = ResolveVoiceSenderSteamId(playerId);
            string name = steamId != 0 ? SteamGateway.GetPersonaName(steamId) : null;
            return string.IsNullOrEmpty(name) ? $"玩家 {playerId}" : name;
        }

        /// <summary>语音设置页列出已确认的会话成员。</summary>
        public static void GetVoicePeerCandidates(List<byte> dst)
        {
            if (dst == null) return;
            dst.Clear();
            if (Role == LobbyRole.None) return;
            byte local = LocalPlayerIdValue;
            if (Role == LobbyRole.Host && _hostSession != null)
            {
                _hostSession.GetJoinedPlayerIds(dst);
            }
            else if (Role == LobbyRole.Guest)
            {
                dst.Add(0);
                for (byte id = 1; id < ProtocolConstants.MaxPlayers; id++)
                    if (VoiceEngine.HasPeer(id)) dst.Add(id);
            }
            dst.Remove(local);
        }
        private static readonly List<byte> _voiceJoinedScratch = new List<byte>(4);

        private static SessionRules CurrentRoomRules => _hostSession?.Rules ?? (TunnelReady ? _clientSession?.Rules : null);
        internal static SessionRules DisplayRoomRules => CurrentRoomRules ?? BuildRules();
        public static bool RoomCoopCutscene => CutsceneSync.Available && CurrentRoomRules?.CoopCutsceneAllPlayers == true;

        private static float _nextRelayPoll;
        private static float _clientTunnelStartedAt;
        private static bool _clientTunnelTimedOut;
        private static float _nextOwnerCheck;
        private static bool _wasRelayReady;

        public sealed class FriendEntry
        {
            public ulong SteamId;
            public string Name;
            public string Status;
            public bool PlayingThisGame;
            public bool OnlineLike;
        }

        public static string LastInviteMessage { get; private set; } = string.Empty;
        private static ulong? _pendingLaunchLobbyId;

        private static Callback<PersonaStateChange_t> _personaCallback;
        private static int _personaChanges;

        private static void OnPersonaStateChanged(PersonaStateChange_t data)
        {
            _personaChanges++;
        }

        /// <summary>
        /// Steam 好友列表（供无覆盖层时的 UI 内邀请；正在玩本游戏/在线的好友排前面）。
        /// 注意：Steam 的本地好友状态缓存可能是空的（游戏本身不请求好友信息），直接读 GetFriendPersonaState 会把在线好友误报为离线；
        /// 这里先对每个好友调用 RequestUserInformation/RequestFriendRichPresence，状态未返回前显示“获取状态中…”，并由 PersonaStateChange 回调刷新。
        /// </summary>
        public static List<FriendEntry> GetFriendsForInvite()
        {
            var list = new List<FriendEntry>();
            if (!OnlineEntryReady) return list;
            try
            {
                int count = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
                for (int i = 0; i < count; i++)
                {
                    var id = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
                    if (!id.IsValid()) continue;
                    bool infoAvailable = true;
                    try { infoAvailable = SteamFriends.RequestUserInformation(id, false); } catch (Exception) { }
                    try { SteamFriends.RequestFriendRichPresence(id); } catch (Exception) { }
                    string name = SteamFriends.GetFriendPersonaName(id);
                    var state = SteamFriends.GetFriendPersonaState(id);
                    bool playing = false;
                    if (SteamFriends.GetFriendGamePlayed(id, out var info))
                    {
                        uint app = info.m_gameID.AppID().m_AppId;
                        playing = app == 5573140u || app == 3910680u;
                    }
                    string status;
                    bool onlineLike;
                    if (playing) { status = "正在玩 INARI"; onlineLike = true; }
                    else if (!infoAvailable && (state == EPersonaState.k_EPersonaStateOffline || state == EPersonaState.k_EPersonaStateInvisible))
                    {
                        status = "获取状态中…"; onlineLike = true; // 状态尚未从 Steam 返回，不误报离线
                    }
                    else
                    {
                        switch (state)
                        {
                            case EPersonaState.k_EPersonaStateOnline: status = "在线"; onlineLike = true; break;
                            case EPersonaState.k_EPersonaStateLookingToPlay: status = "在线（想玩游戏）"; onlineLike = true; break;
                            case EPersonaState.k_EPersonaStateLookingToTrade: status = "在线（交易中）"; onlineLike = true; break;
                            case EPersonaState.k_EPersonaStateBusy: status = "忙碌"; onlineLike = true; break;
                            case EPersonaState.k_EPersonaStateAway: status = "离开"; onlineLike = true; break;
                            case EPersonaState.k_EPersonaStateSnooze: status = "打盹"; onlineLike = true; break;
                            default: status = "离线"; onlineLike = false; break;
                        }
                    }
                    list.Add(new FriendEntry { SteamId = id.m_SteamID, Name = string.IsNullOrEmpty(name) ? id.m_SteamID.ToString() : name, Status = status, PlayingThisGame = playing, OnlineLike = onlineLike });
                }
                list.Sort((a, b) =>
                {
                    int c = b.PlayingThisGame.CompareTo(a.PlayingThisGame);
                    if (c != 0) return c;
                    c = b.OnlineLike.CompareTo(a.OnlineLike);
                    if (c != 0) return c;
                    return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                });
            }
            catch (Exception ex)
            {
                InariOnlinePlugin.Log.LogWarning("[Online] 读取好友列表失败：" + ex.Message);
            }
            return list;
        }

        /// <summary>不依赖 Steam 覆盖层：通过 InviteUserToGame 发送带 "+connect_lobby" 的邀请，对方在 Steam 中接受后游戏会收到回调或带参数启动。</summary>
        public static bool InviteFriend(ulong steamId)
        {
            if (!OnlineEntryReady || Lobby.Role != LobbyRole.Host || Lobby.CurrentLobbyId == 0)
            {
                LastInviteMessage = "请先创建房间";
                return false;
            }
            try
            {
                string connect = "+connect_lobby " + Lobby.CurrentLobbyId.ToString(CultureInfo.InvariantCulture);
                bool ok = SteamFriends.InviteUserToGame(new CSteamID(steamId), connect);
                string name = SteamFriends.GetFriendPersonaName(new CSteamID(steamId));
                LastInviteMessage = ok ? $"已向 {name} 发送邀请，等待对方接受…" : $"邀请发送失败（{name} 可能离线）";
                InariOnlinePlugin.Log.LogInfo($"[Lobby] Steam 好友邀请发送结果 ok={ok}");
                return ok;
            }
            catch (Exception ex)
            {
                LastInviteMessage = "邀请发送失败：" + ex.Message;
                InariOnlinePlugin.Log.LogWarning("[Lobby] InviteUserToGame 异常：" + ex.Message);
                return false;
            }
        }

        private static void ParseLaunchArgsOnce()
        {
            try
            {
                var args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (string.Equals(args[i], "+connect_lobby", StringComparison.OrdinalIgnoreCase) &&
                        ulong.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var lobbyId) && lobbyId != 0)
                    {
                        _pendingLaunchLobbyId = lobbyId;
                        InariOnlinePlugin.Log.LogInfo("[Online] 启动参数携带 Steam 大厅邀请");
                        break;
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        private static uint BuildHashFromTag(string shortTag)
        {
            try { return uint.Parse(shortTag.Substring(0, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture); }
            catch (Exception) { return 0; }
        }

        private static SessionRules BuildRules()
        {
            var cfg = InariOnlinePlugin.Cfg;
            int capacity = Lobby?.Role == LobbyRole.Host ? Lobby.MaxPlayers : LobbyPublication.NormalizeCapacity(cfg.MaxPlayers.Value);
            return SessionRules.FromOptions(capacity, cfg.DeathMode.Value, cfg.BuildPenaltyOptions(),
                cfg.BuildCatchUpOptions(), cfg.BuildBalanceOptions(), CutsceneSync.Available && cfg.CoopCutsceneAllPlayers.Value);
        }

        public static bool IsMainMenuSceneLoaded()
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null || gm.GameSettingManager == null || gm.GameSettingManager.MainMenuScene == null) return false;
                string menuScene = gm.GameSettingManager.MainMenuScene.SceneReference.Name;
                if (string.IsNullOrEmpty(menuScene)) return false;
                var sc = SceneManager.GetSceneByName(menuScene);
                return sc.IsValid() && sc.isLoaded;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static bool IsLocalInGameMode()
        {
            try
            {
                if (IsMainMenuSceneLoaded()) return false; // 标题/主菜单场景已加载时不算在关卡内（修复“进入游戏”按钮不出现）
                var gm = Singleton<GameManager>.Instance;
                return gm != null && gm.IsGameMode();
            }
            catch (Exception) { return false; }
        }

        /// <summary>本机是否处于联机关卡可行玩状态（用于 HUD 显示判断：标题页/主菜单/加载中不显示追赶等游戏内按键）。</summary>
        public static bool LocalInGameplay
        {
            get
            {
                try { return Role != LobbyRole.None && IsLocalInGameMode() && !IsMainMenuSceneLoaded(); }
                catch (Exception) { return false; }
            }
        }

        public static bool CanEnterGameFromPanel => Role == LobbyRole.Guest && _clientSession?.State == SessionState.InGame && _clientGame?.CanEnterFromTitle == true;
        public static string GuestSaveEntryNotice => _clientGame?.HasPersonalSaveInUse == true
            ? "请先退出当前存档到标题页，再点“进入游戏”或等待房主开始。" : null;
        public static bool CanHostReenterGame => Role == LobbyRole.Host && _hostSession != null && _hostSession.State == SessionState.Lobby && !IsLocalInGameMode();

        /// <summary>客人在标题页点击“进入游戏”：自动重新进入房主正在进行的游戏。</summary>
        public static void EnterGameFromPanel()
        {
            if (!CanEnterGameFromPanel || _clientGame == null) return;
            Status = "正在进入游戏……";
            _clientGame.EnterGameFromPanel();
        }

        private static bool IsGameMode(out string activeScene)
        {
            activeScene = string.Empty;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null || gm.PlayMode != PlayMode.GameMode) return false;
                activeScene = AvatarStateUtil.GetCurrentSceneName(gm);
                return !string.IsNullOrEmpty(activeScene);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>房主是否已进入真实关卡场景（含开场/剧情 CG 的 CutSceneMode，便于客人与房主导入场景并行加载，不等 CG 播完）。</summary>
        private static bool IsHostInGameScene(out string sceneName)
        {
            sceneName = string.Empty;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null) return false;
                if (IsMainMenuSceneLoaded()) return false;
                var mode = gm.PlayMode;
                if (mode == PlayMode.MenuMode || mode == PlayMode.LoadingMode || mode == PlayMode.ReStartMode) return false;
                string scene = AvatarStateUtil.GetCurrentSceneName(gm);
                if (!AvatarStateUtil.IsValidGameplaySceneName(scene)) return false;
                sceneName = scene;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static void ResetChatState()
        {
            _chat.Clear();
            for (int i = 0; i < 4; i++) { _bubbleText[i] = null; _bubbleUntil[i] = 0f; }
        }

        public static List<ChatEntry> GetChatEntries()
        {
            return _chat.GetVisible(Time.unscaledTime);
        }

        public static void AddLocalSystemChat(string text)
        {
            if (!string.IsNullOrEmpty(text)) _chat.AddSystem(text, Time.unscaledTime);
        }

        private static void AddPlayerChatToLog(byte sender, string text)
        {
            if (sender > 3 || string.IsNullOrEmpty(text)) return;
            _chat.AddPlayer(new PlayerId(sender), GetPlayerDisplayName(sender), text, Time.unscaledTime);
            _bubbleText[sender] = text;
            _bubbleUntil[sender] = Time.unscaledTime + 10f; // 玩家消息在头顶显示 10 秒
        }

        /// <summary>房主把一条玩家留言写入本地记录并广播给所有客人（包括发送者自己，客人以广播为准，避免重复）。</summary>
        private static void HostAcceptChat(byte sender, string rawText)
        {
            if (_hostSession == null || _hostSession.State == SessionState.Closed) return;
            string text = TruncateUtf8((rawText ?? string.Empty).Trim(), ChatLimits.MaxTextBytes);
            if (text.Length == 0) return;
            AddPlayerChatToLog(sender, text);
            var bytes = new ChatBroadcastMsg { Sender = sender, Text = text }.Encode();
            _hostSession.GetJoinedPlayerIds(_joinedScratch);
            foreach (var id in _joinedScratch) _hostSession.SendControl(id, bytes);
        }

        private static void HostBroadcastSystemChat(string text)
        {
            AddLocalSystemChat(text);
            if (_hostSession == null) return;
            var bytes = new ChatBroadcastMsg { Sender = ChatLimits.SystemSender, Text = text }.Encode();
            _hostSession.GetJoinedPlayerIds(_joinedScratch);
            foreach (var id in _joinedScratch) _hostSession.SendControl(id, bytes);
        }

        private static string TruncateUtf8(string text, int maxBytes)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;
            var sb = new StringBuilder();
            int used = 0;
            for (int i = 0; i < text.Length; i++)
            {
                string ch = char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? text.Substring(i, 2) : text[i].ToString();
                int b = Encoding.UTF8.GetByteCount(ch);
                if (used + b > maxBytes) break;
                sb.Append(ch);
                used += b;
                if (ch.Length == 2) i++;
            }
            return sb.ToString();
        }

        /// <summary>界面发送留言：房主直接广播；客人发给房主，由房主统一写记录并广播回来。</summary>
        public static void SendChatFromUi(string rawText)
        {
            string text = TruncateUtf8((rawText ?? string.Empty).Trim(), ChatLimits.MaxTextBytes);
            if (text.Length == 0) return;
            if (Role == LobbyRole.Host) HostAcceptChat(0, text);
            else if (Role == LobbyRole.Guest && _clientSession != null)
            {
                if (_clientSession.State == SessionState.Closed) return;
                _clientSession.SendControl(new ChatSendMsg { Text = text }.Encode());
            }
        }

        public static bool TryGetPlayerBubble(byte playerId, out string text, out float remainingSeconds)
        {
            text = null;
            remainingSeconds = 0f;
            if (playerId > 3) return false;
            float rem = _bubbleUntil[playerId] - Time.unscaledTime;
            if (rem <= 0f || string.IsNullOrEmpty(_bubbleText[playerId])) return false;
            text = _bubbleText[playerId];
            remainingSeconds = rem;
            return true;
        }

        /// <summary>四格信号：房主本机 4 格；客人克隆体按 LNL RTT；客人本机按 ClientSession RTT。60ms 内 4 格，120ms 3 格，220ms 2 格，更高 1 格。</summary>
        public static int GetSignalBars(byte playerId)
        {
            if (Role == LobbyRole.Host)
            {
                if (playerId == 0) return 4;
                if (_hostAdapter != null && _hostAdapter.TryGetRoundTripTime(playerId, out var rtt)) return BarsForRtt(rtt);
                return 3;
            }
            if (Role == LobbyRole.Guest && _clientSession != null)
            {
                int rtt = _clientSession.RttMs;
                return BarsForRtt(rtt <= 0 ? 90 : rtt);
            }
            return 4;
        }

        private static int BarsForRtt(int rttMs)
        {
            if (rttMs <= 60) return 4;
            if (rttMs <= 120) return 3;
            if (rttMs <= 220) return 2;
            return 1;
        }

        private static void SetGatherNotice(string message, float seconds = 6f)
        {
            GatherNotice = message ?? string.Empty;
            _gatherNoticeUntil = Time.unscaledTime + seconds;
            if (!string.IsNullOrEmpty(message)) InariOnlinePlugin.Log.LogInfo("[Gather] " + message);
        }

        public static string GetPlayerDisplayName(byte playerId)
        {
            try
            {
                if (Role != LobbyRole.None && playerId == LocalPlayerIdValue) return SteamGateway.LocalPersonaName;
                ulong steamId = Role == LobbyRole.Host ? HostVoiceSteamId(playerId) :
                    VoiceEngine.HasPeer(playerId) ? VoiceEngine.GetPeerSteamId(playerId) : Lobby?.GetPeerIdentity(playerId) ?? 0;
                if (steamId != 0) return SteamGateway.GetPersonaName(steamId);
            }
            catch (Exception) { }
            return $"队友 {playerId}";
        }

        private static void ResetGatherState()
        {
            _guestBossFight.Clear();
            _guestSceneNames.Clear();
            _pendingHostTp.Active = false;
            _pendingGuestTp.Active = false;
            _pendingRemoteCutsceneKey = null;
            _pendingRemoteCutsceneUntil = 0f;
            _gather.Cancel();
            _lastGatherStateSent.Clear();
            _lastCatchUpStateSent.Clear();
            _nextBossScan = 0f;
            _hostSelfInBoss = false;
            SelfInBossFight = false;
            BossFightActive = false;
            CanGoToBoss = false;
            PendingInvite = null;
            PendingInviteDeadline = 0f;
            GatherNotice = string.Empty;
            _gatherNoticeUntil = 0f;
        }

        private static byte[] MakeGatherInviteBytes(byte inviteId, byte summoner, float remainingSeconds)
        {
            ushort ms = (ushort)Mathf.Clamp(Mathf.RoundToInt(remainingSeconds * 1000f), 0, 65535);
            return new GatherInviteMsg { InviteId = inviteId, Summoner = summoner, RemainingMs = ms }.Encode();
        }

        private static void BroadcastGatherResolved(byte inviteId, byte responder, bool accepted, bool teleported, float x, float y, byte reason, string sceneName = null)
        {
            if (_hostSession == null) return;
            var bytes = new GatherResolvedMsg { InviteId = inviteId, Responder = responder, Accepted = accepted, Teleported = teleported, X = x, Y = y, Reason = reason, SceneName = sceneName ?? string.Empty }.Encode();
            _hostSession.GetJoinedPlayerIds(_joinedScratch);
            foreach (var id in _joinedScratch) _hostSession.SendControl(id, bytes);
        }

        private static void HostBroadcastRespawnActivated(RespawnActivatedMsg msg, byte skipPid = 255)
        {
            if (_hostSession == null || msg == null) return;
            try
            {
                var bytes = msg.Encode();
                _hostSession.GetJoinedPlayerIds(_joinedScratch);
                foreach (var id in _joinedScratch)
                {
                    if (id == skipPid) continue;
                    _hostSession.SendControl(id, bytes);
                }
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[Rules] 广播重生点激活失败：" + ex.Message); }
        }

        // ---- 追赶传送（房主权威） ----

        private static void RebuildCatchUpEngine(SessionRules rules)
        {
            if (_hostSession == null || rules == null) return;
            try
            {
                var old = _catchUpEngine;
                var players = new List<PlayerId> { PlayerId.Host };
                _hostSession.GetJoinedPlayerIds(_joinedScratch);
                foreach (var pid in _joinedScratch) if (pid != 0) players.Add(new PlayerId(pid));
                var eng = new RespawnRuleEngine(rules.DeathMode, rules.ToPenalty(), players, rules.ToCatchUp());
                if (old != null) eng.CopyProgressFrom(old);
                _catchUpEngine = eng;
                UpdateHostCatchUpUi(Time.unscaledTime);
                InariOnlinePlugin.Log.LogInfo($"[CatchUp] 规则更新后重建追赶引擎：enabled={eng.CatchUp.Enabled} gap>={eng.CatchUp.GapThreshold} limit={eng.CatchUp.LimitMode} force={eng.CatchUp.ForceTeleportEnabled} forceGap>{eng.CatchUp.ForceGapThreshold}");
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[CatchUp] 重建引擎异常：" + ex.Message); }
        }

        private static void InitCatchUpEngine()
        {
            _latestRespawnIndex = 0;
            _latestRespawnScene = string.Empty;
            _latestRespawnX = 0f; _latestRespawnY = 0f;
            _nextCatchUpPoll = 0f;
            try
            {
                var rules = _hostSession?.Rules ?? BuildRules();
                var players = new List<PlayerId> { PlayerId.Host };
                if (_hostSession != null)
                {
                    _hostSession.GetJoinedPlayerIds(_joinedScratch);
                    foreach (var pid in _joinedScratch) if (pid != 0) players.Add(new PlayerId(pid));
                }
                _catchUpEngine = new RespawnRuleEngine(rules.DeathMode, rules.ToPenalty(), players, rules.ToCatchUp());
                InariOnlinePlugin.Log.LogInfo($"[CatchUp] 追赶传送规则已初始化：enabled={_catchUpEngine.CatchUp.Enabled} gap>={_catchUpEngine.CatchUp.GapThreshold} limit={_catchUpEngine.CatchUp.LimitMode} force={_catchUpEngine.CatchUp.ForceTeleportEnabled} forceGap>{_catchUpEngine.CatchUp.ForceGapThreshold}");
            }
            catch (Exception ex)
            {
                _catchUpEngine = null;
                InariOnlinePlugin.Log.LogWarning("[CatchUp] 初始化异常：" + ex.Message);
            }
        }

        private static void ClearCatchUpUi()
        {
            CatchUpCanUse = false; CatchUpRemainingUses = 0; CatchUpGap = 0;
            CatchUpForceActive = false; CatchUpForceRemaining = 0f;
            CatchUpSelfIndex = 0; CatchUpActiveIndex = 0;
        }

        private static CatchUpStateMsg BuildCatchUpState(PlayerId player, float now)
        {
            var msg = new CatchUpStateMsg { RemainingUses = 0 };
            if (_catchUpEngine == null) return msg;
            try
            {
                _catchUpEngine.EnsurePlayer(player);
                var ps = _catchUpEngine.GetState(player);
                int active = _catchUpEngine.ActiveRespawnPointIndex;
                int self = ps.RespawnPointIndex;
                int gap = Math.Max(0, active - self);
                int remaining = _catchUpEngine.CatchUp.LimitMode == CatchUpLimitMode.None ? -1 : _catchUpEngine.GetRemainingTeleports(player, now);
                float? force = _catchUpEngine.GetForceTeleportRemaining(player, now);
                bool can = _catchUpEngine.CheckCatchUpTeleport(player, now).Success && _latestRespawnIndex > 0;
                msg.SelfIndex = self; msg.ActiveIndex = active; msg.Gap = gap; msg.RemainingUses = remaining;
                msg.ForceRemainingMs = (ushort)Mathf.Clamp(Mathf.RoundToInt((force ?? 0f) * 1000f), 0, 65535);
                msg.Flags = (byte)((can ? 1 : 0) | (force.HasValue ? 2 : 0));
            }
            catch (Exception) { }
            return msg;
        }

        private static void ApplyCatchUpUiState(CatchUpStateMsg st)
        {
            if (st == null) return;
            CatchUpSelfIndex = st.SelfIndex; CatchUpActiveIndex = st.ActiveIndex; CatchUpGap = st.Gap;
            CatchUpRemainingUses = st.RemainingUses;
            CatchUpCanUse = (st.Flags & 1) != 0;
            CatchUpForceActive = (st.Flags & 2) != 0 || st.ForceRemainingMs > 0;
            CatchUpForceRemaining = st.ForceRemainingMs / 1000f;
        }

        private static void UpdateHostCatchUpUi(float now)
        {
            ApplyCatchUpUiState(BuildCatchUpState(PlayerId.Host, now));
        }

        private static void HostRecordCheckpoint(byte pid, RespawnActivatedMsg msg, float now)
        {
            if (_catchUpEngine == null || msg == null) return;
            try
            {
                var player = new PlayerId(pid);
                _catchUpEngine.EnsurePlayer(player);
                int idx = Math.Max(0, (int)msg.Index);
                if (idx > 0) _catchUpEngine.SetPlayerRespawnPointIndex(player, idx, now);
                if (idx > 0 && idx >= _latestRespawnIndex)
                {
                    _latestRespawnIndex = idx;
                    _latestRespawnScene = msg.SceneName ?? string.Empty;
                    _latestRespawnX = msg.X; _latestRespawnY = msg.Y;
                }
                InariOnlinePlugin.Log.LogInfo($"[CatchUp] 记录 P{pid} 重生点：index={idx} scene={msg.SceneName} pos=({msg.X:0.0},{msg.Y:0.0})；最新={_latestRespawnIndex}@{_latestRespawnScene}({_latestRespawnX:0.0},{_latestRespawnY:0.0})");
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[CatchUp] 记录重生点异常：" + ex.Message); }
        }

        private static void HostExecuteCatchUpTeleport(PlayerId player, bool forced, float now)
        {
            if (_latestRespawnIndex <= 0 || string.IsNullOrEmpty(_latestRespawnScene))
            {
                if (player.Value == 0) SetGatherNotice("无法追赶传送：尚未有可用的最新重生点", 6f);
                return;
            }
            float x = _latestRespawnX, y = _latestRespawnY;
            string scene = _latestRespawnScene;
            InariOnlinePlugin.Log.LogInfo($"[CatchUp] 执行{(forced ? "强制" : "主动")}追赶传送：P{player.Value} -> 最新重生点 #{_latestRespawnIndex} {scene} ({x:0.0},{y:0.0})");
            if (player.Value == 0)
            {
                if (!SameSceneName(LocalSceneName(), scene))
                {
                    SetGatherNotice($"正在切换到最新重生点所在场景 {scene} 后传送……", 30f);
                    ScheduleHostTeleport(scene, x, y, isInvite: false, inviteId: 0, goToBoss: false, isCatchUp: true, forced: forced);
                    return;
                }
                bool ok = CoopWorldQuery.TeleportPlayer(PlayerId.Host, new Vector3(x, y, 0f));
                SetGatherNotice(ok ? (forced ? "已被强制传送到最新重生点" : "已追赶传送到最新重生点") : "追赶传送失败：目的地没有可站立的地面（最新重生点区域可能尚未在本地加载）", 6f);
                return;
            }
            try { CoopWorldQuery.TeleportPlayer(player, new Vector3(x, y, 0f)); } catch (Exception) { }
            try
            {
                _hostSession?.SendControl(player.Value, new CatchUpTeleportMsg { X = x, Y = y, Forced = (byte)(forced ? 1 : 0), SceneName = scene }.Encode());
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[CatchUp] 发送追赶传送失败：" + ex.Message); }
        }

        private static void HostHandleCatchUpRequest(byte pid)
        {
            if (_catchUpEngine == null) { if (pid == 0) SetGatherNotice("追赶传送不可用", 4f); return; }
            var player = new PlayerId(pid);
            float now = Time.unscaledTime;
            _catchUpEngine.EnsurePlayer(player);
            var res = _catchUpEngine.TryCatchUpTeleport(player, now);
            if (!res.Success)
            {
                string why;
                switch (res.Reason)
                {
                    case CatchUpReason.FeatureDisabled: why = "追赶传送未开启"; break;
                    case CatchUpReason.GapTooSmall: why = $"与最新重生点相差 {res.ToRespawnPointIndex - res.FromRespawnPointIndex} 个，尚未达到 {_catchUpEngine.CatchUp.GapThreshold} 个"; break;
                    case CatchUpReason.NoRemainingUses: why = "本周期追赶传送次数已用完"; break;
                    default: why = res.Reason.ToString(); break;
                }
                InariOnlinePlugin.Log.LogInfo($"[CatchUp] P{pid} 主动追赶传送被拒绝：{why}");
                if (pid == 0) SetGatherNotice("无法追赶传送：" + why, 5f);
                else { try { _hostSession?.SendControl(pid, BuildCatchUpState(player, now).Encode()); } catch (Exception) { } }
                return;
            }
            if (pid == 0) UpdateHostCatchUpUi(now);
            HostExecuteCatchUpTeleport(player, false, now);
        }

        public static void RequestCatchUpFromUi()
        {
            if (Role == LobbyRole.Host) HostHandleCatchUpRequest(0);
            else if (Role == LobbyRole.Guest && _clientSession != null)
            {
                _clientSession.SendControl(SimpleExtraMessages.CatchUpRequest());
                SetGatherNotice("正在请求追赶传送到最新重生点……", 3f);
            }
        }

        private static bool SameCatchUpState(CatchUpStateMsg a, CatchUpStateMsg b)
        {
            return a != null && b != null && a.SelfIndex == b.SelfIndex && a.ActiveIndex == b.ActiveIndex && a.Gap == b.Gap &&
                   a.RemainingUses == b.RemainingUses && a.ForceRemainingMs == b.ForceRemainingMs && a.Flags == b.Flags;
        }

        /// <summary>
        /// 模式1（观战到新重生点激活）：如果全体在场玩家都阵亡，则不再无限等待新重生点，
        /// 由房主统一触发全体在上一重生点复活并通知所有客人。
        /// </summary>
        private static void HostPollTeamWipe()
        {
            try
            {
                if (_hostSession == null || _hostSession.State == SessionState.Closed) { _teamWipeTriggered = false; return; }
                var rules = CoopRuntime.Rules;
                if (rules == null || rules.DeathMode != DeathMode.SpectateUntilNextRespawnPoint) { _teamWipeTriggered = false; return; }
                if (!IsLocalInGameMode()) { _teamWipeTriggered = false; return; }
                bool allDead = RespawnRuleRuntime.WaitingRespawn && RespawnRuleRuntime.Spectating;
                if (allDead)
                {
                    float now = Time.unscaledTime;
                    _hostSession.GetJoinedPlayerIds(_joinedScratch);
                    for (int i = 0; i < _joinedScratch.Count; i++)
                    {
                        byte pid = _joinedScratch[i];
                        // 仅统计仍在关卡游戏中的客人（标题页/未进入游戏的客人不计入“全体阵亡”）
                        if (!_guestPresent.TryGetValue(pid, out bool present) || !present) continue;
                        if (!_guestAvatarAt.TryGetValue(pid, out float at) || now - at > 2f) continue;
                        if (!_guestDead.TryGetValue(pid, out bool dead) || !dead) { allDead = false; break; }
                    }
                }
                if (!allDead) { _teamWipeTriggered = false; return; }
                if (_teamWipeTriggered) return;
                _teamWipeTriggered = true;
                InariOnlinePlugin.Log.LogInfo("[Rules] 死亡模式1：全体玩家均已阵亡，统一在上一重生点复活");
                RespawnRuleRuntime.OnTeamWipeRespawn();
                try { _hostSession.BroadcastTeamRespawn(); } catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[Rules] 广播全体复活失败：" + ex.Message); }
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[Rules] 全体阵亡检测异常：" + ex.Message); }
        }

        private static void HostPollCatchUp(float now)
        {
            if (_catchUpEngine == null || _hostSession == null || Lobby == null || Lobby.Role != LobbyRole.Host) return;
            // 只有会话真正处于游戏进行中才发送追赶状态；房主回到标题/房间里时不向客人发送游戏内 HUD 数据
            if (_hostSession.State != SessionState.InGame)
            {
                if (CatchUpCanUse || CatchUpForceActive) ClearCatchUpUi();
                _lastCatchUpStateSent.Clear();
                return;
            }
            try
            {
                if (_catchUpEngine.CatchUp.Enabled && _catchUpEngine.CatchUp.ForceTeleportEnabled)
                {
                    var tick = _catchUpEngine.Update(now);
                    if (tick.ForcedTeleports.Count > 0)
                    {
                        foreach (var p in tick.ForcedTeleports) HostExecuteCatchUpTeleport(p, true, now);
                    }
                    _catchUpEngine.RefreshForceCountdowns(now);
                }
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[CatchUp] 轮询异常：" + ex.Message); }
            if (now < _nextCatchUpPoll) return;
            _nextCatchUpPoll = now + 0.25f;
            UpdateHostCatchUpUi(now);
            _hostSession.GetJoinedPlayerIds(_joinedScratch);
            foreach (var pid in _joinedScratch)
            {
                if (pid == 0) continue;
                try
                {
                    var st = BuildCatchUpState(new PlayerId(pid), now);
                    if (_lastCatchUpStateSent.TryGetValue(pid, out var last) && SameCatchUpState(last, st)) continue;
                    _lastCatchUpStateSent[pid] = st;
                    _hostSession.SendControl(pid, st.Encode());
                }
                catch (Exception) { }
            }
        }

        // ---- 房间可见性 / 密码 / 踢人 ----

        public static void ToggleRoomVisibilityFromUi()
        {
            if (Role == LobbyRole.None)
            {
                _roomIsPublic = !_roomIsPublic;
                Status = _roomIsPublic ? "创建的房间将是公开房间（会出现在联机大厅列表）" : "创建的房间将是私密房间（仅好友邀请/加入码）";
                return;
            }
            if (Role != LobbyRole.Host || Lobby == null || Busy) return;
            bool target = !_roomIsPublic;
            if (Lobby.SetVisibility(target))
            {
                _roomIsPublic = target;
                HostBroadcastSystemChat(target ? "房主将房间设为公开，现在所有人都能在联机大厅看到并加入" : "房主将房间设为私密，仅好友邀请/加入码可加入");
                Status = target ? "房间已设为公开，会显示在联机大厅列表中" : "房间已设为私密";
            }
            else Status = "切换房间可见性失败，请稍后重试";
        }

        public static void SetRoomPasswordFromUi(string password)
        {
            if (Role == LobbyRole.None)
            {
                _roomPassword = password ?? string.Empty;
                Status = _roomPassword.Length > 0 ? "创建的房间将启用密码，加入者需要输入密码" : "创建的房间将不设密码";
                return;
            }
            if (Role != LobbyRole.Host || Lobby == null || Busy) return;
            string requested = password ?? string.Empty;
            byte[] proof = requested.Length == 0 ? Array.Empty<byte>() : RoomPassword.ComputeProof(requested, Lobby.PasswordSalt);
            if (!Lobby.UpdatePassword(proof)) { Status = "更新房间密码失败"; return; }
            _roomPassword = requested;
            _admission?.SetPassword(proof);
            HostBroadcastSystemChat(_roomPassword.Length > 0 ? "房主设置了房间密码，新加入的玩家需要输入密码" : "房主清除了房间密码，新加入的玩家可直接进入");
            Status = _roomPassword.Length > 0 ? "房间密码已设置（新加入生效）" : "房间密码已清除";
        }

        public static void ClearRoomPasswordFromUi() => SetRoomPasswordFromUi(string.Empty);

        public static void KickMemberFromUi(ulong steamId, string displayName = null)
        {
            if (Role != LobbyRole.Host || Lobby == null || Busy || _admission == null || steamId == SteamGateway.LocalSteamId) return;
            string name = string.IsNullOrEmpty(displayName) ? steamId.ToString(CultureInfo.InvariantCulture) : displayName;
            if (!Lobby.IsMember(steamId) && !_hostPump.TryGetPlayerIdBySteam(steamId, out _))
            {
                Status = $"{name} 已离开房间";
                return;
            }
            _admission.Kick(steamId);
            _hostGame?.ForgetReconnectPosition(steamId);
            bool closed = _hostPump.Revoke(steamId);
            Status = closed ? $"已移出 {name}，重新加入需申请" : $"已限制 {name} 的加入权限，接入需申请";
            HostBroadcastSystemChat(Status);
        }

        // ---- 全员共同剧情（CutsceneSync） ----

        private static void OnLocalCutscenePlayed(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (Role == LobbyRole.Host) HostHandleCutsceneTriggered(0, key);
            else if (Role == LobbyRole.Guest && _clientSession != null)
            {
                _clientSession.SendControl(new CutsceneTriggerMsg { Key = key }.Encode());
                InariOnlinePlugin.Log.LogInfo($"[Cutscene] 客人本地上报剧情触发：{key}（等待所有玩家触发后共同播放）");
            }
        }

        private static void HostHandleCutsceneTrigger(byte pid, CutsceneTriggerMsg msg)
        {
            if (msg != null) HostHandleCutsceneTriggered(pid, msg.Key);
        }

        /// <summary>房主收集触发进度：房间内所有玩家都触发同一剧情 key 后才共同播放（带超时兜底）。</summary>
        private static void HostHandleCutsceneTriggered(byte pid, string key)
        {
            if (_hostSession == null || string.IsNullOrEmpty(key)) return;
            var rules = CoopRuntime.Rules;
            if (rules == null || !rules.CoopCutsceneAllPlayers)
            {
                InariOnlinePlugin.Log.LogInfo($"[Cutscene] 全员共同剧情未开启，忽略剧情同步 {key}");
                return;
            }
            if (_cutscenePlayedKeys.Contains(key))
            {
                InariOnlinePlugin.Log.LogInfo($"[Cutscene] 剧情 {key} 已共同播放过，忽略重复触发 P{pid}" + (pid != 0 ? "（向该客人补发共同播放指令）" : string.Empty));
                if (pid != 0)
                {
                    try { _hostSession.SendControl(pid, new CutsceneSyncMsg { Action = 0, Key = key }.Encode()); } catch (Exception) { }
                }
                return;
            }
            if (!_cutsceneGates.TryGetValue(key, out var gate))
            {
                gate = new CutsceneGate { Deadline = Time.unscaledTime + 15f };
                gate.Expected.Add(0); // 房主
                _hostSession.GetJoinedPlayerIds(_joinedScratch);
                for (int i = 0; i < _joinedScratch.Count; i++) gate.Expected.Add(_joinedScratch[i]);
                _cutsceneGates[key] = gate;
            }
            gate.Triggered.Add(pid);
            HostTryResolveCutsceneGate(key, gate);
        }

        private static void HostPollCutsceneGates()
        {
            if (_cutsceneGates.Count == 0) return;
            float now = Time.unscaledTime;
            List<string> keys = null;
            foreach (var kv in _cutsceneGates) { if (now >= kv.Value.Deadline) { if (keys == null) keys = new List<string>(); keys.Add(kv.Key); } }
            if (keys == null) return;
            for (int i = 0; i < keys.Count; i++)
            {
                if (_cutsceneGates.TryGetValue(keys[i], out var gate))
                {
                    InariOnlinePlugin.Log.LogWarning($"[Cutscene] 剧情 {keys[i]} 等待全员触发超时（{gate.Triggered.Count}/{gate.Expected.Count}），强制开始共同播放");
                    HostResolveCutsceneGate(keys[i], gate);
                }
            }
        }

        private static void HostRecheckCutsceneGatesAfterPlayerLeft(byte pid)
        {
            if (_cutsceneGates.Count == 0) return;
            List<string> keys = new List<string>(_cutsceneGates.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                if (!_cutsceneGates.TryGetValue(keys[i], out var gate)) continue;
                gate.Expected.Remove(pid);
                gate.Triggered.Remove(pid);
                HostTryResolveCutsceneGate(keys[i], gate);
            }
        }

        private static void HostTryResolveCutsceneGate(string key, CutsceneGate gate)
        {
            int missing = 0;
            foreach (var p in gate.Expected) if (!gate.Triggered.Contains(p)) missing++;
            InariOnlinePlugin.Log.LogInfo($"[Cutscene] 剧情 {key} 触发进度：{gate.Triggered.Count}/{gate.Expected.Count}（还需 {missing} 位玩家触发）");
            if (missing > 0) return;
            HostResolveCutsceneGate(key, gate);
        }

        private static void HostResolveCutsceneGate(string key, CutsceneGate gate)
        {
            _cutsceneGates.Remove(key);
            if (!_cutscenePlayedKeys.Add(key)) return;
            // 房主本地播放（房主本地 Play 之前已被拦截；若房主自己还未加载出 timeline 则重试机制会处理）
            try { CutsceneSync.PlayRemote(key); } catch (Exception) { }
            var bytes = new CutsceneSyncMsg { Action = 0, Key = key }.Encode();
            _hostSession.GetJoinedPlayerIds(_joinedScratch);
            int sent = 0;
            foreach (var id in _joinedScratch)
            {
                try { _hostSession.SendControl(id, bytes); sent++; } catch (Exception) { }
            }
            InariOnlinePlugin.Log.LogInfo($"[Cutscene] 全员已触发剧情 {key}，开始共同播放并通知 {sent} 位客人");
        }

        private static string LocalSceneName()
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                return gm != null ? (AvatarStateUtil.GetCurrentSceneName(gm) ?? string.Empty) : string.Empty;
            }
            catch (Exception) { return string.Empty; }
        }

        private static bool SameSceneName(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return true; // 未知时按同场景处理，由落地安全检查兜底
            return string.Equals(a, b, StringComparison.Ordinal);
        }

        private static string PlayerSceneName(PlayerId id)
        {
            if (id.Value == 0) return LocalSceneName();
            return _guestSceneNames.TryGetValue(id.Value, out var s) ? (s ?? string.Empty) : string.Empty;
        }

        private static bool IsSceneLoadedNow(string scene)
        {
            if (string.IsNullOrEmpty(scene)) return false;
            try
            {
                var sc = SceneManager.GetSceneByName(scene);
                if (sc.IsValid() && sc.isLoaded) return true;
                var active = SceneManager.GetActiveScene();
                return active.IsValid() && string.Equals(active.name, scene, StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }

        private static bool IsGameSceneReadyNow(string scene)
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null || gm.PlayerStateMachine == null) return false;
                if (gm.PlayMode != PlayMode.GameMode) return false;
                if (gm.SceneTranslationManager != null && gm.SceneTranslationManager.IsLoadingScene) return false;
                return IsSceneLoadedNow(scene);
            }
            catch (Exception) { return false; }
        }

        private static void ScheduleHostTeleport(string sceneName, float x, float y, bool isInvite, byte inviteId, bool goToBoss, bool isCatchUp = false, bool forced = false)
        {
            var p = _pendingHostTp;
            p.Active = true;
            p.Scene = sceneName ?? string.Empty;
            p.X = x; p.Y = y;
            p.Deadline = Time.unscaledTime + 35f;
            p.ReadyAt = 0f;
            p.MoveRequested = false;
            p.RetryUntil = 0f;
            p.IsInvite = isInvite;
            p.InviteId = inviteId;
            p.GoToBoss = goToBoss;
            p.IsCatchUp = isCatchUp;
            p.Forced = forced;
            p.RoleTag = "host";
            InariOnlinePlugin.Log.LogInfo($"[Gather] 房主跨场景传送已排队：目标场景={p.Scene} 坐标=({x:0.0},{y:0.0}) invite={isInvite} goToBoss={goToBoss}（等待场景加载完成后传送）");
        }

        private static void ScheduleGuestTeleport(string sceneName, float x, float y, bool goToBoss, bool isCatchUp = false, bool forced = false)
        {
            var p = _pendingGuestTp;
            p.Active = true;
            p.Scene = sceneName ?? string.Empty;
            p.X = x; p.Y = y;
            p.Deadline = Time.unscaledTime + 35f;
            p.ReadyAt = 0f;
            p.MoveRequested = false;
            p.RetryUntil = 0f;
            p.IsInvite = !goToBoss;
            p.InviteId = 0;
            p.GoToBoss = goToBoss;
            p.IsCatchUp = isCatchUp;
            p.Forced = forced;
            p.RoleTag = "guest";
            InariOnlinePlugin.Log.LogInfo($"[Gather] 客人跨场景传送已排队：目标场景={p.Scene} 坐标=({x:0.0},{y:0.0}) goToBoss={goToBoss}（等待场景加载完成后传送）");
        }

        private static bool TryStartPendingSceneMove(PendingLocalTeleport p)
        {
            try
            {
                if (p == _pendingGuestTp && _clientGame?.HasActiveTempSave != true) return false;
                var gm = Singleton<GameManager>.Instance;
                if (gm == null) return false;
                if (gm.SceneTranslationManager != null && gm.SceneTranslationManager.IsLoadingScene) return true; // 正在切换中：继续等待
                InariOnlinePlugin.Log.LogInfo($"[Gather] 开始切换场景：{LocalSceneName()} -> {p.Scene}（{p.RoleTag}）");
                p.MoveRequested = true;
                gm.MoveScene(p.Scene, skipTransition: false, isLoad: true);
                return true;
            }
            catch (Exception ex)
            {
                InariOnlinePlugin.Log.LogWarning("[Gather] 切换场景异常：" + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        private static void FinishPendingTeleport(PendingLocalTeleport p, bool isHost, bool ok, string why)
        {
            p.Active = false;
            if (ok)
            {
                InariOnlinePlugin.Log.LogInfo($"[Gather] 跨场景传送完成（{p.RoleTag}）：scene={p.Scene} pos=({p.X:0.0},{p.Y:0.0}) invite={p.IsInvite} goToBoss={p.GoToBoss}");
                SetGatherNotice(p.IsCatchUp ? (p.Forced ? "已被强制传送到最新重生点" : "已追赶传送到最新重生点") : (p.GoToBoss ? "已前往 BOSS 战" : "已传送到召集者位置"), 6f);
                if (isHost && p.IsInvite)
                    BroadcastGatherResolved(p.InviteId, 0, true, true, p.X, p.Y, GatherResolveReason.Accepted, p.Scene);
            }
            else
            {
                string msg = "传送失败：" + (why ?? "目的地没有可站立的地面");
                SetGatherNotice(msg, 8f);
                InariOnlinePlugin.Log.LogWarning($"[Gather] {msg}（{p.RoleTag} scene={p.Scene} pos=({p.X:0.0},{p.Y:0.0})）");
                if (isHost && p.IsInvite)
                {
                    _gather.Cancel();
                    BroadcastGatherResolved(p.InviteId, 0, true, false, 0f, 0f, GatherResolveReason.Failed, p.Scene);
                }
            }
        }

        private static bool IsLocalPlayerOnGround()
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var col = gm != null && gm.PlayerStateMachine != null ? gm.PlayerStateMachine.Collision2D : null;
                if (col == null) return true;
                var ci = col.CollisionInfo;
                return ci.below || ci.climbingWall || ci.climbingCeil || col.IsClimb();
            }
            catch (Exception) { return true; }
        }

        private static bool TryTeleportToSceneSpawn(bool isHost, out float sx, out float sy)
        {
            sx = 0f; sy = 0f;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null || gm.PlayerStateMachine == null) return false;
                var seq = gm.CurrentGameSequenceManager;
                if (seq == null || seq.CurrentSceneRoot == null) return false;
                Vector3 sp = seq.CurrentSceneRoot.GetSpawnPoint();
                if (sp == Vector3.zero) return false;
                sx = sp.x; sy = sp.y;
                bool ok = CoopWorldQuery.TeleportLocalPlayerSafe(gm.PlayerStateMachine, new Vector3(sp.x, sp.y, gm.PlayerStateMachine.transform.position.z), out _);
                return ok;
            }
            catch (Exception) { return false; }
        }

        private static void TryRescueToSceneSpawn(bool isHost)
        {
            if (TryTeleportToSceneSpawn(isHost, out float sx, out float sy))
            {
                InariOnlinePlugin.Log.LogInfo($"[Gather] 等待落地期间先回到场景默认出生点 ({sx:0.0},{sy:0.0}) 防止掉虚空");
            }
        }

        private static void TickPendingTeleport(PendingLocalTeleport p, bool isHost, float now)
        {
            if (!p.Active) return;
            if (now > p.Deadline)
            {
                FinishPendingTeleport(p, isHost, false, "切换场景超时");
                return;
            }
            if (string.IsNullOrEmpty(p.Scene))
            {
                FinishPendingTeleport(p, isHost, false, "目标场景未知");
                return;
            }
            if (!p.MoveRequested)
            {
                // 已经在目标场景且加载完成 → 不重复 MoveScene，直接等待落地
                string cur = LocalSceneName();
                bool alreadyThere = SameSceneName(cur, p.Scene) && IsSceneLoadedNow(p.Scene);
                if (!alreadyThere)
                {
                    if (!TryStartPendingSceneMove(p)) { FinishPendingTeleport(p, isHost, false, "无法切换场景"); return; }
                    SetGatherNotice($"正在切换到场景 {p.Scene}……", 30f);
                    return;
                }
                p.MoveRequested = true;
                InariOnlinePlugin.Log.LogInfo($"[Gather] 已处于目标场景 {p.Scene}（{p.RoleTag}），无需切换，准备传送");
            }
            if (!IsGameSceneReadyNow(p.Scene)) return;
            if (p.ReadyAt <= 0f) { p.ReadyAt = now + 0.35f; return; } // 场景加载完成后稍等流式/物理稳定
            if (now < p.ReadyAt) return;

            bool ok;
            string failWhy = null;
            if (isHost)
            {
                var gm = Singleton<GameManager>.Instance;
                ok = gm != null && CoopWorldQuery.TeleportLocalPlayerSafe(gm.PlayerStateMachine, new Vector3(p.X, p.Y, 0f), out failWhy);
            }
            else
            {
                ok = _clientGame != null && _clientGame.TeleportLocalPlayerTo(p.X, p.Y);
                if (!ok) failWhy = "目的地没有可站立的地面（场景加载后仍无法落地）";
            }
            if (!ok)
            {
                // 场景刚加载时流式/物理碰撞可能尚未稳定：短暂重试目标坐标；期间若角色不在可行走地面（旧场景坐标留在新场景会掉虚空），先救回当前场景默认出生点
                if (p.RetryUntil <= 0f) p.RetryUntil = now + 2.5f;
                if (now < p.RetryUntil)
                {
                    if (!IsLocalPlayerOnGround()) TryRescueToSceneSpawn(isHost);
                    p.ReadyAt = now + 0.4f;
                    return;
                }
                // 重试后仍无地面（或坐标本身在本地世界不可站立）：回退到当前场景默认出生点，绝不回滚到旧场景坐标导致掉虚空
                if (TryTeleportToSceneSpawn(isHost, out float sx, out float sy))
                {
                    InariOnlinePlugin.Log.LogWarning($"[Gather] 目的地 ({p.X:0.0},{p.Y:0.0}) 无地面，已回退到场景默认出生点 ({sx:0.0},{sy:0.0})（{p.RoleTag} scene={p.Scene}）");
                    SetGatherNotice("目的地无可站立地面，已传送到场景默认出生点", 6f);
                    FinishPendingTeleport(p, isHost, true, null);
                    return;
                }
            }
            FinishPendingTeleport(p, isHost, ok, failWhy);
        }

        private static void TickPendingHostTeleport(float now) => TickPendingTeleport(_pendingHostTp, true, now);
        private static void TickPendingGuestTeleport(float now) => TickPendingTeleport(_pendingGuestTp, false, now);

        private static void NotifyGatherTeleportFailed(byte requesterPid, byte inviteId, byte reason)
        {
            if (requesterPid == 0) return;
            try
            {
                _hostSession?.SendControl(requesterPid, new GatherResolvedMsg
                {
                    InviteId = inviteId, Responder = requesterPid, Accepted = true, Teleported = false,
                    X = 0f, Y = 0f, Reason = reason
                }.Encode());
            }
            catch (Exception) { }
        }

        // ---- 房主：BOSS 战状态扫描 + 召集处理 ----

        /// <summary>
        /// 汇总“谁在 BOSS 战中”：房主自己按房主世界扫描；客人按客人本机 AvatateState 上报的 FlagInBossFight
        /// （客人本地世界与房主世界各自独立，客人触发的 BOSS 战在房主世界可能尚未开战，必须以客人上报为准）。
        /// </summary>
        private static void HostCollectBossFightPlayers(List<PlayerId> dst, out bool active)
        {
            dst.Clear();
            bool hostAnyStarted = false;
            bool hostSelf = CoopWorldQuery.GetLocalPlayerBossFightState(out hostAnyStarted);
            bool anyGuest = false;
            if (hostSelf) dst.Add(PlayerId.Host);
            if (_hostSession != null)
            {
                _hostSession.GetJoinedPlayerIds(_joinedScratch);
                foreach (var pid in _joinedScratch)
                {
                    if (pid == 0) continue;
                    if (_guestBossFight.TryGetValue(pid, out var inBoss) && inBoss)
                    {
                        dst.Add(new PlayerId(pid));
                        anyGuest = true;
                    }
                }
            }
            active = hostAnyStarted || anyGuest;
            _hostSelfInBoss = hostSelf;
        }

        private static void HostPollGather()
        {
            if (_hostSession == null || Lobby == null || Lobby.Role != LobbyRole.Host) return;
            float now = Time.unscaledTime;

            // 召集到期
            if (_gather.Tick(now, out var expired))
            {
                BroadcastGatherResolved(expired.InviteId, 255, false, false, 0f, 0f, GatherResolveReason.Expired);
                if (PendingInvite != null && PendingInvite.InviteId == expired.InviteId) PendingInvite = null;
                SetGatherNotice("召集已过期（15 秒内无人响应）");
            }

            if (now < _nextBossScan) return;
            _nextBossScan = now + 0.25f;

            var inFight = _hostBossScratch;
            HostCollectBossFightPlayers(inFight, out bool active);
            if (active != BossFightActive || inFight.Count != _lastBossFightCount || _hostSelfInBoss != SelfInBossFight)
            {
                _lastBossFightCount = inFight.Count;
                InariOnlinePlugin.Log.LogInfo($"[Gather] 房主汇总 BOSS 战状态：active={active} hostSelf={_hostSelfInBoss} inFight=[{string.Join(",", inFight.ConvertAll(p => p.Value.ToString()))}] guestsReported=[{string.Join(",", _guestBossFight)}]");
            }
            BossFightActive = active;
            SelfInBossFight = _hostSelfInBoss;
            var target = active ? GatherRuleEngine.PickBossTarget(inFight) : null;
            CanGoToBoss = active && !_hostSelfInBoss && target.HasValue;
            byte goTarget = (byte)(target.HasValue ? target.Value.Value : 255);

            // 给每位客人发送其个性化状态（是否在 BOSS 战、能否“前往BOSS战”），仅在变化时发送
            _hostSession.GetJoinedPlayerIds(_joinedScratch);
            foreach (var pid in _joinedScratch)
            {
                bool guestInFight = inFight.Contains(new PlayerId(pid));
                byte packet = (byte)((active ? 1 : 0) | (guestInFight ? 2 : 0) | (goTarget << 2));
                if (_lastGatherStateSent.TryGetValue(pid, out var last) && last == packet) continue;
                _lastGatherStateSent[pid] = packet;
                var msg = new GatherStateMsg { SelfInBossFight = guestInFight, BossActive = active, GoTarget = goTarget };
                _hostSession.SendControl(pid, msg.Encode());
            }
        }

        private static bool HostStartGather(PlayerId summoner)
        {
            if (_hostSession == null || _hostSession.State != SessionState.InGame)
            {
                SetGatherNotice("进入游戏后才能使用召集");
                return false;
            }
            var inFight = new List<PlayerId>(4);
            HostCollectBossFightPlayers(inFight, out bool active);
            BossFightActive = active;
            SelfInBossFight = _hostSelfInBoss;
            bool eligible = active && inFight.Contains(summoner);
            var res = _gather.TryStartGather(summoner, Time.unscaledTime, eligible);
            if (!res.Success)
            {
                switch (res.Error)
                {
                    case GatherError.AlreadyActive: SetGatherNotice("已有队友发出召集，请等待本次召集结束"); break;
                    default: SetGatherNotice("只有触发或处于 BOSS 战中的玩家才能召集队友"); break;
                }
                return false;
            }
            if (summoner != PlayerId.Host && !_hostSelfInBoss)
            {
                PendingInvite = new GatherInviteMsg { InviteId = res.InviteId, Summoner = summoner.Value, RemainingMs = 15000 };
                PendingInviteDeadline = Time.unscaledTime + GatherRuleEngine.GatherDurationSeconds;
            }
            else if (summoner == PlayerId.Host)
            {
                PendingInvite = null;
            }
            float remaining = _gather.ActiveInvite.Remaining(Time.unscaledTime);
            var inviteBytes = MakeGatherInviteBytes(res.InviteId, summoner.Value, remaining);
            _hostSession.GetJoinedPlayerIds(_joinedScratch);
            int sent = 0;
            foreach (var pid in _joinedScratch)
            {
                if (pid == summoner.Value) continue;
                if (inFight.Contains(new PlayerId(pid))) continue; // 已在 BOSS 战中的玩家不接收召集
                _hostSession.SendControl(pid, inviteBytes);
                sent++;
            }
            SetGatherNotice(sent > 0 ? $"{GetPlayerDisplayName(summoner.Value)} 发起了召集，已通知 {sent} 位队友（15 秒内有效）" : "已发起召集，但没有可通知的队友（其他人都在 BOSS 战中或不在房间）", 6f);
            return true;
        }

        private static void HostHandleGatherRequest(byte pid)
        {
            HostStartGather(new PlayerId(pid));
        }

        private static void HostHandleGatherResponse(byte pid, GatherResponseMsg msg)
        {
            var responder = new PlayerId(pid);
            var inFight = new List<PlayerId>(4);
            HostCollectBossFightPlayers(inFight, out bool active);
            bool inBoss = inFight.Contains(responder);
            var res = _gather.TryRespond(responder, msg.InviteId, msg.Accept, Time.unscaledTime, inBoss);
            if (!res.Success)
            {
                if (res.Error == GatherError.InviteExpired) BroadcastGatherResolved(msg.InviteId, 255, false, false, 0f, 0f, GatherResolveReason.Expired);
                if (pid == 0) SetGatherNotice(res.Error == GatherError.InBossFight ? "你已在 BOSS 战中，无需响应召集" : "召集已失效");
                return;
            }
            if (PendingInvite != null && PendingInvite.InviteId == msg.InviteId) PendingInvite = null;
            if (!msg.Accept)
            {
                BroadcastGatherResolved(msg.InviteId, pid, false, false, 0f, 0f, GatherResolveReason.Declined);
                SetGatherNotice($"{GetPlayerDisplayName(pid)} 拒绝了召集");
                return;
            }
            if (!CoopWorldQuery.GetPlayerPosition(res.TargetPlayer, out var targetPos))
            {
                SetGatherNotice("找不到召集者的位置，传送失败");
                NotifyGatherTeleportFailed(pid, msg.InviteId, GatherResolveReason.Failed);
                _gather.Cancel();
                BroadcastGatherResolved(msg.InviteId, 255, false, false, 0f, 0f, GatherResolveReason.Failed);
                return;
            }
            string targetScene = PlayerSceneName(res.TargetPlayer);
            if (pid == 0)
            {
                // 房主本人响应：若目标在另一场景，先切换房主本地场景，加载完成后再传送（见 TickPendingHostTeleport）
                string localScene = LocalSceneName();
                if (!SameSceneName(localScene, targetScene))
                {
                    SetGatherNotice($"正在切换到场景 {targetScene} 后传送到 {GetPlayerDisplayName(res.TargetPlayer.Value)}……", 30f);
                    ScheduleHostTeleport(targetScene, targetPos.x, targetPos.y, isInvite: true, inviteId: msg.InviteId, goToBoss: false);
                    return;
                }
                bool teleported = CoopWorldQuery.TeleportPlayer(responder, targetPos);
                if (!teleported)
                {
                    string why = "召集传送失败：目的地没有可站立的地面（对方所在区域可能尚未在本地加载）";
                    SetGatherNotice(why, 8f);
                    _gather.Cancel();
                    BroadcastGatherResolved(msg.InviteId, 0, true, false, 0f, 0f, GatherResolveReason.Failed, targetScene);
                    return;
                }
                BroadcastGatherResolved(msg.InviteId, pid, true, true, targetPos.x, targetPos.y, GatherResolveReason.Accepted, targetScene);
                SetGatherNotice($"已传送到 {GetPlayerDisplayName(res.TargetPlayer.Value)} 的位置");
                return;
            }
            // 客人响应：把目标坐标与目标场景名发给客人，由客人在本地按需切换场景、加载完成后再传送
            try { CoopWorldQuery.TeleportPlayer(responder, targetPos); } catch (Exception) { }
            BroadcastGatherResolved(msg.InviteId, pid, true, true, targetPos.x, targetPos.y, GatherResolveReason.Accepted, targetScene);
            SetGatherNotice($"{GetPlayerDisplayName(pid)} 同意召集，正在传送到 {GetPlayerDisplayName(res.TargetPlayer.Value)} 的位置");
        }

        private static void HostHandleBossGo(byte pid)
        {
            var player = new PlayerId(pid);
            var inFight = new List<PlayerId>(4);
            HostCollectBossFightPlayers(inFight, out bool active);
            var res = _gather.TryGoToBoss(player, inFight.Contains(player), active, inFight);
            if (!res.Success)
            {
                if (pid == 0) SetGatherNotice(res.Error == GatherError.InBossFight ? "你已经在 BOSS 战中了" : (res.Error == GatherError.NoBossFight ? "当前没有进行中的 BOSS 战" : "BOSS 战中没有可传送的目标"));
                return;
            }
            if (!CoopWorldQuery.GetPlayerPosition(res.TargetPlayer, out var pos))
            {
                SetGatherNotice("找不到 BOSS 战中的队友位置");
                NotifyGatherTeleportFailed(pid, 0, GatherResolveReason.Failed);
                return;
            }
            string targetScene = PlayerSceneName(res.TargetPlayer);
            if (pid == 0)
            {
                string localScene = LocalSceneName();
                if (!SameSceneName(localScene, targetScene))
                {
                    SetGatherNotice($"正在切换到场景 {targetScene} 后前往 BOSS 战……", 30f);
                    ScheduleHostTeleport(targetScene, pos.x, pos.y, isInvite: false, inviteId: 0, goToBoss: true);
                    return;
                }
                bool tp = CoopWorldQuery.TeleportPlayer(player, pos);
                if (!tp)
                {
                    SetGatherNotice("无法前往 BOSS 战：目的地没有可站立的地面（对方所在区域可能尚未在本地加载）", 8f);
                    return;
                }
                SetGatherNotice($"已前往 BOSS 战（传送到 {GetPlayerDisplayName(res.TargetPlayer.Value)} 的位置）");
            }
            else
            {
                // 客人请求前往：把目标坐标与目标场景名发给客人，由客人本地按需切换场景、加载完成后传送
                try { CoopWorldQuery.TeleportPlayer(player, pos); } catch (Exception) { }
                _hostSession?.SendControl(pid, new GatherResolvedMsg
                {
                    InviteId = 0, Responder = pid, Accepted = true, Teleported = true, X = pos.x, Y = pos.y,
                    Reason = GatherResolveReason.GoToBoss, SceneName = targetScene
                }.Encode());
                SetGatherNotice($"{GetPlayerDisplayName(pid)} 正在前往 BOSS 战（目标 {GetPlayerDisplayName(res.TargetPlayer.Value)}）");
            }
        }

        // ---- 界面按钮入口 ----

        /// <summary>房主在大厅切换房间规则（如“全员共同剧情”）后调用，更新 HostSession 规则。</summary>
        /// <summary>本地设置变更（如“剧情与房主同步”开关）实时应用到当前客人会话（无需重进房间）。</summary>
        public static void OnLocalSettingsChanged()
        {
            try { if (_clientGame != null) _clientGame.SyncStoryEnabled = InariOnlinePlugin.Cfg.SyncStoryWithHost.Value; } catch (Exception) { }
        }

        public static void UpdateHostRulesFromUi()
        {
            if (Role == LobbyRole.Host && _hostSession != null && !Busy)
            {
                var newRules = BuildRules();
                var settings = new RulesUpdateMsg { Rules = newRules }.Encode();
                if (settings.AsSpan().SequenceEqual(_localRuleSettings)) return;
                _localRuleSettings = settings;
                _hostSession.BroadcastRulesUpdate(newRules);
                CoopRuntime.Rules = newRules;
                RebuildCatchUpEngine(newRules);
                try { InariOnline.Game.Coop.CoopBalanceRuntime.RefreshAllInScene(); } catch (Exception) { }
                InariOnlinePlugin.Log.LogInfo("[Session] 房主更新房间规则并已实时下发给客人（全员共同剧情=" + (RoomCoopCutscene ? "开" : "关") + "）");
            }
        }

        public static void RequestGatherFromUi()
        {
            if (Role == LobbyRole.Host) HostStartGather(PlayerId.Host);
            else if (Role == LobbyRole.Guest && _clientSession != null)
            {
                _clientSession.SendControl(SimpleExtraMessages.GatherRequest());
                SetGatherNotice("正在向房主发送召集请求……", 3f);
            }
        }

        public static void GoToBossFromUi()
        {
            if (Role == LobbyRole.Host) HostHandleBossGo(0);
            else if (Role == LobbyRole.Guest && _clientSession != null)
            {
                _clientSession.SendControl(SimpleExtraMessages.BossGoRequest());
                SetGatherNotice("正在前往 BOSS 战……", 3f);
            }
        }

        public static void RespondInviteFromUi(bool accept)
        {
            var inv = PendingInvite;
            if (inv == null) return;
            PendingInvite = null;
            PendingInviteDeadline = 0f;
            if (Role == LobbyRole.Host) HostHandleGatherResponse(0, new GatherResponseMsg { InviteId = inv.InviteId, Accept = accept });
            else if (Role == LobbyRole.Guest && _clientSession != null)
            {
                _clientSession.SendControl(new GatherResponseMsg { InviteId = inv.InviteId, Accept = accept }.Encode());
                SetGatherNotice(accept ? "已同意召集，正在传送到召集者位置……" : "已拒绝召集", 3f);
            }
        }

        private static void TryBeginHostLoad(string sceneName)
        {
            if (_hostSession == null || _hostSession.State != SessionState.Lobby) return;
            if (_hostSession.JoinedPlayerCount == 0)
            {
                _hostBeginLoadPending = true;
                Status = "游戏已开始，等待好友通过房间连接……";
                return;
            }
            _hostBeginLoadPending = false;
            if (_hostSession.BeginLoad(sceneName, 0))
            {
                Status = "游戏已开始，正在通知好友进入游戏……";
                InariOnlinePlugin.Log.LogInfo($"[Session] 房主进入游戏场景 {sceneName}，广播 BeginLoad，等待客人 LoadComplete");
            }
        }

        public static void Poll()
        {
            CoopClientGame.PollGuestSaveCleanup();
            if (!InariOnlinePlugin.State.OnlineEntryAvailable) return;

            if (!Attached) TryAttach();
            if (!OnlineEntryReady) return;

            SteamGateway.Pump();
            CoopRemotePlayerView.Tick(); // 客人端房主镜像位置插值（每帧平滑）
            if (Role != LobbyRole.Guest || _clientGame?.HasActiveTempSave == true)
                RespawnRuleRuntime.Tick(Time.unscaledTime); // 死亡惩罚倒计时
            try { VoiceEngine.Tick(); } catch (Exception) { } // M8 语音采集/转发/解码播放
            uint combatScene = CombatSyncRuntime.GetLocalScene();
            ShurikenFxRuntime.Tick(combatScene);

            float now = Time.unscaledTime;
            if (now >= _nextRelayPoll)
            {
                _nextRelayPoll = now + 2f;
                bool ready = SteamGateway.RequestRelayAccess(out var relayText);
                RelayStatus = relayText;
                if (ready != _wasRelayReady)
                {
                    _wasRelayReady = ready;
                    InariOnlinePlugin.Log.LogInfo("[Online] 中继网络访问 " + (ready ? "就绪" : "未就绪") + "：" + relayText);
                }
            }

            if (_pendingLaunchLobbyId.HasValue && !Busy && Role == LobbyRole.None)
            {
                ulong lobbyId = _pendingLaunchLobbyId.Value;
                _pendingLaunchLobbyId = null;
                InariOnlinePlugin.Log.LogInfo("[Online] 正在处理启动参数中的 Steam 大厅邀请");
                JoinFromUi(lobbyId);
            }

            if (Role == LobbyRole.Host)
            {
                _hostSession?.SetCombatScene(combatScene);
                _hostAdapter?.Poll();
                _admission?.Tick();
                _hostSession?.Tick(Time.deltaTime);
                TickHostHandoff(now);
                if (Role != LobbyRole.Host) return;
                if (_hostAwaitingOldLeave != null || (_migratedHostAwaitingTitle && !IsMainMenuSceneLoaded())) return;
                _migratedHostAwaitingTitle = false;
                if (_outgoingHandoff == null && _hostAwaitingOldLeave == null && now >= _nextLobbyMetaMaintain)
                {
                    _nextLobbyMetaMaintain = Time.unscaledTime + 1f;
                    try { Lobby?.MaintainHostMetadata(); } catch (Exception) { }
                }
                RegisterHostPlayerIfNeeded();
                HostPollGather();
                HostPollCatchUp(Time.unscaledTime);
                HostPollCutsceneGates();
                HostPollTeamWipe();
                TickPendingHostTeleport(Time.unscaledTime);
                bool inGame = IsHostInGameScene(out var sceneName);
                if (inGame && !_hostWasInGameMode)
                {
                    InariOnlinePlugin.Log.LogInfo($"[Session] 检测到房主进入游戏模式（场景 {sceneName}），会话状态={(_hostSession != null ? _hostSession.State.ToString() : "null")}");
                    if (_hostSession != null && _hostSession.State == SessionState.Lobby) TryBeginHostLoad(sceneName);
                }
                if (!inGame && _hostWasInGameMode)
                {
                    bool hostReturnedToMenu = IsMainMenuSceneLoaded();
                    if (!hostReturnedToMenu)
                    {
                        try { var gm0 = Singleton<GameManager>.Instance; hostReturnedToMenu = gm0 != null && gm0.PlayMode == PlayMode.MenuMode; } catch (Exception) { }
                    }
                    if (hostReturnedToMenu && Lobby != null && Lobby.Role == LobbyRole.Host && _hostSession != null &&
                        (_hostSession.State == SessionState.InGame || _hostSession.State == SessionState.Loading))
                    {
                        InariOnlinePlugin.Log.LogInfo("[Session] 检测到房主退出存档回到标题：本轮结束，房间保持开放（客人回到标题页但仍留在房间）");
                        HostBroadcastSystemChat("房主结束了本轮游戏，房间保持开放");
                        try { _hostSession.SuspendSessionToLobby("房主结束了本轮游戏"); } catch (Exception) { }
                        try { _hostGame?.ResetRound(); } catch (Exception) { }
                        _cutsceneGates.Clear();
                        _cutscenePlayedKeys.Clear();
                        try { CutsceneSync.ResetSession(); } catch (Exception) { }
                        ResetGatherState();
                        ClearCatchUpUi();
                        _hostBeginLoadPending = false;
                        Status = "房主已退出游戏，房间保持开放；再次开始游戏时好友可重新进入";
                    }
                }
                _hostWasInGameMode = inGame;
                bool inHostScene = IsHostInGameScene(out var hostScene);
                if (_hostBeginLoadPending && _hostSession != null && _hostSession.State == SessionState.Lobby && _hostSession.JoinedPlayerCount > 0 && inHostScene)
                {
                    TryBeginHostLoad(hostScene);
                }
            }
            else if (Role == LobbyRole.Guest)
            {
                if (_pendingHostGoneReason != null)
                {
                    string reason = _pendingHostGoneReason;
                    _pendingHostGoneReason = null;
                    HandleHostGone(reason);
                }
                TickGuestHandoff(now);
                if (Role != LobbyRole.Guest) return;
                if (!_migrationWaiting && _joinApprovalWaiting)
                {
                    if (now >= _joinApprovalStartedAt + LobbyAdmission.ApprovalSeconds + 3f)
                    {
                        LeaveFromUi("加入申请已过期，请重新申请");
                        return;
                    }
                    if (_joinApprovalRetryAt > 0f && now >= _joinApprovalRetryAt)
                    {
                        _joinApprovalRetryAt = 0f;
                        StartClientTunnel(isRetry: true);
                    }
                }
                if (!_joinApprovalWaiting && !_migrationWaiting && _clientRetryAt > 0f && now >= _clientRetryAt)
                {
                    _clientRetryAt = 0f;
                    StartClientTunnel(isRetry: true);
                }
                if (!_migrationWaiting && _clientPump != null && !_clientTunnelTimedOut && !TunnelReady && now - _clientTunnelStartedAt > 8f)
                {
                    _clientTunnelTimedOut = true;
                    _clientAdapter?.DisconnectPeer(ClientSession.HostPeerId, DisconnectReasonCode.Timeout);
                    _clientPump.Close();
                    TryScheduleClientRetry("timeout");
                }
                _clientPump?.Poll();
                _clientSession?.SetCombatScene(combatScene);
                _clientTransport?.Poll();
                _clientSession?.Tick(Time.deltaTime);
                if (_clientSession?.State == SessionState.Loading || _clientSession?.State == SessionState.InGame)
                    _clientGame?.TickSaveEntry();
                bool hasTempSave = _clientGame?.HasActiveTempSave == true;
                if (hasTempSave) TickPendingGuestTeleport(Time.unscaledTime);
                else _pendingGuestTp.Active = false;
                if (!string.IsNullOrEmpty(_pendingRemoteCutsceneKey))
                {
                    if (Time.unscaledTime > _pendingRemoteCutsceneUntil)
                    {
                        InariOnlinePlugin.Log.LogWarning($"[Cutscene] 等待本地场景就绪超时，未补播剧情 {_pendingRemoteCutsceneKey}");
                        _pendingRemoteCutsceneKey = null;
                    }
                    else if (hasTempSave && CutsceneSync.PlayRemote(_pendingRemoteCutsceneKey, pendingRetry: true))
                    {
                        InariOnlinePlugin.Log.LogInfo($"[Cutscene] 场景就绪后已补播房主同步剧情 {_pendingRemoteCutsceneKey}");
                        _pendingRemoteCutsceneKey = null;
                    }
                }
                // 客人在场状态上报：进入关卡 / 退出存档回标题（会话仍是 InGame，但房主需要据此显示/移除客人克隆角色）
                if (_clientSession != null && _clientSession.State == SessionState.InGame && _clientGame != null)
                {
                    bool inGameMode = hasTempSave && IsLocalInGameMode();
                    if (inGameMode != _guestPresenceInGame)
                    {
                        _guestPresenceInGame = inGameMode;
                        try { _clientSession.SendControl(new PlayerPresenceMsg { InGame = inGameMode }.Encode()); } catch (Exception) { }
                        InariOnlinePlugin.Log.LogInfo($"[Presence] 客人上报：{(inGameMode ? "已进入临时存档" : "未处于联机关卡")}");
                    }
                }
                // 客人自身角色的权威姿态/动画状态上报（30Hz）：房主端据此驱动客人显示代理（位置平滑插值 + 状态动画）
                if (_clientSession != null && _clientSession.State == SessionState.InGame && hasTempSave && Time.unscaledTime >= _nextAvatarSendAt)
                {
                    _nextAvatarSendAt = Time.unscaledTime + 1f / 30f;
                    try
                    {
                        var avatar = _clientGame.BuildAvatarState(unchecked(++_avatarSeq));
                        if (avatar != null) _clientSession.SendCombatAvatar(avatar);
                    }
                    catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[Avatar] 上报姿态异常：" + ex.Message); }
                }
                if (PendingInvite != null && Time.unscaledTime > PendingInviteDeadline) { PendingInvite = null; PendingInviteDeadline = 0f; }
                if (_guestAutoLeaveAt > 0f && Time.unscaledTime >= _guestAutoLeaveAt)
                {
                    _guestAutoLeaveAt = 0f;
                    LeaveFromUi(_guestAutoLeaveStatus);
                }
                if (!_migrationWaiting && now >= _nextOwnerCheck && Lobby != null && Lobby.CurrentLobbyId != 0)
                {
                    _nextOwnerCheck = now + 2f;
                    if (Lobby.HostDepartureConfirmed())
                    {
                        if (++_hostLostChecks >= 2) HandleHostGone("房主已离开大厅或 Steam 所有权已变化");
                    }
                    else _hostLostChecks = 0;
                }
            }
        }

        private static void TryAttach()
        {
            if (!SteamGateway.IsReady()) return;
            var state = InariOnlinePlugin.State;
            if (state.Fingerprint == null) return;
            try
            {
                SteamGateway.LogSink = msg => InariOnlinePlugin.Log.LogInfo(msg);
                InariOnline.Game.Coop.EntitySyncRuntime.Log = msg => InariOnlinePlugin.Log.LogInfo(msg);
                InariOnline.Game.Coop.EntitySyncRuntime.OnHostEntitySpawned = spawn =>
                {
                    try { _hostSession?.BroadcastSpawn(spawn); } catch (Exception) { }
                };
                InariOnline.Game.Coop.EntitySyncRuntime.OnHostEntityDespawned = (id, reason) =>
                {
                    try { _hostSession?.BroadcastDespawn(new EntityDespawnMsg { EntityId = id, Reason = reason }); } catch (Exception) { }
                };
                Lobby = new SteamLobbyService(state.Fingerprint.ShortTag);
                Lobby.InviteJoinRequested += OnInviteJoinRequested;
                Lobby.MemberDeparted += OnSteamMemberDeparted;
                _personaCallback = Callback<PersonaStateChange_t>.Create(OnPersonaStateChanged);
                SteamGateway.RequestRelayAccess(out var relayText);
                RelayStatus = relayText;
                Status = "Steam 已就绪";
                InariOnlinePlugin.Log.LogInfo($"[Online] Steam 已附着：appId={SteamGateway.AppId} overlay={SteamGateway.IsOverlayEnabled} relay={relayText}");
                Attached = true;
                ParseLaunchArgsOnce();
            }
            catch (Exception ex)
            {
                DisposeLobby();
                Status = "Steam 附着失败：" + ex.Message;
                InariOnlinePlugin.Log.LogError("[Online] Steam 附着失败：" + ex);
            }
        }

        private static void RegisterHostPlayerIfNeeded()
        {
            if (CoopRuntime.Players.HostEntity != null) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var entity = gm != null && gm.PlayerStateMachine != null ? gm.PlayerStateMachine.Entity : null;
                if (entity != null)
                {
                    CoopRuntime.Players.RegisterHost(entity);
                    InariOnlinePlugin.Log.LogInfo("[Online] 已登记房主玩家实体用于记号归属判定");
                }
            }
            catch (Exception)
            {
            }
        }

        private static void OnInviteJoinRequested(ulong lobbyId)
        {
            if (!OnlineEntryReady) return;
            if (_kickedLobbyId != 0 && lobbyId == _kickedLobbyId)
            {
                // 房主重新邀请：解除本地“已踢出”拦截
                _kickedLobbyId = 0;
                InariOnlinePlugin.Log.LogInfo($"[Lobby] 收到该房间房主的新邀请，解除踢出拦截 lobby={lobbyId}");
            }
            if (Busy) return;
            if (Lobby != null && Lobby.Role != LobbyRole.None)
            {
                InariOnlinePlugin.Log.LogInfo("[Online] 已在会话中，忽略邀请加入请求");
                return;
            }
            JoinFromUi(lobbyId);
        }

        // ------------------------------------------------------------------ UI 入口（fire-and-forget，内部捕获所有异常）

        public static async void HostFromUi()
        {
            if (!OnlineEntryReady || Busy || Role != LobbyRole.None) return;
            Busy = true;
            try
            {
                LeaveLocalSession();
                LastInviteMessage = string.Empty;
                Status = "正在创建大厅…";
                ulong id = 0;
                Exception lastError = null;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    if (!OnlineEntryReady) return;
                    try
                    {
                        id = await Lobby.HostAsync(InariOnlinePlugin.Cfg.MaxPlayers.Value, publicLobby: _roomIsPublic, allowLateJoin: true, roomPassword: _roomPassword);
                        lastError = null;
                        break;
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                        if (attempt == 0 && ex.Message != null && ex.Message.Contains("无法连接 Steam 服务器"))
                        {
                            Status = "Steam 连接不稳定，2 秒后自动重试……";
                            InariOnlinePlugin.Log.LogWarning("[Online] 创建大厅 NoConnection，2 秒后自动重试一次");
                            await Task.Delay(2000);
                            continue;
                        }
                        break;
                    }
                }
                if (lastError != null) throw lastError;
                if (!OnlineEntryReady) return;
                try
                {
                    StartHostTunnel();
                    if (!Lobby.OpenHostedLobby()) throw new InvalidOperationException("无法开放大厅加入入口");
                    Status = $"大厅已就绪（{Lobby.MaxPlayers} 人合作）：{id}";
                }
                catch (Exception ex)
                {
                    Lobby?.Leave();
                    LeaveLocalSession();
                    Status = "P2P 监听初始化失败：" + ex.Message;
                    InariOnlinePlugin.Log.LogError("[Online] StartHostTunnel 失败：" + ex);
                }
            }
            catch (Exception ex)
            {
                Status = "创建大厅失败：" + ex.Message;
                InariOnlinePlugin.Log.LogWarning("[Online] HostFromUi：" + ex.Message);
                if (Lobby != null && Lobby.Role == LobbyRole.None) LeaveLocalSession();
            }
            finally { Busy = false; }
        }

        public static async void SearchFromUi()
        {
            if (!OnlineEntryReady || Busy) return;
            Busy = true;
            try
            {
                Status = "正在搜索大厅…";
                var list = await Lobby.SearchAsync();
                SearchResults = list;
                Status = list.Count == 0 ? "没有找到可加入的大厅" : $"找到 {list.Count} 个大厅";
            }
            catch (Exception ex)
            {
                Status = "搜索失败：" + ex.Message;
                InariOnlinePlugin.Log.LogWarning("[Online] SearchFromUi：" + ex.Message);
            }
            finally { Busy = false; }
        }

        public static async void JoinFromUi(ulong lobbyId, string password = null)
        {
            if (!OnlineEntryReady || Busy) return;
            if (Lobby.Role != LobbyRole.None)
            {
                Status = "已在会话中，请先离开";
                return;
            }
            _joinApprovalWaiting = false;
            Busy = true;
            try
            {
                LeaveLocalSession();
                Status = $"正在加入大厅 {lobbyId}…";
                await Lobby.JoinAsync(lobbyId, password);
                if (OnlineEntryReady && Lobby.Role == LobbyRole.Guest)
                {
                    if (_kickedLobbyId != 0 && lobbyId != _kickedLobbyId) _kickedLobbyId = 0;
                    _joinAttemptId = NewNonce();
                    Status = "已进入大厅，正在与房主建立 P2P 隧道…";
                    StartClientTunnel();
                }
            }
            catch (Exception ex)
            {
                Status = "加入失败：" + ex.Message;
                InariOnlinePlugin.Log.LogWarning("[Online] JoinFromUi：" + ex.Message);
                if (Lobby != null && Lobby.Role == LobbyRole.None) LeaveLocalSession();
                string msg = ex.Message ?? string.Empty;
                if (msg.Contains("密码"))
                {
                    // 房间需要密码或密码错误：弹出密码输入框，输入后重试加入
                    try { JoinPasswordPrompt?.Invoke(lobbyId, msg); } catch (Exception) { }
                }
            }
            finally { Busy = false; }
        }

        public static void InviteFromUi()
        {
            if (!OnlineEntryReady || Lobby.Role != LobbyRole.Host) return;
            Lobby.OpenInviteDialog();
            if (!SteamGateway.IsOverlayEnabled) Status = "Steam 覆盖层未启用：请用“复制大厅 ID”发给好友";
        }

        public static void SetReadyFromUi(bool ready)
        {
            Lobby?.SetMyReady(ready);
        }

        public static void LeaveFromUi(string statusOverride = null)
        {
            if (Role == LobbyRole.Host)
            {
                if (BeginHostHandoff(statusOverride)) return;
                HostNotifyClose("房主关闭了房间");
            }
            else if (Role == LobbyRole.Guest)
            {
                // 客人离开房间（无论被踢/房主离开/主动离开）时若还在存档内，先退出存档回到主菜单，并清理临时存档
                try { _clientGame?.ExitSaveToMainMenu(); } catch (Exception) { }
            }
            try
            {
                Lobby?.Leave();
            }
            catch (Exception ex)
            {
                InariOnlinePlugin.Log.LogWarning("[Online] Leave：" + ex.Message);
            }
            LeaveLocalSession();
            Status = statusOverride ?? "已离开大厅";
        }

        private static bool BeginHostHandoff(string leaveStatus)
        {
            if (_outgoingHandoff != null || _hostAwaitingOldLeave != null) return true;
            var candidate = _hostSession?.FindMigrationCandidate(Lobby.IsMember);
            if (candidate == null) return false;
            try
            {
                if (!Lobby.TryCreateHandoff(candidate.SteamId, _admission.GetKickedSteamIds(), _hostSession.Rules, out _outgoingHandoff))
                {
                    Status = "无法保存房间准入策略，房主仍在房间";
                    return true;
                }
                Busy = true;
                _admission.Paused = true;
                _handoffLeaveStatus = leaveStatus;
                _handoffDeadline = Time.unscaledTime + 8f;
                _handoffRetryAt = 0f;
                _transferRequested = false;
                _handoffAborting = !Lobby.PrepareHandoff(_outgoingHandoff);
                if (!_handoffAborting) _hostSession.NotifyHostMigrating(_outgoingHandoff.Successor, _outgoingHandoff.PlanDigest);
                Status = _handoffAborting ? "房主移交准备失败，正在恢复房间" : $"正在等待 P{candidate.PlayerId} 确认接管…";
            }
            catch (Exception ex)
            {
                _handoffAborting = true;
                Status = "房主移交准备失败，房主仍在房间";
                InariOnlinePlugin.Log.LogWarning("[Migration] 准备移交失败：" + ex.Message);
            }
            return true;
        }

        private static void TickHostHandoff(float now)
        {
            if (_outgoingHandoff == null && _hostAwaitingOldLeave == null) return;
            if (now < _handoffRetryAt) return;
            _handoffRetryAt = now + 0.25f;
            try
            {
                if (_hostAwaitingOldLeave != null)
                {
                    if (!Lobby.IsMember(SteamGateway.LocalSteamId) || Lobby.IsMember(_hostAwaitingOldLeave.OldHost)) return;
                    if (_hostAwaitingOldLeave.WasJoinable && !Lobby.OpenHostedLobby())
                    {
                        Status = "已接管房间，正在重试开放加入入口";
                        return;
                    }
                    _hostAwaitingOldLeave = null;
                    Busy = false;
                    Status = "你已成为新房主，等待好友重新连接";
                    return;
                }

                var handoff = _outgoingHandoff;
                if (Lobby.ConfirmHandoff(handoff))
                {
                    Lobby.LeaveForMigration();
                    string result = _handoffLeaveStatus ?? "已离开房间，房主已移交";
                    LeaveLocalSession();
                    Busy = false;
                    Status = result;
                    return;
                }

                ulong owner = Lobby.GetCurrentOwnerSteamId();
                if (owner != handoff.OldHost)
                {
                    if (now >= _handoffDeadline) Status = "房主移交尚未确认，旧房主继续留在房间";
                    return;
                }

                string response = Lobby.HandoffResponse(handoff);
                bool candidateConnected = _hostPump.TryGetPlayerIdBySteam(handoff.Successor, out var slot) &&
                    _hostSession.TryGetPeer(slot.Value, out var peer) && peer.Connected && peer.Joined && peer.SteamId == handoff.Successor;
                if (_handoffAborting || now >= _handoffDeadline || response == "!" + handoff.ReadyValue ||
                    (!_transferRequested && !candidateConnected))
                {
                    _handoffAborting = true;
                    if (!Lobby.RestoreHandoff(handoff))
                    {
                        Status = "房主移交失败，正在重试恢复房间入口";
                        return;
                    }
                    _outgoingHandoff = null;
                    _admission.Paused = false;
                    Busy = false;
                    Status = "房主移交失败，原房主已恢复房间";
                    return;
                }
                if (_transferRequested || response != handoff.ReadyValue) return;
                _transferRequested = Lobby.TransferLobbyOwnership(handoff);
                _handoffAborting = !_transferRequested;
                _handoffDeadline = now + 12f;
                Status = _transferRequested ? "正在确认 Steam 所有权并等待新房主监听…" : "Steam 拒绝转交所有权，正在恢复房间";
            }
            catch (Exception ex)
            {
                Status = "房主移交遇到错误，房主仍在房间";
                InariOnlinePlugin.Log.LogWarning("[Migration] 移交处理失败：" + ex.Message);
                _handoffRetryAt = now + 1f;
            }
        }

        private static void HostNotifyClose(string message)
        {
            try
            {
                if (_hostSession != null && _hostSession.State != SessionState.Closed)
                {
                    _hostSession.EndSession(message ?? "房主关闭了房间");
                    _hostTransport?.Poll();
                    _hostTransport?.Poll();
                    InariOnlinePlugin.Log.LogInfo($"[Session] 房主关闭房间，已向客人发送 SessionEnd：{message}");
                }
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[Session] 发送 SessionEnd 失败：" + ex.Message); }
        }

        // ------------------------------------------------------------------ 房主迁移（客人侧 / 新房主侧）

        private static bool HandleHostGone(string reason)
        {
            if (_migrationWaiting || Lobby?.HostDepartureConfirmed() != true) return false;
            _migrationWaiting = true;
            _migrationDeadline = Time.unscaledTime + 15f;
            _clientRetryAt = 0f;
            _clientRetryScheduled = false;
            if (_guestHandoff == null)
            {
                try { Lobby.CloseEntryAfterHostLoss(); }
                catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[Migration] 无法关闭遗留大厅入口：" + ex.Message); }
            }
            Status = "已确认原房主离开或移交，正在等待新房主就绪…";
            InariOnlinePlugin.Log.LogInfo("[Migration] " + reason);
            return true;
        }

        private static void TickGuestHandoff(float now)
        {
            if (now < _nextGuestHandoffPoll) return;
            _nextGuestHandoffPoll = now + 0.25f;
            try
            {
                if (Lobby.TryReadHandoff(out var handoff) && IsAuthorizedHandoff(handoff))
                {
                    bool selected = handoff.Successor == SteamGateway.LocalSteamId && _joinedHostNonce == handoff.OldNonce;
                    if (_guestHandoff?.NewNonce != handoff.NewNonce)
                    {
                        _guestHandoff = handoff;
                        _guestHandoffFailed = false;
                        if (selected) Lobby.RespondToHandoff(handoff, ready: true);
                    }
                    if (Lobby.GetCurrentOwnerSteamId() == SteamGateway.LocalSteamId)
                    {
                        if (selected && !_guestHandoffFailed) BecomeMigratedHost(handoff, now);
                        else if (now >= _handoffRetryAt)
                        {
                            _handoffRetryAt = now + 1f;
                            Lobby.ReturnHandoffOwnership(handoff);
                        }
                    }
                    else if (_joinedHostNonce == handoff.OldNonce && Lobby.FollowHandoff(handoff))
                    {
                        ResetGuestForHandoff();
                        _joinAttemptId = NewNonce();
                        _guestHandoff = null;
                        _hostHandoffNotice = null;
                        _migrationWaiting = false;
                        _migrationReconnectDeadline = now + 25f;
                        Status = "新房主已就绪，正在重新连接…";
                        StartClientTunnel();
                    }
                }
                else if (_guestHandoff != null && !Lobby.HandoffStillPublished(_guestHandoff) && !Lobby.HostDepartureConfirmed())
                {
                    bool reconnect = _guestHandoffFailed || _clientSession == null || _clientSession.State == SessionState.Closed;
                    _guestHandoff = null;
                    _hostHandoffNotice = null;
                    _guestHandoffFailed = false;
                    _migrationWaiting = false;
                    Status = "房主移交已取消，原房间继续开放";
                    if (reconnect && _guestAutoLeaveAt == 0f && !_joinApprovalWaiting) StartClientTunnel(isRetry: true);
                }
            }
            catch (Exception ex)
            {
                InariOnlinePlugin.Log.LogWarning("[Migration] 无法确认移交状态：" + ex.Message);
            }
            if (Role != LobbyRole.Guest) return;
            if (_migrationWaiting && now >= _migrationDeadline)
            {
                // A failed successor keeps trying to return ownership while the old host is still here.
                if (_guestHandoffFailed && _guestHandoff != null && Lobby.IsMember(_guestHandoff.OldHost))
                {
                    Status = "接管失败，正在将大厅所有权交还原房主";
                    return;
                }
                LeaveFromUi("房主迁移失败：未收到已确认的新房主，已离开房间");
            }
            else if (_migrationReconnectDeadline > 0f && now >= _migrationReconnectDeadline)
                LeaveFromUi("房主已移交，重新连接新房主超时，已离开房间");
        }

        private static bool IsAuthorizedHandoff(LobbyHandoff handoff) => _guestHandoff?.Encoded == handoff.Encoded ||
            handoff.MatchesNotice(_hostHandoffNotice) || Lobby.IsHandoffPreparedByOldOwner(handoff);

        private static void ResetGuestForHandoff()
        {
            try { _clientGame?.ExitSaveToMainMenu(); } catch (Exception) { }
            DisposeClientTunnel();
            RespawnRuleRuntime.ClearPending();
            RespawnRuleRuntime.LocalCheckpointActivated = null;
            CoopRuntime.ResetSession();
            ClearCatchUpUi();
            _joinApprovalWaiting = false;
            _joinApprovalRetryAt = 0f;
            _clientRetryAt = 0f;
            _clientRetryScheduled = false;
            _hostLostChecks = 0;
        }

        private static void BecomeMigratedHost(LobbyHandoff handoff, float now)
        {
            bool awaitingTitle = _clientGame?.HasActiveTempSave == true;
            ResetGuestForHandoff();
            try
            {
                StartHostTunnel(handoff);
                if (!Lobby.CommitHandoff(handoff)) throw new InvalidOperationException("Steam 拒绝发布新房主元数据");
                _roomIsPublic = Lobby.IsPublicLobby;
                _roomPassword = string.Empty;
                _hostAwaitingOldLeave = handoff;
                _migratedHostAwaitingTitle = awaitingTitle;
                _guestHandoff = null;
                _hostHandoffNotice = null;
                _migrationWaiting = false;
                Busy = true;
                _handoffRetryAt = 0f;
                Status = "接管已就绪，等待原房主离开…";
            }
            catch (Exception ex)
            {
                DisposeHostTunnel();
                CoopRuntime.ResetSession();
                _guestHandoffFailed = true;
                _migrationWaiting = true;
                _migrationDeadline = now + 15f;
                _handoffRetryAt = now;
                Status = "接管失败，正在将大厅所有权交还原房主";
                InariOnlinePlugin.Log.LogWarning("[Migration] 接管失败：" + ex.Message);
                Lobby.RespondToHandoff(handoff, ready: false);
                Lobby.ReturnHandoffOwnership(handoff);
            }
        }

        // ------------------------------------------------------------------ 房主隧道

        private static void StartHostTunnel(LobbyHandoff handoff = null)
        {
            DisposeHostTunnel();
            var fp = InariOnlinePlugin.State.Fingerprint;
            _snsListener = new SteamSnsListener(forceRelay: InariOnlinePlugin.Cfg.ForceRelay.Value);
            if (!_snsListener.CreateListenSocket()) throw new InvalidOperationException("CreateListenSocketP2P failed");

            _admission = new LobbyAdmission(() => Time.unscaledTime, Lobby.IsMember, handoff?.PasswordProof ?? Lobby.PasswordProof, handoff?.Kicked);
            _admission.Requested += request =>
            {
                string name = SteamGateway.GetPersonaName(request.SteamId);
                Status = $"【加入申请】{name} 请求重新加入房间（按 Y 同意 / N 拒绝，10 秒内有效）";
            };
            _hostPump = new HostPump(_snsListener, new LobbyValidator(Lobby, _admission), Lobby.MaxPlayers);
            _hostPump.PeerOpened += OnHostPeerOpened;
            _hostPump.PeerClosed += OnHostPeerClosed;
            _hostPump.HandshakeRejected += (steamId, reason) => InariOnlinePlugin.Log.LogWarning($"[Tunnel] 拒绝 {steamId} 的隧道握手：{reason}");

            _hostTransport = new LiteNetTransport();
            _hostTransport.StartHost(_hostPump);
            _hostPump.AttachLiteNet(new IPEndPoint(IPAddress.Loopback, _hostTransport.LocalPort));

            CoopRuntime.ResetSession();
            CoopRuntime.Role = CoopNetRole.Host;
            RespawnRuleRuntime.ResetForSession();
            RespawnRuleRuntime.LocalCheckpointActivated = pid =>
            {
                var rp = new RespawnActivatedMsg
                {
                    PlayerId = 0, Index = (ushort)Mathf.Clamp(RespawnRuleRuntime.LocalCheckpointIndex, 0, 65535),
                    X = RespawnRuleRuntime.LastCheckpointX, Y = RespawnRuleRuntime.LastCheckpointY,
                    SceneName = RespawnRuleRuntime.LastCheckpointScene ?? string.Empty
                };
                HostRecordCheckpoint(0, rp, Time.unscaledTime);
                InariOnlinePlugin.Log.LogInfo($"[Rules] 房主本地激活新重生点（index={rp.Index}），广播给客人");
                HostBroadcastRespawnActivated(rp);
            };

            // 会话层（M4）：隧道之上跑 Join/Ready/Load/StartSession + 输入/快照/事件/基线
            _hostAdapter = new HostPacketAdapter(_hostTransport, _hostPump);
            _hostGame = new CoopHostGame(HostVoiceSteamId);
            var localRules = BuildRules();
            localRules.MaxPlayers = (byte)Lobby.MaxPlayers;
            _localRuleSettings = new RulesUpdateMsg { Rules = localRules }.Encode();
            var options = new HostOptions
            {
                MaxPlayers = (byte)Lobby.MaxPlayers,
                TickRate = 60,
                SnapshotHz = 20,
                GameBuildHash = BuildHashFromTag(fp.ShortTag),
                Rules = handoff?.Rules ?? localRules,
                CombatClockMs = CombatClockMs,
                CombatAttackPower = HostCombatAttackPower,
                Admission = _admission
            };
            _hostSession = new HostSession(_hostAdapter, _hostGame, options);
            CoopRuntime.Rules = _hostSession.Rules;
            _hostWasInGameMode = false;
            _hostBeginLoadPending = false;
            _hostSession.PlayerJoined += pid =>
            {
                if (_hostSession.TryGetPeer(pid, out var peer))
                {
                    CoopRuntime.Players.BindConnection(new PlayerId(pid), peer.CombatConnection);
                    Lobby?.PublishPeerIdentity(pid, peer.SteamId);
                }
                if (VoiceAllowed)
                {
                    VoiceEngine.BindHostPeer(pid, HostVoiceSteamId(pid));
                    PublishVoiceRoster();
                }
                _catchUpEngine?.EnsurePlayer(new PlayerId(pid));
                TunnelReady = true;
                Status = $"好友已连接（{_hostSession.JoinedPlayerCount + 1}/{Lobby.MaxPlayers}）";
                InariOnlinePlugin.Log.LogInfo($"[Session] 客人 P{pid} 已加入会话（状态 {_hostSession.State}）");
                HostBroadcastSystemChat($"{GetPlayerDisplayName(pid)} 加入了房间");
                if (_hostBeginLoadPending && _hostSession.State == SessionState.Lobby && IsHostInGameScene(out var sc)) TryBeginHostLoad(sc);
            };
            _hostSession.PlayerLeft += (pid, reason) =>
            {
                var player = new PlayerId(pid);
                ulong steamId = 0;
                if (_hostSession.TryGetPeer(pid, out var peer))
                {
                    CoopRuntime.Marks.InvalidateOwner(new MarkOwner(player, peer.CombatConnection));
                    steamId = peer.SteamId;
                }
                CoopRuntime.Players.UnbindConnection(player);
                Lobby?.PublishPeerIdentity(pid, 0);
                if (VoiceEngine.RemovePeer(pid, steamId)) PublishVoiceRoster();
                _catchUpEngine?.RemovePlayer(player);
                _lastCatchUpStateSent.Remove(pid);
                _lastGatherStateSent.Remove(pid);
                _bubbleText[pid] = null;
                _bubbleUntil[pid] = 0f;
                _hostStorySyncedPeers.Remove(pid);
                _guestBossFight.Remove(pid);
                _guestSceneNames.Remove(pid);
                _guestDead.Remove(pid);
                _guestPresent.Remove(pid);
                _guestAvatarAt.Remove(pid);
                HostRecheckCutsceneGatesAfterPlayerLeft(pid);
                InariOnlinePlugin.Log.LogInfo($"[Session] 客人 P{pid} 离开会话：{reason}（状态 {_hostSession.State}）");
                HostBroadcastSystemChat($"{GetPlayerDisplayName(pid)} 离开了房间");
                TunnelReady = _hostSession.JoinedPlayerCount > 0;
                Status = _hostSession.JoinedPlayerCount > 0 ? $"房间内还有 {_hostSession.JoinedPlayerCount} 位好友" : "等待好友加入……";
            };
            _hostSession.StateChanged += st =>
            {
                if (st != SessionState.InGame) ClearCombatRound();
                if (st == SessionState.Loading) StartVoiceRound();
                else if (st == SessionState.Lobby || st == SessionState.Closed) VoiceEngine.EndRound();
                InariOnlinePlugin.Log.LogInfo($"[Session] 房主会话状态 -> {st}");
                if (st == SessionState.Loading || st == SessionState.Lobby) _hostStorySyncedPeers.Clear(); // 新一轮/回到房间：允许重新发送一次剧情同步
                if (st == SessionState.Loading) { Status = "游戏已开始，等待好友进入游戏……"; HostBroadcastSystemChat("房主开始了游戏"); }
                else if (st == SessionState.InGame) { Status = "游戏进行中：好友角色已进入你的世界（输入同步）"; HostBroadcastSystemChat("全员已进入游戏，合作开始！"); try { InariOnline.Game.Coop.CoopBalanceRuntime.RefreshAllInScene(); } catch (Exception) { } }
                else if (st == SessionState.Lobby) { Status = "房间开放中：等待房主再次开始游戏，好友仍在房间内"; }
            };
            _hostSession.BaselineSent += (pid, id) =>
            {
                InariOnlinePlugin.Log.LogInfo($"[Session] 已向 P{pid} 下发基线 #{id}");
                // 剧情同步只在客人加入房间/开局时发送一次：房主当前场景、重生点、已播放过的剧情记录。
                // 重发基线（StateSyncRequest，例如客人死亡重开/加载卡顿）不再重发剧情同步，避免覆盖客人本地进度/重生点。
                if (_hostGame != null && _hostSession != null && _hostSession.State == SessionState.InGame)
                {
                    if (!_hostStorySyncedPeers.Add(pid))
                    {
                        InariOnlinePlugin.Log.LogInfo($"[StorySync] 本轮已向 P{pid} 发送过剧情同步，重发基线不重复发送");
                        return;
                    }
                    try
                    {
                        var story = _hostGame.BuildStorySync();
                        _hostSession.SendControl(pid, story.Encode());
                        InariOnlinePlugin.Log.LogInfo($"[StorySync] 已向 P{pid} 发送剧情同步：场景={story.Scene} 重生点=({story.SpawnX:0.0},{story.SpawnY:0.0}) 已过剧情记录={story.PlayedKeys.Length} 条");
                    }
                    catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[StorySync] 发送剧情同步失败：" + ex.Message); }
                }
            };
            _hostSession.GatherRequested += pid => HostHandleGatherRequest(pid);
            _hostSession.GatherResponded += (pid, msg) => HostHandleGatherResponse(pid, msg);
            _hostSession.BossGoRequested += pid => HostHandleBossGo(pid);
            _hostSession.ChatSendRequested += (pid, msg) => HostAcceptChat(pid, msg != null ? msg.Text : string.Empty);
            _hostSession.CutsceneTriggerReceived += (pid, msg) => HostHandleCutsceneTrigger(pid, msg);
            _hostSession.PlayerPresenceReceived += (pid, inGame) =>
            {
                InariOnlinePlugin.Log.LogInfo($"[Presence] 客人 P{pid} {(inGame ? "进入游戏" : "退出存档回到标题")}");
                _guestPresent[pid] = inGame;
                try { _hostGame?.SetPlayerPresent(pid, inGame); } catch (Exception) { }
            };
            _hostSession.RespawnPointActivatedReceived += (pid, msg) =>
            {
                InariOnlinePlugin.Log.LogInfo($"[Rules] 房主收到客人 P{pid} 激活新重生点（index={msg.Index}），重置惩罚计数并转发");
                HostRecordCheckpoint(pid, msg, Time.unscaledTime);
                RespawnRuleRuntime.OnRemoteCheckpointActivated(pid);
                msg.PlayerId = pid;
                HostBroadcastRespawnActivated(msg, skipPid: pid);
            };
            _hostSession.CatchUpRequested += pid => HostHandleCatchUpRequest(pid);
            _hostSession.CombatAttackReceived += CombatSyncRuntime.ApplyGuestAttack;
            _hostSession.VoicePacketReceived += (pid, data) => VoiceEngine.OnHostVoiceFromGuest(pid, data);
            _hostSession.ShurikenFxReceived += (pid, msg) => ShurikenFxRuntime.ApplyRemoteFx(msg);
            ShurikenFxRuntime.OnLocalFx = (scene, msg) =>
            {
                _hostSession?.SetCombatScene(scene);
                _hostSession?.SendShurikenFx(scene, msg);
            };
            VoiceEngine.SetHooks(null, (skip, data, len) =>
            {
                try { _hostSession?.BroadcastVoiceExcept(skip, data, 0, len); } catch (Exception) { }
            });
            CombatSyncRuntime.GetHostCombatPose = (pid, scene) =>
                _hostSession != null && _hostSession.TryGetCombatPose(pid, scene, out var pose) ? pose : null;
            CombatSyncRuntime.OnHostSendHurt = (pid, scene, hurt) =>
            {
                _hostSession?.SetCombatScene(scene);
                return _hostSession?.SendPlayerHurt(pid, scene, hurt) == true;
            };
            _hostSession.AvatarStateReceived += (pid, msg) =>
            {
                try { PlayerCloneService.ApplyAvatarState(pid, msg); }
                catch (Exception ex) { InariOnlinePlugin.Log.LogWarning($"[Avatar] 应用客人 P{pid} 姿态异常：{ex.Message}"); }
                if (msg != null && msg.Flags != 0)
                {
                    // 只看非标题/加载中的有效姿态包；阵亡观战/等待复活期间即使场景哈希暂时为 0 也保留 FlagDead，由 FlagDead 位单独维护
                    _guestDead[pid] = (msg.Flags & AvatarStateUtil.FlagDead) != 0;
                    _guestAvatarAt[pid] = Time.unscaledTime;
                }
                bool inBoss = msg != null && (msg.Flags & AvatarStateUtil.FlagInBossFight) != 0;
                if (!_guestBossFight.TryGetValue(pid, out var prevBoss) || prevBoss != inBoss)
                {
                    _guestBossFight[pid] = inBoss;
                    InariOnlinePlugin.Log.LogInfo($"[Gather] 客人 P{pid} 上报 BOSS 战状态：{(inBoss ? "在 BOSS 战中" : "不在 BOSS 战中")}");
                }
                if (msg != null && (msg.Flags & AvatarStateUtil.FlagVisible) != 0 && !string.IsNullOrEmpty(msg.SceneName))
                    _guestSceneNames[pid] = msg.SceneName;
            };
            CutsceneSync.LocalCutscenePlayed = OnLocalCutscenePlayed;
            ResetGatherState();
            ResetChatState();
            AddLocalSystemChat("房间已创建，等待好友加入");
            InitCatchUpEngine();

            TunnelReady = false;
            TunnelInfo = $"HostPump 监听中 · LNL 回环端口 {_hostTransport.LocalPort}";
            InariOnlinePlugin.Log.LogInfo($"[Tunnel] 房主隧道已启动：SNS 监听 socket={_snsListener.ListenSocket.m_HSteamListenSocket}，LNL 回环端口={_hostTransport.LocalPort}");
        }

        private static void OnHostPeerOpened(PlayerIdValue player, ulong steamId)
        {
            InariOnlinePlugin.Log.LogInfo($"[Tunnel] 客人 P{player.Value}（SteamID {steamId}）通过隧道握手，等待 LiteNetLib 连接…");
            Status = $"玩家 P{player.Value} 正在接入…";
        }

        private static void OnHostPeerClosed(PlayerIdValue player, ulong steamId, string reason)
        {
            InariOnlinePlugin.Log.LogInfo($"[Tunnel] 客人 P{player.Value}（SteamID {steamId}）隧道关闭：{reason}");
        }

        private static void OnSteamMemberDeparted(ulong steamId)
        {
            if (Role != LobbyRole.Host) return;
            _admission?.MemberLeft(steamId);
            _hostPump?.MemberLeft(steamId);
            _hostGame?.ForgetReconnectPosition(steamId);
        }

        private static void StartVoiceRound()
        {
            VoiceEngine.EndRound();
            VoiceEngine.BindHostPeer(0, HostVoiceSteamId(0));
            _hostSession.GetJoinedPlayerIds(_voiceJoinedScratch);
            foreach (byte id in _voiceJoinedScratch) VoiceEngine.BindHostPeer(id, HostVoiceSteamId(id));
            PublishVoiceRoster();
        }

        private static void PublishVoiceRoster()
        {
            if (!VoiceAllowed || _hostSession == null) return;
            var data = VoiceEngine.GetRoster().Encode();
            _hostSession.GetJoinedPlayerIds(_voiceJoinedScratch);
            foreach (byte id in _voiceJoinedScratch)
            {
                try { _hostSession.SendControl(id, data); }
                catch (Exception ex) { InariOnlinePlugin.Log?.LogWarning($"[Voice] 发送 P{id} 的语音成员表失败：{ex.Message}"); }
            }
        }


        // ------------------------------------------------------------------ 客人隧道

        private static void TryScheduleClientRetry(string reason)
        {
            TunnelReady = false;
            if (_clientRetryScheduled || _migrationWaiting || _guestAutoLeaveAt > 0f || Role != LobbyRole.Guest) return;
            if (Lobby.HostDepartureConfirmed())
            {
                _pendingHostGoneReason = reason;
                return;
            }
            if (_joinApprovalWaiting)
            {
                _joinApprovalRetryAt = Time.unscaledTime + 0.8f;
                return;
            }
            float delay = 1.5f;
            if (_clientConnectAttempts >= MaxClientConnectAttempts)
            {
                _clientConnectAttempts = 0;
                delay = 5f;
            }
            _clientRetryScheduled = true;
            _clientRetryAt = Time.unscaledTime + delay;
            Status = $"与房主的连接中断（{reason}），{delay:0.#} 秒后重试";
        }

        private static void StartClientTunnel(bool isRetry = false)
        {
            try { OpenClientTunnel(isRetry); }
            catch (Exception ex)
            {
                DisposeClientTunnel(preserveGame: isRetry);
                InariOnlinePlugin.Log.LogWarning("[Tunnel] 无法建立客人隧道：" + ex.Message);
                TryScheduleClientRetry(ex.Message);
            }
        }

        private static void OpenClientTunnel(bool isRetry)
        {
            bool rejoin = isRetry && _clientGame?.HasActiveTempSave == true;
            _avatarSeq = 0;
            _nextAvatarSendAt = 0f;
            DisposeClientTunnel(preserveGame: isRetry);
            if (!isRetry) { _clientConnectAttempts = 0; _clientRetryAt = 0f; _clientRetryScheduled = false; _hostLostChecks = 0; }
            _clientConnectAttempts++;
            _clientRetryAt = 0f;
            _clientRetryScheduled = false;
            var fp = InariOnlinePlugin.State.Fingerprint;
            if (_joinAttemptId == 0) _joinAttemptId = NewNonce();
            _clientSnsListener = new SteamSnsListener(forceRelay: InariOnlinePlugin.Cfg.ForceRelay.Value);
            _clientLink = _clientSnsListener.ConnectClient(Lobby.HostSteamId);
            var hello = new PumpHello
            {
                LobbyId = Lobby.CurrentLobbyId,
                SessionNonce = Lobby.SessionNonce,
                ClientNonce = _joinAttemptId,
                GameFingerprintTag = PumpHello.TagFromHex(fp.ShortTag),
                ModVersion = GameBuildCatalog.ModVersion,
                PasswordProof = Lobby.PasswordProof
            };
            _clientPump = new ClientPump(_clientLink, hello);
            _clientTunnelStartedAt = Time.unscaledTime;
            _clientTunnelTimedOut = false;
            _clientPump.Opened += OnClientPumpOpened;
            _clientPump.Rejected += OnClientPumpRejected;

            _clientTransport = new LiteNetTransport();
            _clientTransport.StartClient();
            _clientPump.AttachLiteNet(new IPEndPoint(IPAddress.Loopback, _clientTransport.LocalPort));
            _clientTransport.PeerConnected += OnClientLiteNetConnected;
            _clientTransport.PacketReceived += (peer, channel, data) =>
            {
                // 高频通道（快照/语音/姿态）降到 Debug 级别，避免刷屏干扰日志排查；控制/事件/基线仍保留 Info
                string msg = $"[Tunnel] 客人收到数据：channel={channel} bytes={data.Length}";
                if (channel == TransportChannel.Snapshots || channel == TransportChannel.Voice || channel == TransportChannel.Avatar)
                    InariOnlinePlugin.Log.LogDebug(msg);
                else
                    InariOnlinePlugin.Log.LogInfo(msg);
            };

            // 会话层（M4）
            _clientAdapter = new ClientPacketAdapter(_clientTransport, _clientPump);
            _clientGame = _clientGame ?? new CoopClientGame();
            _clientGame.SyncStoryEnabled = InariOnlinePlugin.Cfg.SyncStoryWithHost.Value;
            _clientGame.IsRejoin = rejoin;
            if (rejoin) InariOnlinePlugin.Log.LogInfo("[Tunnel] 本次为重连恢复模式：不重复剧情/场景同步，仅恢复快照与位置对齐");
            _clientGame.OnBeginLoadCallback = scene =>
            {
                Status = GuestSaveEntryNotice ?? "房主已开始游戏，正在准备进入临时存档……";
                AddLocalSystemChat(Status);
                InariOnlinePlugin.Log.LogInfo($"[Session] 收到 BeginLoad（场景 {scene}）。{Status}");
            };
            _clientGame.OnSessionEndedCallback = (reason, message) =>
            {
                var rejection = _clientSession?.LastJoinRejection;
                if (reason == DisconnectReasonCode.Kicked || rejection == JoinRejectReason.Kicked)
                {
                    QueueGuestLeave("你已被房主移出房间", kicked: true);
                }
                else if (rejection == JoinRejectReason.InvalidPassword)
                {
                    QueueGuestLeave("房间密码错误或已变更，请输入当前密码重新加入");
                }
                else if (rejection == JoinRejectReason.VersionMismatch || rejection == JoinRejectReason.GameBuildMismatch)
                {
                    QueueGuestLeave("无法加入房间：" + message);
                }
                else if (reason == DisconnectReasonCode.SessionEnded || reason == DisconnectReasonCode.LocalClosed)
                {
                    QueueGuestLeave(message ?? "房主已退出，已离开房间");
                }
                else TryScheduleClientRetry(message ?? reason.ToString());
            };
            _clientSession = new ClientSession(_clientAdapter, _clientGame, new ClientOptions
            {
                GameBuildHash = BuildHashFromTag(fp.ShortTag),
                ClientNonce = _joinAttemptId,
                ExpectedMaxPlayers = (byte)Lobby.MaxPlayers,
                InputRedundancy = 4,
                CombatClockMs = CombatClockMs,
                PasswordProof = Lobby.PasswordProof ?? Array.Empty<byte>()
            });
            _clientSession.Joined += () =>
            {
                _joinedHostNonce = Lobby.SessionNonce;
                _migrationReconnectDeadline = 0f;
                _clientConnectAttempts = 0;
                _clientRetryAt = 0f;
                _clientRetryScheduled = false;
                _kickedLobbyId = 0;
                TunnelReady = true;
                Lobby.SetMySlot(_clientSession.LocalPlayerId);
                Lobby.SetMyReady(true);
                Status = "已加入房间";
                InariOnlinePlugin.Log.LogInfo($"[Session] 已加入会话，本地玩家 P{_clientSession.LocalPlayerId}，自动标记准备");
                AddLocalSystemChat("已加入房间");
                string notice = GuestSaveEntryNotice;
                if (notice != null)
                {
                    AddLocalSystemChat(notice);
                    InariOnlinePlugin.Log.LogInfo("[GuestSave] 已保留当前普通存档与房间资格。" + notice);
                }
                _clientSession.SetReady(true);
                if (!TunnelReady) Status = "已加入房间，等待与房主建立连接……";
            };
            _clientSession.StateChanged += st =>
            {
                if (st != SessionState.InGame) ClearCombatRound();
                if (st == SessionState.Lobby || st == SessionState.Closed) VoiceEngine.EndRound();
                InariOnlinePlugin.Log.LogInfo($"[Session] 客人会话状态 -> {st}");
                if (st == SessionState.InGame)
                {
                    Status = GuestSaveEntryNotice ?? (_clientGame.IsRejoin ? "已重新连接房主，继续游戏" : "房主正在游戏中");
                    AddLocalSystemChat(Status);
                }
            };
            _clientSession.BaselineApplied += bytes => InariOnlinePlugin.Log.LogInfo($"[Session] 客人收到基线 {bytes.Length} 字节");
            _clientSession.CutsceneSyncReceived += msg =>
            {
                if (!CutsceneSync.Available || msg == null || msg.Action != 0 || string.IsNullOrEmpty(msg.Key)) return;
                if (_clientGame?.HasActiveTempSave != true || !CutsceneSync.PlayRemote(msg.Key))
                {
                    // 客人可能还在加载新存档场景：暂存该剧情 key，等场景就绪后重试播放（避免错过房主开篇 CG 的同步）
                    _pendingRemoteCutsceneKey = msg.Key;
                    _pendingRemoteCutsceneUntil = Time.unscaledTime + 20f;
                    InariOnlinePlugin.Log.LogInfo($"[Cutscene] 本地场景尚未就绪，暂存待播放剧情 {msg.Key}，场景加载完成后重试");
                }
                else
                {
                    _pendingRemoteCutsceneKey = null;
                }
            };
            CutsceneSync.LocalCutscenePlayed = OnLocalCutscenePlayed;
            _clientSession.RespawnPointActivatedReceived += pid =>
            {
                InariOnlinePlugin.Log.LogInfo($"[Rules] 客人收到远端 P{pid} 激活新重生点");
                RespawnRuleRuntime.OnRemoteCheckpointActivated(pid);
            };
            _clientSession.CatchUpStateReceived += st => ApplyCatchUpUiState(st);
            CombatSyncRuntime.OnGuestAttack = (scene, msg) =>
            {
                _clientSession?.SetCombatScene(scene);
                return _clientSession?.SendCombatAttack(scene, msg) == true;
            };
            _clientSession.PlayerHurtReceived += CombatSyncRuntime.ApplyGuestHurt;
            _clientSession.TeamRespawnReceived += () => InariOnline.Game.Coop.RespawnRuleRuntime.OnTeamWipeRespawn();
            _clientSession.ShurikenFxReceived += ShurikenFxRuntime.ApplyRemoteFx;
            ShurikenFxRuntime.OnLocalFx = (scene, msg) =>
            {
                _clientSession?.SetCombatScene(scene);
                _clientSession?.SendShurikenFx(scene, msg);
            };
            _clientSession.VoiceReceived += data => VoiceEngine.OnClientVoice(data);
            _clientSession.VoiceRosterReceived += VoiceEngine.ApplyRoster;
            VoiceEngine.SetHooks((data, len) =>
            {
                try { _clientSession?.SendVoice(data); } catch (Exception) { }
            }, null);
            _clientSession.RulesUpdated += rules =>
            {
                if (rules == null) return;
                CoopRuntime.Rules = rules;
                if (_clientGame?.HasActiveTempSave == true) InariOnline.Game.Coop.CoopBalanceRuntime.RefreshAllInScene();
                InariOnlinePlugin.Log.LogInfo($"[Session] 客人收到房主更新的房间规则：死亡模式={rules.DeathMode} 惩罚={rules.DeathPenaltyEnabled} 追赶={rules.CatchUpEnabled} 平衡={rules.BalanceEnabled}");
            };
            _clientSession.CatchUpTeleportReceived += msg =>
            {
                if (msg == null || _clientGame?.HasActiveTempSave != true) return;
                bool forced = msg.Forced != 0;
                InariOnlinePlugin.Log.LogInfo($"[CatchUp] 收到房主追赶传送指令：{(forced ? "强制" : "主动")} -> {msg.SceneName} ({msg.X:0.0},{msg.Y:0.0})");
                string targetScene = msg.SceneName ?? string.Empty;
                if (!string.IsNullOrEmpty(targetScene) && !SameSceneName(LocalSceneName(), targetScene))
                {
                    SetGatherNotice($"正在切换到最新重生点所在场景 {targetScene} 后传送……", 30f);
                    ScheduleGuestTeleport(targetScene, msg.X, msg.Y, goToBoss: false, isCatchUp: true, forced: forced);
                }
                else
                {
                    bool ok = _clientGame.TeleportLocalPlayerTo(msg.X, msg.Y);
                    SetGatherNotice(ok ? (forced ? "已被强制传送到最新重生点" : "已追赶传送到最新重生点") : "追赶传送失败：目的地没有可站立的地面（最新重生点区域可能尚未在本地加载）", 6f);
                }
            };
            _clientSession.StorySyncReceived += msg =>
            {
                if (_clientSession?.State != SessionState.Loading && _clientSession?.State != SessionState.InGame) return;
                _clientGame?.ApplyStorySync(msg);
                InariOnlinePlugin.Log.LogInfo($"[StorySync] 客人收到剧情同步数据：场景={msg.Scene} 记录={msg.PlayedKeys.Length} 条，开关={(InariOnlinePlugin.Cfg.SyncStoryWithHost.Value ? "开" : "关")}");
            };
            _clientSession.HostMigratingReceived += msg =>
            {
                if (msg == null) return;
                _hostHandoffNotice = msg;
            };
            _clientSession.ReturnedToLobbyReceived += msg =>
            {
                InariOnlinePlugin.Log.LogInfo("[Session] 房主结束了本轮游戏，客人保留房间资格");
                try { _clientGame?.ResetForNextRound(); } catch (Exception) { }
                PendingInvite = null; PendingInviteDeadline = 0f;
                _guestPresenceInGame = null;
                try { CutsceneSync.ResetSession(); } catch (Exception) { }
                ResetGatherState();
                ClearCatchUpUi();
                CanGoToBoss = false; SelfInBossFight = false; BossFightActive = false;
                Status = "房主结束了本轮游戏，房间保持开放，等待房主再次开始游戏";
                AddLocalSystemChat("房主结束了本轮游戏，房间保持开放，等待房主再次开始");
            };
            _clientSession.ChatBroadcastReceived += msg =>
            {
                if (msg == null) return;
                if (msg.Sender == ChatLimits.SystemSender) AddLocalSystemChat(msg.Text);
                else AddPlayerChatToLog(msg.Sender, msg.Text);
            };
            _clientSession.GatherInviteReceived += msg =>
            {
                PendingInvite = msg;
                PendingInviteDeadline = Time.unscaledTime + Mathf.Max(0f, msg.RemainingMs / 1000f);
                SetGatherNotice($"{GetPlayerDisplayName(msg.Summoner)} 发起了召集，是否传送过去？", 15f);
            };
            _clientSession.GatherStateReceived += msg =>
            {
                SelfInBossFight = msg.SelfInBossFight;
                BossFightActive = msg.BossActive;
                CanGoToBoss = msg.BossActive && !msg.SelfInBossFight && msg.GoTarget != 255;
            };
            _clientSession.GatherResolvedReceived += msg =>
            {
                if (PendingInvite != null && PendingInvite.InviteId == msg.InviteId) { PendingInvite = null; PendingInviteDeadline = 0f; }
                if (msg.Reason == GatherResolveReason.Expired) { SetGatherNotice("召集已过期"); return; }
                if (msg.Reason == GatherResolveReason.Declined) { SetGatherNotice("有队友拒绝了召集"); return; }
                bool self = _clientSession != null && msg.Responder == _clientSession.LocalPlayerId;
                if (msg.Reason == GatherResolveReason.Failed)
                {
                    if (self) SetGatherNotice("传送失败：双方不在同一场景或目的地不可达");
                    return;
                }
                if (self && _clientGame?.HasActiveTempSave == true)
                {
                    if (msg.Teleported)
                    {
                        string targetScene = msg.SceneName ?? string.Empty;
                        string localScene = LocalSceneName();
                        if (!string.IsNullOrEmpty(targetScene) && !SameSceneName(localScene, targetScene))
                        {
                            // 跨场景：先切换到目标场景，等场景加载完成后再传送到目标坐标
                            bool goBoss = msg.Reason == GatherResolveReason.GoToBoss;
                            SetGatherNotice($"正在切换到场景 {targetScene} 后传送……", 30f);
                            ScheduleGuestTeleport(targetScene, msg.X, msg.Y, goBoss);
                        }
                        else
                        {
                            bool ok = _clientGame.TeleportLocalPlayerTo(msg.X, msg.Y);
                            if (ok) SetGatherNotice(msg.Reason == GatherResolveReason.GoToBoss ? "已前往 BOSS 战" : "已传送到召集者位置");
                            else SetGatherNotice("传送失败：目的地没有可站立的地面（对方所在区域可能尚未在本地加载）", 8f);
                        }
                    }
                    else if (msg.Reason == GatherResolveReason.GoToBoss || msg.Reason == GatherResolveReason.Accepted)
                    {
                        SetGatherNotice("传送失败：双方不在同一场景或目的地不可达");
                    }
                }
            };
            ResetGatherState();
            ResetChatState();

            CoopRuntime.ResetSession();
            CoopRuntime.Role = CoopNetRole.Guest;
            if (!isRetry) RespawnRuleRuntime.ResetForSession();
            else RespawnRuleRuntime.ClearPending();
            RespawnRuleRuntime.LocalCheckpointActivated = pid =>
            {
                try
                {
                    var rp = new RespawnActivatedMsg
                    {
                        PlayerId = _clientSession != null ? _clientSession.LocalPlayerId : (byte)1,
                        Index = (ushort)Mathf.Clamp(RespawnRuleRuntime.LocalCheckpointIndex, 0, 65535),
                        X = RespawnRuleRuntime.LastCheckpointX, Y = RespawnRuleRuntime.LastCheckpointY,
                        SceneName = RespawnRuleRuntime.LastCheckpointScene ?? string.Empty
                    };
                    _clientSession?.SendControl(rp.Encode());
                }
                catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[Rules] 上报重生点激活失败：" + ex.Message); }
                InariOnlinePlugin.Log.LogInfo($"[Rules] 客人本地激活新重生点（index={RespawnRuleRuntime.LocalCheckpointIndex}），已上报房主");
            };
            ClearCatchUpUi();
            TunnelReady = false;
            TunnelInfo = $"ClientPump 本地端口 {_clientPump.ListenPort} · 正在连接房主 {Lobby.HostSteamId}";
            InariOnlinePlugin.Log.LogInfo($"[Tunnel] 客人隧道已启动：pumpPort={_clientPump.ListenPort} forceRelay={InariOnlinePlugin.Cfg.ForceRelay.Value}");
        }

        private static void OnClientPumpOpened(PlayerIdValue playerId, string token)
        {
            _joinApprovalWaiting = false;
            _joinApprovalRetryAt = 0f;
            InariOnlinePlugin.Log.LogInfo($"[Tunnel] 收到 PumpWelcome：playerId=P{playerId.Value}，开始 LiteNetLib 回环连接");
            if (_clientTransport.Connect("127.0.0.1", _clientPump.ListenPort, token) == null)
            {
                _clientPump.Close();
                TryScheduleClientRetry("LiteNetLib 无法连接");
                return;
            }
            Status = "隧道握手成功，正在连接 LiteNetLib…";
        }

        private static void OnClientPumpRejected(PumpRejectReason reason, string message)
        {
            InariOnlinePlugin.Log.LogWarning($"[Tunnel] 房主拒绝隧道：{reason} ({message})");
            TunnelReady = false;
            if (reason == PumpRejectReason.PendingApproval)
            {
                if (!_joinApprovalWaiting) _joinApprovalStartedAt = Time.unscaledTime;
                _joinApprovalWaiting = true;
                _kickedLobbyId = Lobby.CurrentLobbyId;
                _joinApprovalRetryAt = Time.unscaledTime + 0.8f;
                Status = "已提交加入申请，等待房主同意…";
                return;
            }
            switch (reason)
            {
                case PumpRejectReason.Kicked: QueueGuestLeave("你已被房主移出房间", kicked: true); break;
                case PumpRejectReason.ApprovalRejected: QueueGuestLeave("房主拒绝了你的加入申请", kicked: true); break;
                case PumpRejectReason.ApprovalExpired: QueueGuestLeave("加入申请已过期，请重新申请", kicked: true); break;
                case PumpRejectReason.ApprovalCancelled: QueueGuestLeave("加入申请已取消，请重新申请", kicked: true); break;
                case PumpRejectReason.ApprovalVanished: QueueGuestLeave("加入申请已失效，请重新加入大厅", kicked: true); break;
                case PumpRejectReason.SessionClosed: QueueGuestLeave("房主已关闭房间，已离开大厅"); break;
                case PumpRejectReason.InvalidPassword: QueueGuestLeave("房间密码错误或已变更，请输入当前密码重新加入"); break;
                case PumpRejectReason.VersionMismatch:
                case PumpRejectReason.GameBuildMismatch:
                case PumpRejectReason.NotMember:
                    QueueGuestLeave($"无法加入房间（{reason}）：{message}");
                    break;
                default: TryScheduleClientRetry("rejected-" + reason); break;
            }
        }

        private static void QueueGuestLeave(string message, bool kicked = false)
        {
            if (kicked && Lobby != null) _kickedLobbyId = Lobby.CurrentLobbyId;
            _joinApprovalWaiting = false;
            _joinApprovalRetryAt = 0f;
            _clientRetryAt = 0f;
            _clientRetryScheduled = false;
            _guestAutoLeaveStatus = message;
            _guestAutoLeaveAt = Time.unscaledTime + 0.15f;
            TunnelReady = false;
            Status = message;
        }

        private static void OnClientLiteNetConnected(NetPeer hostPeer)
        {
            var q = _clientLink != null ? _clientLink.GetQuality() : new SnsQuality();
            TunnelInfo = $"已连接房主 · 隧道 P{_clientPump.PlayerId.Value} · LNL RTT {hostPeer.RoundTripTime}ms · SNS {q}";
            Status = "已连接房主，正在加入房间……";
        }

        // ------------------------------------------------------------------ 清理

        private static uint CombatClockMs() => unchecked((uint)Environment.TickCount);

        private static float HostCombatAttackPower()
        {
            var gm = Singleton<GameManager>.Instance;
            if (gm == null || gm.PlayerStateMachine == null || gm.PlayerStateMachine.Entity == null) return 10f;
            return gm.PlayerStateMachine.Entity.StatComponent.GetFinalStat(StatType.AttackDamage);
        }

        private static void ClearCombatRound()
        {
            CombatSyncRuntime.Reset();
            ShurikenFxRuntime.Clear();
            CoopRuntime.Marks.Clear();
        }

        private static void DisposeHostTunnel()
        {
            ResetGatherState();
            VoiceEngine.Reset();
            CombatSyncRuntime.OnHostSendHurt = null;
            CombatSyncRuntime.GetHostCombatPose = null;
            ShurikenFxRuntime.OnLocalFx = null;
            ClearCombatRound();
            CutsceneSync.LocalCutscenePlayed = null;
            try { _hostSession?.Dispose(); } catch { }
            _hostSession = null;
            _hostAdapter?.Dispose();
            _hostAdapter = null;
            _hostGame = null;
            _localRuleSettings = null;
            _hostBeginLoadPending = false;
            _hostWasInGameMode = false;
            if (_hostTransport != null) { try { _hostTransport.Dispose(); } catch { } _hostTransport = null; }
            if (_hostPump != null) { try { _hostPump.Dispose(); } catch { } _hostPump = null; }
            if (_snsListener != null) { try { _snsListener.Dispose(); } catch { } _snsListener = null; }
            _admission = null;
        }

        private static void DisposeClientTunnel(bool preserveGame = false)
        {
            ResetGatherState();
            VoiceEngine.Reset();
            CombatSyncRuntime.OnGuestAttack = null;
            ShurikenFxRuntime.OnLocalFx = null;
            ClearCombatRound();
            CutsceneSync.LocalCutscenePlayed = null;
            try { _clientSession?.Dispose(); } catch { }
            _clientSession = null;
            if (!preserveGame)
            {
                try { _clientGame?.Dispose(); } catch { }
                _clientGame = null;
            }
            _clientAdapter?.Dispose();
            _clientAdapter = null;
            _guestAutoLeaveAt = 0f;
            _guestAutoLeaveStatus = "房主已退出，已离开房间";
            _guestPresenceInGame = null;
            if (_clientTransport != null) { try { _clientTransport.Dispose(); } catch { } _clientTransport = null; }
            if (_clientPump != null) { try { _clientPump.Dispose(); } catch { } _clientPump = null; }
            _clientLink = null;
            if (_clientSnsListener != null) { try { _clientSnsListener.Dispose(); } catch { } _clientSnsListener = null; }
        }

        private static void LeaveLocalSession()
        {
            RespawnRuleRuntime.ClearPending();
            RespawnRuleRuntime.LocalCheckpointActivated = null;
            _catchUpEngine = null;
            ClearCatchUpUi();
            _hostHandoffNotice = null;
            _pendingHostGoneReason = null;
            _migrationWaiting = false;
            _migrationReconnectDeadline = 0f;
            _nextGuestHandoffPoll = 0f;
            _outgoingHandoff = null;
            _guestHandoff = null;
            _guestHandoffFailed = false;
            _hostAwaitingOldLeave = null;
            _migratedHostAwaitingTitle = false;
            _joinedHostNonce = 0;
            _joinAttemptId = 0;
            _joinApprovalRetryAt = 0f;
            _joinApprovalWaiting = false;
            _guestDead.Clear();
            _guestPresent.Clear();
            _guestAvatarAt.Clear();
            _teamWipeTriggered = false;
            _cutsceneGates.Clear();
            _cutscenePlayedKeys.Clear();
            try { CutsceneSync.ResetSession(); } catch (Exception) { }
            _hostStorySyncedPeers.Clear();
            _clientConnectAttempts = 0;
            _clientRetryAt = 0f;
            _clientRetryScheduled = false;
            _hostLostChecks = 0;
            ResetChatState();
            DisposeHostTunnel();
            DisposeClientTunnel();
            CoopRuntime.ResetSession();
            TunnelReady = false;
            TunnelInfo = string.Empty;
        }

        public static void Shutdown()
        {
            if (Role == LobbyRole.Host && (_outgoingHandoff == null || Lobby.GetCurrentOwnerSteamId() == Lobby.HostSteamId))
                HostNotifyClose("房主关闭了游戏");
            try { Lobby?.Leave(); } catch { }
            LeaveLocalSession();
            CoopClientGame.PollGuestSaveCleanup();
            DisposeLobby();
        }

        private static void DisposeLobby()
        {
            Attached = false;
            _pendingLaunchLobbyId = null;
            try { _personaCallback?.Dispose(); } catch { }
            _personaCallback = null;
            try { Lobby?.Dispose(); } catch { }
            Lobby = null;
        }

        private static ulong NewNonce()
        {
            var bytes = new byte[8];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            ulong v = 0;
            for (int i = 0; i < 8; i++) v = (v << 8) | bytes[i];
            return v == 0 ? 1UL : v;
        }
    }
}
