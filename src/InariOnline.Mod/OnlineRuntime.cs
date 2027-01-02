using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Tasks;
using BepInEx.Logging;
using InariOnline.Core.GameBuild;
using InariOnline.Core.Localization;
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
    public static partial class OnlineRuntime
    {
        internal sealed class UiMessage
        {
            private readonly LocalizedText _localized;
            private readonly string _raw;

            public UiMessage(LocalizedText localized, string raw = null)
            {
                _localized = localized;
                _raw = raw;
            }

            public string Key => _localized?.Key;
            public static UiMessage Raw(string text) => new UiMessage(null, text);
            public string Render() => _localized == null ? _raw ?? string.Empty : Localization.Format(_localized);
            public override string ToString() => Render();
        }

        private static UiMessage Localized(string key, params object[] args) => new UiMessage(new LocalizedText(key, args));

        private static UiMessage LobbyError(Exception error)
        {
            if (error is LobbyOperationException lobbyError) return new UiMessage(lobbyError.MessageText);
            if (error is TimeoutException) return Localized("error.timeout");
            return Localized("error.unknown");
        }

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
                if (!GameBuildCatalog.IsWireCompatibleVersion(req.Hello.ModVersion))
                    return PumpValidationResult.Reject(PumpRejectReason.VersionMismatch, "mod version mismatch");
                var fp = InariOnlinePlugin.State.Fingerprint;
                if (fp == null || !req.Hello.GameFingerprintTag.AsSpan().SequenceEqual(PumpHello.TagFromHex(fp.ShortTag)))
                    return PumpValidationResult.Reject(PumpRejectReason.GameBuildMismatch, "game build mismatch");
                if (req.RemoteSteamId == _lobby.HostSteamId || !_lobby.IsMember(req.RemoteSteamId))
                    return PumpValidationResult.Reject(PumpRejectReason.NotMember, "not a guest in this lobby");
                ulong owner = _lobby.GetCurrentOwnerSteamId();
                if (ChallengeEntryClosed())
                    return PumpValidationResult.Reject(PumpRejectReason.GameInProgress, BossChallengeRound.AdmissionClosed);
                if (owner != _lobby.HostSteamId || !_admission.CanStartJoin(req.RemoteSteamId))
                    return PumpValidationResult.Reject(PumpRejectReason.GameInProgress, "room admission paused");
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
                _status = Localized("lobby.approval_stale");
                return;
            }
            string name = SteamGateway.GetPersonaName(request.SteamId) ?? request.SteamId.ToString(CultureInfo.InvariantCulture);
            string key = accept ? "lobby.approval_granted" : "lobby.approval_denied";
            _status = Localized(key, name);
            HostBroadcastSystemChat(key, name);
        }

        public static bool Attached { get; private set; }
        public static bool OnlineEntryReady => InariOnlinePlugin.State.OnlineEntryAvailable && Attached && Lobby != null;
        public static bool RelayReady { get; private set; }
        private static UiMessage _relayStatus = Localized("diag.relay_uninitialized");
        private static UiMessage _status = Localized("ui.lobby.connecting_steam");
        private static UiMessage _tunnelInfo;
        public static string RelayStatus => _relayStatus.Render();
        public static string Status => InariOnlinePlugin.State.OnlineEntryBlockReason ?? _status.Render();
        public static string TunnelInfo => _tunnelInfo?.Render() ?? string.Empty;
        internal static bool IsSteamReadyStatus => InariOnlinePlugin.State.OnlineEntryAvailable && _status.Key == "status.steam_ready";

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
        private static readonly HostRoundSceneState _hostRoundScene = new HostRoundSceneState();
        private static bool _hostBeginLoadPending;
        private static ClientPacketAdapter _clientAdapter;
        private static ClientSession _clientSession;
        private static CoopClientGame _clientGame;

        // ---- BOSS 战召集 / 前往 BOSS 战 ----
        private static readonly GatherRuleEngine _gather = new GatherRuleEngine();
        private static readonly Dictionary<byte, byte> _lastGatherStateSent = new Dictionary<byte, byte>();
        private static readonly Dictionary<byte, CatchUpStateMsg> _lastCatchUpStateSent = new Dictionary<byte, CatchUpStateMsg>();
        private static readonly Dictionary<byte, float> _lastCatchUpStateSentAt = new Dictionary<byte, float>();
        private static ulong _kickedLobbyId;
        private static HostMigratingMsg _hostHandoffNotice;
        private static string _pendingHostGoneReason;
        private static bool _migrationWaiting;
        private static float _migrationDeadline;
        private static float _migrationReconnectDeadline;
        private static float _nextGuestHandoffPoll;
        private static LobbyHandoff _outgoingHandoff;
        private static float _handoffDeadline, _handoffRetryAt, _handoffRecoveryDeadline, _handoffDepartureDeadline;
        private static bool _transferRequested, _handoffAborting;
        private static UiMessage _handoffLeaveStatus;
        private static LobbyHandoff _guestHandoff;
        private static bool _guestHandoffFailed;
        private static LobbyHandoff _followedHandoff;
        private static LobbyHandoff _hostAwaitingOldLeave;
        private static bool _migratedHostAwaitingTitle;
        private static byte[] _localRuleSettings;
        private static ulong _admittedHostNonce, _joinAttemptId;
        private static bool _handoffPasswordRequired;
        private static float _nextLobbyMetaMaintain;
        private static readonly Dictionary<byte, float> _guestGatherVisibleSince = new Dictionary<byte, float>();
        private static readonly Dictionary<PlayerId, (string Scene, float X, float Y)> _bossTargets =
            new Dictionary<PlayerId, (string, float, float)>();
        private static readonly GatherTransferTracker _gatherTransfers = new GatherTransferTracker();
        private static ulong _lastGatherTransfer;
        private static GatherArrivalMsg _guestGatherArrival;
        private static uint _guestStartedGather;
        private static float _guestStartedGatherDeadline;

        private sealed class PendingLocalTeleport
        {
            public bool Active;
            public string Scene = string.Empty;
            public float X, Y;
            public float Deadline;
            public float ReadyAt;
            public bool MoveRequested;
            public bool CrossedScene;
            public uint InviteId;
            public ulong GatherTransferId;
            public bool GoToBoss;
            public bool IsCatchUp;
            public bool Forced;
            public ulong CatchUpReservationId;
            public string RoleTag = string.Empty;
            public float RetryUntil;
        }
        private static readonly PendingLocalTeleport _pendingHostTp = new PendingLocalTeleport();
        private static readonly PendingLocalTeleport _pendingGuestTp = new PendingLocalTeleport();
        // ---- 追赶传送 ----
        private static RespawnRuleEngine _catchUpEngine;
        private static float _nextCatchUpPoll;
        public static bool CatchUpCanUse { get; private set; }
        public static int CatchUpRemainingUses { get; private set; }
        public static int CatchUpGap { get; private set; }
        public static bool CatchUpForceActive { get; private set; }
        public static float CatchUpForceRemaining { get; private set; }
        public static int CatchUpSelfIndex { get; private set; }
        public static int CatchUpActiveIndex { get; private set; }
        private static uint _catchUpUiRoundId;
        private static readonly List<PlayerId> _hostBossScratch = new List<PlayerId>(4);
        private static int _lastBossFightCount = -1;
        private static readonly List<byte> _joinedScratch = new List<byte>();
        private static float _nextBossScan;
        private static bool _hostSelfInBoss;
        private static float _gatherNoticeUntil;
        private static float _guestAutoLeaveAt;
        private static UiMessage _guestAutoLeaveStatus = Localized("lobby.host_left_and_left");
        private static bool? _guestPresenceInGame;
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
        public static Action<ulong, bool> JoinPasswordPrompt;
        internal static Action<bool, Action<string>> HandoffPasswordPrompt;
        internal static bool HandoffPasswordNeeded => Role == LobbyRole.Guest && _handoffPasswordRequired;
        internal static bool ShowHostHandoffStatus => Role == LobbyRole.Host &&
            (_outgoingHandoff != null || _hostAwaitingOldLeave != null || _status.Key?.StartsWith("lobby.handoff_", StringComparison.Ordinal) == true);
        public static bool RoomIsPublic => _roomIsPublic;
        /// <summary>本机是否被该大厅的房主踢出过（在加入前直接拦截，避免反复加入大厅再被隧道握手拒绝）。</summary>
        public static bool IsKickedFromLobby(ulong lobbyId) => _kickedLobbyId != 0 && lobbyId == _kickedLobbyId;
        public static bool RoomPasswordSet => !string.IsNullOrEmpty(_roomPassword) || (Role == LobbyRole.Host && Lobby != null && Lobby.HasPassword);
        public static bool SelfInBossFight { get; private set; }
        public static bool BossFightActive { get; private set; }
        public static bool CanGoToBoss { get; private set; }
        public static GatherInviteMsg PendingInvite { get; private set; }
        public static float PendingInviteDeadline { get; private set; }
        private static UiMessage _gatherNotice;
        public static string GatherNotice => _gatherNotice?.Render() ?? string.Empty;
        public static float GatherNoticeUntil => _gatherNoticeUntil;
        public static float ActiveGatherRemaining => Role == LobbyRole.Host
            ? _gather.ActiveInvite?.Remaining(Time.unscaledTime) ?? 0f
            : Mathf.Max(0f, _guestStartedGatherDeadline - Time.unscaledTime);
        public static bool CanCancelGather => ActiveGatherRemaining > 0f &&
            (Role == LobbyRole.Host ? _gather.ActiveInvite?.Summoner == PlayerId.Host : _guestStartedGather != 0);
        // ---- 留言板 / 头顶气泡 / 信号 ----
        private static readonly ChatLog _chat = new ChatLog();
        private static readonly string[] _bubbleText = new string[ProtocolConstants.MaxPlayers];
        private static readonly float[] _bubbleUntil = new float[ProtocolConstants.MaxPlayers];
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
            return string.IsNullOrEmpty(name) ? Localization.T("lobby.teammate", playerId) : name;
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
        public static bool RoomCoopCutscene => !InBossChallenge && CutsceneSync.Available && CurrentRoomRules?.CoopCutsceneAllPlayers == true;

        private static float _nextRelayPoll;
        private static float _nextOwnerCheck;

        public sealed class FriendEntry
        {
            public ulong SteamId;
            public string Name;
            internal UiMessage StatusMessage;
            public string Status => StatusMessage?.Render() ?? string.Empty;
            public bool PlayingThisGame;
            public bool OnlineLike;
        }

        private static UiMessage _lastInviteMessage;
        public static string LastInviteMessage => _lastInviteMessage?.Render() ?? string.Empty;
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
                    UiMessage status;
                    bool onlineLike;
                    if (playing) { status = Localized("ui.friends.status.playing"); onlineLike = true; }
                    else if (!infoAvailable && (state == EPersonaState.k_EPersonaStateOffline || state == EPersonaState.k_EPersonaStateInvisible))
                    {
                        status = Localized("ui.friends.status.loading"); onlineLike = true; // 状态尚未从 Steam 返回，不误报离线
                    }
                    else
                    {
                        switch (state)
                        {
                            case EPersonaState.k_EPersonaStateOnline: status = Localized("ui.friends.status.online"); onlineLike = true; break;
                            case EPersonaState.k_EPersonaStateLookingToPlay: status = Localized("ui.friends.status.looking_to_play"); onlineLike = true; break;
                            case EPersonaState.k_EPersonaStateLookingToTrade: status = Localized("ui.friends.status.looking_to_trade"); onlineLike = true; break;
                            case EPersonaState.k_EPersonaStateBusy: status = Localized("ui.friends.status.busy"); onlineLike = true; break;
                            case EPersonaState.k_EPersonaStateAway: status = Localized("ui.friends.status.away"); onlineLike = true; break;
                            case EPersonaState.k_EPersonaStateSnooze: status = Localized("ui.friends.status.snooze"); onlineLike = true; break;
                            default: status = Localized("diag.offline"); onlineLike = false; break;
                        }
                    }
                    list.Add(new FriendEntry { SteamId = id.m_SteamID, Name = string.IsNullOrEmpty(name) ? id.m_SteamID.ToString() : name, StatusMessage = status, PlayingThisGame = playing, OnlineLike = onlineLike });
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
                _lastInviteMessage = Localized("ui.friends.invite.create_room_first");
                return false;
            }
            try
            {
                string connect = "+connect_lobby " + Lobby.CurrentLobbyId.ToString(CultureInfo.InvariantCulture);
                bool ok = SteamFriends.InviteUserToGame(new CSteamID(steamId), connect);
                string name = SteamFriends.GetFriendPersonaName(new CSteamID(steamId));
                _lastInviteMessage = ok ? Localized("ui.friends.invite.sent", name) : Localized("ui.friends.invite.failed_offline", name);
                InariOnlinePlugin.Log.LogInfo($"[Lobby] Steam 好友邀请发送结果 ok={ok}");
                return ok;
            }
            catch (Exception ex)
            {
                _lastInviteMessage = Localized("ui.friends.invite.failed_error", Localized("error.see_log"));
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
            int capacity = Lobby != null && Lobby.Role != LobbyRole.None
                ? Lobby.MaxPlayers
                : LobbyPublication.NormalizeCapacity(cfg.MaxPlayers.Value);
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
                try
                {
                    var gm = Singleton<GameManager>.Instance;
                    return Role != LobbyRole.None && gm != null && gm.IsGameMode() &&
                        RespawnCheckpointObjects.TryGetActiveScene(gm, out _);
                }
                catch (Exception) { return false; }
            }
        }

        public static bool CanEnterGameFromPanel => Role == LobbyRole.Guest && _clientSession?.State == SessionState.InGame &&
            !_clientSession.IsBossChallenge && _clientGame?.CanEnterFromTitle == true;
        public static string GuestSaveEntryNotice => _clientGame?.HasPersonalSaveInUse == true
            ? Localization.T("session.exit_save_first") : null;
        internal static LocalizedText GuestSaveEntryDetails => _clientGame?.LastAutoEnterInfo;
        public static bool CanHostReenterGame => Role == LobbyRole.Host && _hostSession != null && _hostSession.State == SessionState.Lobby && !IsLocalInGameMode();

        /// <summary>客人在标题页点击“进入游戏”：自动重新进入房主正在进行的游戏。</summary>
        public static void EnterGameFromPanel()
        {
            if (!CanEnterGameFromPanel || _clientGame == null) return;
            _status = Localized("session.entering_game");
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
                if (gm.SceneTranslationManager?.IsTransitionInProgress != false ||
                    !RespawnCheckpointObjects.TryGetActiveScene(gm, out var root) || !AvatarStateUtil.CanLoadGameplayScene(root.SceneName)) return false;
                sceneName = root.SceneName;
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

        private static void AddLocalSystemChat(UiMessage message) => _chat.AddLocalizedSystem(message.Render, Time.unscaledTime);

        private static void AddSystemChat(SystemChatMsg message) =>
            _chat.AddLocalizedSystem(() => message.Render(RenderSystemChat), Time.unscaledTime);

        private static string RenderSystemChat(string key, string[] args)
        {
            if (args.Length == 0) return Localization.T(key);
            var displayArgs = new object[args.Length];
            for (int i = 0; i < args.Length; i++)
            {
                // Keep nickname markup literal and prevent an argument from starting a new chat line.
                displayArgs[i] = args[i].Replace("<", "<\u200B").Replace("\r\n", " ")
                    .Replace('\r', ' ').Replace('\n', ' ').Replace('\u2028', ' ').Replace('\u2029', ' ');
            }
            return Localization.T(key, displayArgs);
        }

        private static void AddPlayerChatToLog(byte sender, string text)
        {
            if (!ProtocolValidation.IsPlayerId(sender) || string.IsNullOrEmpty(text)) return;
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

        private static void HostBroadcastSystemChat(string key, params string[] args)
        {
            var message = new SystemChatMsg { Key = key, Args = Array.ConvertAll(args, arg => TruncateUtf8(arg, SystemChatMsg.MaxArgBytes)) };
            AddSystemChat(message);
            try { _hostSession?.BroadcastSystemChat(message); }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning($"[Chat] {key}: {ex.Message}"); }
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
            if (!ProtocolValidation.IsPlayerId(playerId)) return false;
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

        private static void SetGatherNotice(UiMessage message, float seconds = 6f)
        {
            _gatherNotice = message;
            _gatherNoticeUntil = Time.unscaledTime + seconds;
            string rendered = message?.Render() ?? string.Empty;
            if (!string.IsNullOrEmpty(rendered)) InariOnlinePlugin.Log.LogInfo("[Gather] " + rendered);
        }

        public static string GetPlayerDisplayName(byte playerId) => GetSteamPlayerName(playerId) ?? Localization.T("lobby.teammate", playerId);

        private static object PlayerNameArgument(byte playerId) => (object)GetSteamPlayerName(playerId) ?? Localized("lobby.teammate", playerId);

        private static string SystemChatPlayerName(byte playerId, ulong steamId) =>
            SteamGateway.GetPersonaName(steamId) ?? $"P{playerId}";

        private static string GetSteamPlayerName(byte playerId)
        {
            try
            {
                if (Role != LobbyRole.None && playerId == LocalPlayerIdValue) return SteamGateway.LocalPersonaName;
                ulong steamId = Role == LobbyRole.Host ? HostVoiceSteamId(playerId) :
                    VoiceEngine.HasPeer(playerId) ? VoiceEngine.GetPeerSteamId(playerId) : Lobby?.GetPeerIdentity(playerId) ?? 0;
                if (steamId != 0) return SteamGateway.GetPersonaName(steamId);
            }
            catch (Exception) { }
            return null;
        }

        private static void ResetGatherState()
        {
            _guestGatherVisibleSince.Clear();
            _bossTargets.Clear();
            _gatherTransfers.Reset();
            _lastGatherTransfer = 0;
            _guestGatherArrival = null;
            _guestStartedGather = 0;
            _guestStartedGatherDeadline = 0f;
            _pendingHostTp.Active = false;
            _pendingGuestTp.Active = false;
            _gather.Cancel();
            _lastGatherStateSent.Clear();
            _lastCatchUpStateSent.Clear();
            _lastCatchUpStateSentAt.Clear();
            _nextBossScan = 0f;
            _hostSelfInBoss = false;
            SelfInBossFight = false;
            BossFightActive = false;
            CanGoToBoss = false;
            ClearGatherPrompt();
            _gatherNotice = null;
            _gatherNoticeUntil = 0f;
        }

        private static void ClearGatherPrompt()
        {
            PendingInvite = null;
            PendingInviteDeadline = 0f;
        }

        private static void BroadcastGatherResolved(GatherResolvedMsg result)
        {
            if (result == null || _hostSession?.State != SessionState.InGame || result.RoundId != _hostSession.RoundId) return;
            if (PendingInvite != null && result.ClosesPrompt(PendingInvite.InviteId, 0)) ClearGatherPrompt();
            var bytes = result.Encode();
            _hostSession.GetJoinedPlayerIds(_joinedScratch);
            foreach (var id in _joinedScratch) TrySendHostRule(id, bytes);
        }

        private static void BroadcastGatherEnd(uint inviteId, byte reason) => BroadcastGatherResolved(new GatherResolvedMsg
        {
            RoundId = _hostSession.RoundId, InviteId = inviteId, Responder = byte.MaxValue, Reason = reason
        });

        private static void EndGatherInvite(GatherInvite invite, byte reason)
        {
            if (invite.Summoner == PlayerId.Host || PendingInvite?.InviteId == invite.InviteId)
                ShowGatherEnd(reason);
            BroadcastGatherEnd(invite.InviteId, reason);
        }

        private static void ShowGatherEnd(byte reason)
        {
            if (reason == GatherResolveReason.Expired) SetGatherNotice(Localized("notice.gather_expired_short"));
            else if (reason == GatherResolveReason.Cancelled) SetGatherNotice(Localized("notice.gather_cancelled"));
        }

        private static void ClearCatchUpUi()
        {
            CatchUpCanUse = false; CatchUpRemainingUses = 0; CatchUpGap = 0;
            CatchUpForceActive = false; CatchUpForceRemaining = 0f;
            CatchUpSelfIndex = 0; CatchUpActiveIndex = 0;
            _catchUpUiRoundId = 0;
        }

        private static CatchUpStateMsg BuildCatchUpState(PlayerId player, float now)
        {
            var msg = new CatchUpStateMsg { RoundId = _hostSession?.RoundId ?? 0 };
            if (_catchUpEngine == null) return msg;
            try
            {
                _catchUpEngine.EnsurePlayer(player);
                var ps = _catchUpEngine.GetState(player);
                int active = _catchUpEngine.ActiveRespawnPointIndex;
                int self = ps.RespawnPointIndex;
                int gap = Math.Max(0, active - self);
                int remaining = _catchUpEngine.CatchUp.LimitMode == CatchUpLimitMode.None ? -1 : _catchUpEngine.GetRemainingTeleports(player, now);
                bool ready = CanStartCatchUp(player.Value, now);
                float? force = ready ? _catchUpEngine.GetForceTeleportRemaining(player, now) : null;
                bool can = _catchUpEngine.ActiveCheckpoint.Index > 0 && ready &&
                    _catchUpEngine.CheckCatchUpTeleport(player, now).Success;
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
            bool changed = _catchUpUiRoundId != st.RoundId || CatchUpSelfIndex != st.SelfIndex ||
                CatchUpActiveIndex != st.ActiveIndex || CatchUpGap != st.Gap ||
                CatchUpRemainingUses != st.RemainingUses || CatchUpCanUse != ((st.Flags & 1) != 0) ||
                CatchUpForceActive != ((st.Flags & 2) != 0 || st.ForceRemainingMs > 0) ||
                Mathf.Abs(CatchUpForceRemaining - st.ForceRemainingMs / 1000f) > 0.01f;
            _catchUpUiRoundId = st.RoundId;
            CatchUpSelfIndex = st.SelfIndex; CatchUpActiveIndex = st.ActiveIndex; CatchUpGap = st.Gap;
            CatchUpRemainingUses = st.RemainingUses;
            CatchUpCanUse = (st.Flags & 1) != 0;
            CatchUpForceActive = (st.Flags & 2) != 0 || st.ForceRemainingMs > 0;
            CatchUpForceRemaining = st.ForceRemainingMs / 1000f;
            if (changed)
                InariOnlinePlugin.Log.LogInfo($"[CatchUp] UI state round={st.RoundId} self={st.SelfIndex} active={st.ActiveIndex} gap={st.Gap} remaining={st.RemainingUses} canUse={CatchUpCanUse} forceMs={st.ForceRemainingMs}");
        }

        private static bool SameCatchUpState(CatchUpStateMsg a, CatchUpStateMsg b)
        {
            return a != null && b != null && a.RoundId == b.RoundId && a.SelfIndex == b.SelfIndex && a.ActiveIndex == b.ActiveIndex && a.Gap == b.Gap &&
                   a.RemainingUses == b.RemainingUses && a.ForceRemainingMs == b.ForceRemainingMs && a.Flags == b.Flags;
        }

        // ---- 房间可见性 / 密码 / 踢人 ----

        public static void ToggleRoomVisibilityFromUi()
        {
            if (Role == LobbyRole.None)
            {
                _roomIsPublic = !_roomIsPublic;
                _status = _roomIsPublic ? Localized("lobby.new_public") : Localized("lobby.new_private");
                return;
            }
            if (Role != LobbyRole.Host || Lobby == null || Busy) return;
            bool target = !_roomIsPublic;
            if (Lobby.SetVisibility(target))
            {
                _roomIsPublic = target;
                HostBroadcastSystemChat(target ? "chat.system.visibility_public" : "chat.system.visibility_private");
                _status = target ? Localized("lobby.visibility_changed_public") : Localized("lobby.visibility_changed_private");
            }
            else _status = Localized("lobby.visibility_change_failed");
        }

        public static void SetRoomPasswordFromUi(string password)
        {
            if (Role == LobbyRole.None)
            {
                _roomPassword = password ?? string.Empty;
                _status = _roomPassword.Length > 0 ? Localized("lobby.new_password_enabled") : Localized("lobby.new_password_disabled");
                return;
            }
            if (Role != LobbyRole.Host || Lobby == null || Busy) return;
            string requested = password ?? string.Empty;
            byte[] proof = requested.Length == 0 ? Array.Empty<byte>() : RoomPassword.ComputeProof(requested, Lobby.PasswordSalt);
            if (!Lobby.UpdatePassword(proof)) { _status = Localized("lobby.password_update_failed"); return; }
            _roomPassword = requested;
            _admission?.SetPassword(proof);
            HostBroadcastSystemChat(_roomPassword.Length > 0 ? "chat.system.password_set" : "chat.system.password_cleared");
            _status = _roomPassword.Length > 0 ? Localized("lobby.password_set_new_players") : Localized("lobby.password_cleared");
        }

        public static void ClearRoomPasswordFromUi() => SetRoomPasswordFromUi(string.Empty);

        public static void KickMemberFromUi(ulong steamId, string displayName = null)
        {
            if (Role != LobbyRole.Host || Lobby == null || Busy || _admission == null || steamId == SteamGateway.LocalSteamId) return;
            string name = string.IsNullOrEmpty(displayName) ? steamId.ToString(CultureInfo.InvariantCulture) : displayName;
            if (!Lobby.IsMember(steamId) && !_hostPump.TryGetPlayerIdBySteam(steamId, out _))
            {
                _status = Localized("lobby.member_gone", name);
                return;
            }
            _admission.Kick(steamId);
            _hostGame?.ForgetReconnectPosition(steamId);
            bool closed = _hostPump.Revoke(steamId);
            string key = closed ? "lobby.kick_member" : "lobby.restrict_member";
            _status = Localized(key, name);
            HostBroadcastSystemChat(key, name);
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

        private static bool IsGameSceneReadyNow(string scene)
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null || gm.PlayerStateMachine == null) return false;
                if (gm.PlayMode != PlayMode.GameMode) return false;
                return gm.SceneTranslationManager?.IsTransitionInProgress == false &&
                    RespawnCheckpointObjects.TryGetActiveScene(gm, out var root) && root.SceneName == scene;
            }
            catch (Exception) { return false; }
        }

        private static void ScheduleLocalTeleport(PendingLocalTeleport p, string sceneName, float x, float y,
            uint inviteId = 0, ulong gatherTransferId = 0, ulong catchUpReservationId = 0, bool forced = false)
        {
            p.Active = true;
            p.Scene = sceneName;
            p.X = x; p.Y = y;
            p.Deadline = Time.unscaledTime + GatherTransferTracker.LocalTimeoutSeconds;
            p.ReadyAt = 0f;
            p.MoveRequested = false;
            p.CrossedScene = false;
            p.RetryUntil = 0f;
            p.InviteId = inviteId;
            p.GatherTransferId = gatherTransferId;
            p.IsCatchUp = catchUpReservationId != 0;
            p.GoToBoss = !p.IsCatchUp && inviteId == 0;
            p.Forced = forced;
            p.CatchUpReservationId = catchUpReservationId;
            p.RoleTag = p == _pendingHostTp ? "host" : "guest";
        }

        private static bool IsValidTeleportTarget(string scene, float x, float y) =>
            ProtocolValidation.IsCheckpointPosition(x, y) && AvatarStateUtil.CanLoadGameplayScene(scene);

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
                p.CrossedScene = true;
                gm.MoveScene(p.Scene, skipTransition: false, isLoad: true);
                return true;
            }
            catch (Exception ex)
            {
                InariOnlinePlugin.Log.LogWarning("[Gather] 切换场景异常：" + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        private static void FinishPendingTeleport(PendingLocalTeleport p, bool isHost, GatherLanding landing, string why, UiMessage notice = null)
        {
            p.Active = false;
            if (p.IsCatchUp) CompletePendingCatchUp(p, isHost, landing == GatherLanding.ArrivedTarget);
            else
            {
                var position = default(Vector3);
                if (landing != GatherLanding.Failed)
                {
                    if (IsGameSceneReadyNow(p.Scene))
                        position = Singleton<GameManager>.Instance.PlayerStateMachine.transform.position;
                    else landing = GatherLanding.Failed;
                }
                if (isHost)
                {
                    byte reason = landing == GatherLanding.FallbackSpawn ? GatherResolveReason.FallbackSpawn
                        : landing == GatherLanding.Failed ? GatherResolveReason.Failed
                        : p.GoToBoss ? GatherResolveReason.GoToBoss : GatherResolveReason.Accepted;
                    BroadcastGatherResolved(MakeGatherResult(0, p.InviteId, reason, p.Scene, position.x, position.y));
                }
                else SendGuestGatherArrival(p.GatherTransferId, landing, p.Scene, position.x, position.y);
            }

            if (landing == GatherLanding.Failed)
            {
                SetGatherNotice(notice ?? Localized("notice.teleport_failed"), 8f);
                InariOnlinePlugin.Log.LogWarning($"[Gather] 传送失败：{why ?? "目的地没有可站立的地面"}（{p.RoleTag} scene={p.Scene} pos=({p.X:0.0},{p.Y:0.0})）");
                return;
            }
            if (landing == GatherLanding.FallbackSpawn) notice = Localized("notice.default_spawn_fallback");
            SetGatherNotice(notice ?? (p.IsCatchUp
                ? (p.Forced ? Localized("notice.teleport_catch_up_forced") : Localized("notice.teleport_catch_up"))
                : (p.GoToBoss ? Localized("notice.teleport_go_to_boss") : Localized("notice.teleport_to_summoner"))), 6f);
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

        private static bool TryTeleportToSceneSpawn(PendingLocalTeleport p, bool isHost)
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm?.PlayerStateMachine == null || !RespawnCheckpointObjects.TryGetActiveScene(gm, out var root) ||
                    root.SceneName != p.Scene) return false;
                Vector3 sp = root.GetSpawnPoint();
                if (sp == Vector3.zero && (p.IsCatchUp || !CoopWorldQuery.HasSceneSpawnPoint(root))) return false;
                if (isHost || p.IsCatchUp)
                    return CoopWorldQuery.TeleportLocalPlayerSafe(gm.PlayerStateMachine, sp, out _, requireGround: !p.IsCatchUp);
                return _clientGame?.TeleportLocalPlayerTo(sp.x, sp.y, requireGround: true) == true;
            }
            catch (Exception) { return false; }
        }

        private static void TickPendingTeleport(PendingLocalTeleport p, bool isHost, float now)
        {
            if (!p.Active) return;
            var gm = Singleton<GameManager>.Instance;
            var machine = gm?.PlayerStateMachine;
            if ((!isHost && _clientGame?.HasActiveTempSave != true) || machine?.CurrentStateType == PlayerStateType.Dead ||
                (!p.IsCatchUp && (machine?.Entity?.IsDead == true || RespawnRuleRuntime.WaitingRespawn)) ||
                (p.IsCatchUp && CoopRuntime.Rules?.CatchUpEnabled != true))
            {
                FinishPendingTeleport(p, isHost, GatherLanding.Failed, "teleport cancelled",
                    p.IsCatchUp ? Localized("notice.catch_up_cancelled") : null);
                return;
            }
            if (now >= p.Deadline)
            {
                FinishPendingTeleport(p, isHost, GatherLanding.Failed, "scene switch timed out", Localized("notice.scene_switch_timeout"));
                return;
            }
            if (!IsValidTeleportTarget(p.Scene, p.X, p.Y))
            {
                FinishPendingTeleport(p, isHost, GatherLanding.Failed, "unknown target scene", Localized("notice.scene_unknown"));
                return;
            }
            if (!p.MoveRequested)
            {
                if (gm?.PlayMode != PlayMode.GameMode || gm.SceneTranslationManager?.IsTransitionInProgress != false ||
                    !RespawnCheckpointObjects.TryGetActiveScene(gm, out var root)) return;
                // 已经在目标场景且加载完成 → 不重复 MoveScene，直接等待落地
                if (root.SceneName != p.Scene)
                {
                    if (!TryStartPendingSceneMove(p))
                    {
                        FinishPendingTeleport(p, isHost, GatherLanding.Failed, "scene switch failed", Localized("notice.scene_switch_failed"));
                        return;
                    }
                    SetGatherNotice(Localized("notice.scene_switching", p.Scene), 30f);
                    return;
                }
                p.MoveRequested = true;
                InariOnlinePlugin.Log.LogInfo($"[Gather] 已处于目标场景 {p.Scene}（{p.RoleTag}），无需切换，准备传送");
            }
            if (!IsGameSceneReadyNow(p.Scene)) return;
            if ((p.CrossedScene || p.IsCatchUp) && p.ReadyAt <= 0f) { p.ReadyAt = now + 0.35f; return; }
            if (now < p.ReadyAt) return;

            bool ok;
            string failWhy = null;
            if (isHost)
            {
                ok = CoopWorldQuery.TeleportLocalPlayerSafe(machine, new Vector3(p.X, p.Y, 0f),
                    out failWhy, requireGround: !p.IsCatchUp);
            }
            else
            {
                ok = _clientGame.TeleportLocalPlayerTo(p.X, p.Y, requireGround: !p.IsCatchUp);
                if (!ok) failWhy = "目的地没有可站立的地面（场景加载后仍无法落地）";
            }
            if (ok && p.IsCatchUp) ok = ConfirmLocalLanding(p);
            if (!ok && (p.CrossedScene || p.IsCatchUp))
            {
                // 场景刚加载时流式/物理碰撞可能尚未稳定：短暂重试目标坐标；期间若角色不在可行走地面（旧场景坐标留在新场景会掉虚空），先救回当前场景默认出生点
                if (p.RetryUntil <= 0f) p.RetryUntil = now + 2.5f;
                if (now < p.RetryUntil)
                {
                    if (p.CrossedScene && !IsLocalPlayerOnGround()) TryTeleportToSceneSpawn(p, isHost);
                    p.ReadyAt = now + 0.4f;
                    return;
                }
                // 重试后仍无地面（或坐标本身在本地世界不可站立）：回退到当前场景默认出生点，绝不回滚到旧场景坐标导致掉虚空
                if (p.CrossedScene && TryTeleportToSceneSpawn(p, isHost))
                {
                    FinishPendingTeleport(p, isHost, p.IsCatchUp ? GatherLanding.Failed : GatherLanding.FallbackSpawn,
                        "已回退到场景默认出生点", Localized("notice.default_spawn_fallback"));
                    return;
                }
            }
            FinishPendingTeleport(p, isHost, ok ? GatherLanding.ArrivedTarget : GatherLanding.Failed, failWhy);
        }

        private static void TickPendingHostTeleport(float now) => TickPendingTeleport(_pendingHostTp, true, now);
        private static void TickPendingGuestTeleport(float now) => TickPendingTeleport(_pendingGuestTp, false, now);

        private static GatherResolvedMsg MakeGatherResult(byte player, uint invite, byte reason, string scene = "", float x = 0f, float y = 0f)
        {
            bool landed = reason == GatherResolveReason.Accepted || reason == GatherResolveReason.GoToBoss || reason == GatherResolveReason.FallbackSpawn;
            return new GatherResolvedMsg
            {
                RoundId = _hostSession.RoundId, InviteId = invite, Responder = player,
                Accepted = reason != GatherResolveReason.Declined && reason != GatherResolveReason.Unavailable,
                Teleported = landed, Reason = reason, SceneName = landed ? scene : string.Empty, X = landed ? x : 0f, Y = landed ? y : 0f
            };
        }

        private static void ShowGatherResult(GatherResolvedMsg result, byte localPlayer)
        {
            bool self = result.Responder == localPlayer;
            string key = result.Reason switch
            {
                GatherResolveReason.Accepted => self ? "notice.teleport_to_summoner" : "notice.gather_player_arrived",
                GatherResolveReason.GoToBoss => self ? "notice.teleport_go_to_boss" : "notice.gather_player_arrived",
                GatherResolveReason.FallbackSpawn => self ? "notice.default_spawn_fallback" : "notice.gather_player_fallback",
                GatherResolveReason.Failed => self ? "notice.gather_failed" : "notice.gather_player_failed",
                GatherResolveReason.TimedOut => self ? "notice.gather_receipt_timeout" : "notice.gather_player_receipt_timeout",
                GatherResolveReason.Declined => self ? "notice.gather_rejecting" : "notice.gather_declined",
                GatherResolveReason.Unavailable => self ? "notice.gather_in_boss" : null,
                _ => null
            };
            if (key != null)
                SetGatherNotice(self ? Localized(key) : Localized(key, PlayerNameArgument(result.Responder)));
        }

        private static void HostStartGatherTeleport(byte player, uint invite,
            (string Scene, float X, float Y) target, float now)
        {
            if (player == 0)
            {
                if (!_pendingHostTp.Active)
                {
                    ScheduleLocalTeleport(_pendingHostTp, target.Scene, target.X, target.Y, inviteId: invite);
                    return;
                }
            }
            else if (_team.IsPresent(player) && !_guestCatchUps.ContainsKey(player) && !_gatherTransfers.IsPending(player))
            {
                var command = _gatherTransfers.Begin(player, _hostSession.RoundId, invite, target.Scene, target.X, target.Y, now);
                if (command != null)
                {
                    if (!TrySendHostRule(player, command.Encode())) FinishGuestGatherTransfer(_gatherTransfers.Fail(player));
                    return;
                }
            }
            var failed = MakeGatherResult(player, invite, GatherResolveReason.Failed);
            BroadcastGatherResolved(failed);
            ShowGatherResult(failed, 0);
        }

        private static void HostReceiveGatherArrival(byte player, GatherArrivalMsg arrival) =>
            FinishGuestGatherTransfer(_gatherTransfers.Receive(player, arrival, Time.unscaledTime));

        private static void HostPollGatherTransfers(float now)
        {
            for (byte player = 1; player < ProtocolConstants.MaxPlayers; player++)
                FinishGuestGatherTransfer(_gatherTransfers.Poll(player, now));
        }

        private static void FinishGuestGatherTransfer(GatherResolvedMsg result)
        {
            if (result == null) return;
            if (result.Teleported)
            {
                try { PlayerCloneService.ApplyGatherLanding(result.Responder, new Vector2(result.X, result.Y)); }
                catch (Exception ex) { InariOnlinePlugin.Log.LogWarning($"[Avatar] 应用 P{result.Responder} 落点异常：{ex.Message}"); }
            }
            if (TryGetRulePose(result.Responder, Time.unscaledTime, out var pose))
                HostApplyGuestAvatar(result.Responder, pose.Avatar);
            BroadcastGatherResolved(result);
            ShowGatherResult(result, 0);
        }

        private static void HostApplyGuestAvatar(byte player, AvatarStateMsg avatar)
        {
            if (!_guestGatherVisibleSince.ContainsKey(player) || !_gatherTransfers.TryApplyPose(player, avatar.Seq)) return;
            try { PlayerCloneService.ApplyAvatarState(player, avatar); }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning($"[Avatar] 应用客人 P{player} 姿态异常：{ex.Message}"); }
        }

        private static void HostRemoveGatherPlayer(byte player)
        {
            _guestGatherVisibleSince.Remove(player);
            _lastGatherStateSent.Remove(player);
            FinishGuestGatherTransfer(_gatherTransfers.RemovePlayer(player));
            ExpireGather(Time.unscaledTime);
            var invite = _gather.ActiveInvite;
            _gather.RemovePlayer(new PlayerId(player));
            if (invite != null && _gather.ActiveInvite == null)
                EndGatherInvite(invite, invite.Summoner.Value == player ? GatherResolveReason.Cancelled : GatherResolveReason.Completed);
        }

        private static void GuestReceiveGatherTeleport(GatherTeleportMsg msg)
        {
            if (msg.TransferId <= _lastGatherTransfer) return;
            _lastGatherTransfer = msg.TransferId;
            _guestGatherArrival = null;
            if (PendingInvite?.InviteId == msg.InviteId) ClearGatherPrompt();
            if (_pendingGuestTp.Active || _clientGame?.HasActiveTempSave != true || !IsValidTeleportTarget(msg.SceneName, msg.X, msg.Y))
            {
                SendGuestGatherArrival(msg.TransferId, GatherLanding.Failed);
                SetGatherNotice(Localized("notice.gather_failed"));
                return;
            }
            ScheduleLocalTeleport(_pendingGuestTp, msg.SceneName, msg.X, msg.Y, inviteId: msg.InviteId, gatherTransferId: msg.TransferId);
        }

        private static void SendGuestGatherArrival(ulong transfer, GatherLanding landing, string scene = "", float x = 0f, float y = 0f)
        {
            if (_clientSession?.State != SessionState.InGame) return;
            bool landed = landing != GatherLanding.Failed;
            if (landed) SendGuestRulePose();
            var receipt = new GatherArrivalMsg
            {
                RoundId = _clientSession.RoundId, TransferId = transfer, Landing = landing, AvatarSequence = landed ? _avatarSeq : (ushort)0,
                SceneName = landed ? scene : string.Empty, X = landed ? x : 0f, Y = landed ? y : 0f
            };
            _guestGatherArrival = TrySendGuestRule(receipt.Encode()) ? null : receipt;
        }

        private static void GuestReceiveGatherResult(GatherResolvedMsg result)
        {
            byte self = _clientSession.LocalPlayerId;
            bool closesPrompt = result.ClosesPrompt(PendingInvite?.InviteId ?? 0, self);
            if (closesPrompt) ClearGatherPrompt();
            if (GatherResolveReason.EndsInvite(result.Reason))
            {
                bool summoned = _guestStartedGather == result.InviteId;
                if (summoned)
                {
                    _guestStartedGather = 0;
                    _guestStartedGatherDeadline = 0f;
                }
                if (summoned || closesPrompt) ShowGatherEnd(result.Reason);
                return;
            }
            if (result.Reason == GatherResolveReason.TimedOut && result.Responder == self)
            {
                if (_pendingGuestTp.Active && !_pendingGuestTp.IsCatchUp && _pendingGuestTp.InviteId == result.InviteId)
                    _pendingGuestTp.Active = false;
                _guestGatherArrival = null;
            }
            ShowGatherResult(result, self);
        }

        // ---- 房主：BOSS 战状态扫描 + 召集处理 ----

        /// <summary>
        /// 汇总“谁在 BOSS 战中”：房主自己按房主世界扫描；客人按客人本机 AvatarState 上报的 FlagInBossFight
        /// （客人本地世界与房主世界各自独立，客人触发的 BOSS 战在房主世界可能尚未开战，必须以客人上报为准）。
        /// </summary>
        private static void HostCollectBossFightPlayers(List<PlayerId> dst, out bool active)
        {
            dst.Clear();
            _bossTargets.Clear();
            _hostSelfInBoss = false;
            bool hostAnyStarted = false;
            if (TryGetHostGatherPosition(out var hostPosition) && CoopWorldQuery.GetLocalPlayerBossFightState(out hostAnyStarted))
            {
                _hostSelfInBoss = true;
                dst.Add(PlayerId.Host);
                _bossTargets.Add(PlayerId.Host, hostPosition);
            }
            float now = Time.unscaledTime;
            _hostSession.GetJoinedPlayerIds(_joinedScratch);
            foreach (byte pid in _joinedScratch)
            {
                if (!TryGetRulePose(pid, now, out var pose) || !_gatherTransfers.CanApplyPose(pid, pose.Avatar.Seq)) continue;
                bool visible = _guestGatherVisibleSince.TryGetValue(pid, out float visibleSince) && pose.At > visibleSince;
                var avatar = pose.Avatar;
                if (!GatherRuleEngine.IsEligibleBossPose(_team.IsPresent(pid), visible, avatar, now - pose.At) ||
                    !AvatarStateUtil.CanLoadGameplayScene(avatar.SceneName)) continue;
                var player = new PlayerId(pid);
                dst.Add(player);
                _bossTargets.Add(player, (avatar.SceneName, avatar.PosX, avatar.PosY));
            }
            active = hostAnyStarted || dst.Count != 0;
        }

        private static bool TryGetHostGatherPosition(out (string Scene, float X, float Y) target)
        {
            target = default;
            var gm = Singleton<GameManager>.Instance;
            var machine = gm?.PlayerStateMachine;
            if (gm?.PlayMode != PlayMode.GameMode || gm.SceneTranslationManager?.IsTransitionInProgress != false ||
                RespawnRuleRuntime.ObserveLife(machine) != TeamPlayerObservation.Alive ||
                !RespawnCheckpointObjects.TryGetActiveScene(gm, out var root)) return false;
            var position = machine.transform.position;
            target = (root.SceneName, position.x, position.y);
            return IsValidTeleportTarget(target.Scene, target.X, target.Y);
        }

        private static void ExpireGather(float now)
        {
            if (_gather.Tick(now, out var expired)) EndGatherInvite(expired, GatherResolveReason.Expired);
        }

        private static void HostPollGather()
        {
            if (_hostSession?.State != SessionState.InGame || InBossChallenge) return;
            float now = Time.unscaledTime;
            ExpireGather(now);
            HostPollGatherTransfers(now);

            if (now < _nextBossScan) return;
            _nextBossScan = now + 0.25f;

            var inFight = _hostBossScratch;
            HostCollectBossFightPlayers(inFight, out bool active);
            if (active != BossFightActive || inFight.Count != _lastBossFightCount || _hostSelfInBoss != SelfInBossFight)
            {
                _lastBossFightCount = inFight.Count;
                InariOnlinePlugin.Log.LogInfo($"[Gather] 房主汇总 BOSS 战状态：active={active} hostSelf={_hostSelfInBoss} inFight=[{string.Join(",", inFight.ConvertAll(p => p.Value.ToString()))}]");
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
                if (!_team.IsPresent(pid)) continue;
                bool guestInFight = inFight.Contains(new PlayerId(pid));
                byte packet = (byte)((active ? 1 : 0) | (guestInFight ? 2 : 0) | (goTarget << 2));
                if (_lastGatherStateSent.TryGetValue(pid, out var last) && last == packet) continue;
                var msg = new GatherStateMsg { RoundId = _hostSession.RoundId, SelfInBossFight = guestInFight, BossActive = active, GoTarget = goTarget };
                if (TrySendHostRule(pid, msg.Encode())) _lastGatherStateSent[pid] = packet;
            }
        }

        private static void HostStartGather(PlayerId summoner)
        {
            if (InBossChallenge) return;
            if (_hostSession?.State != SessionState.InGame)
            {
                SetGatherNotice(Localized("notice.gather_requires_game"));
                return;
            }
            float now = Time.unscaledTime;
            ExpireGather(now);
            var inFight = _hostBossScratch;
            HostCollectBossFightPlayers(inFight, out bool active);
            BossFightActive = active;
            SelfInBossFight = _hostSelfInBoss;
            var res = _gather.TryStartGather(summoner, now, inFight.Contains(summoner));
            if (!res.Success)
            {
                if (summoner == PlayerId.Host)
                    SetGatherNotice(Localized(res.Error == GatherError.AlreadyActive ? "notice.gather_already_active" : "notice.gather_not_eligible"));
                return;
            }
            var invite = _gather.ActiveInvite;
            var message = new GatherInviteMsg
            {
                RoundId = _hostSession.RoundId, InviteId = res.InviteId, Summoner = summoner.Value,
                RemainingMs = (ushort)(GatherRuleEngine.GatherDurationSeconds * 1000)
            };
            if (_hostRoundScene.InRound && _gather.RecordDelivery(PlayerId.Host, _hostSelfInBoss, now))
            {
                PendingInvite = message;
                PendingInviteDeadline = invite.ExpiresAtSeconds;
            }
            var inviteBytes = message.Encode();
            _hostSession.GetJoinedPlayerIds(_joinedScratch);
            foreach (byte pid in _joinedScratch)
            {
                var player = new PlayerId(pid);
                bool inBoss = inFight.Contains(player);
                if (_team.IsPresent(pid) && _gather.CanDeliver(player, inBoss, now) && TrySendHostRule(pid, inviteBytes))
                    _gather.RecordDelivery(player, inBoss, now);
            }
            int sent = invite.RecipientCount;
            _gather.FinishDelivery();
            ShowGatherStarted(summoner.Value, sent);
            if (summoner != PlayerId.Host)
                TrySendHostRule(summoner.Value, new GatherStartedMsg { RoundId = message.RoundId, InviteId = invite.InviteId, Recipients = (byte)sent }.Encode());
        }

        private static void ShowGatherStarted(byte summoner, int recipients)
        {
            SetGatherNotice(recipients > 0 ? Localized("notice.gather_started", PlayerNameArgument(summoner), recipients)
                : Localized("notice.gather_started_no_targets"));
        }

        private static void HostHandleGatherResponse(byte pid, GatherResponseMsg msg)
        {
            if (_hostSession?.State != SessionState.InGame) return;
            float now = Time.unscaledTime;
            ExpireGather(now);
            var responder = new PlayerId(pid);
            var invite = _gather.ActiveInvite;
            if (!msg.Accept && _gather.TryCancel(responder, msg.InviteId))
            {
                EndGatherInvite(invite, GatherResolveReason.Cancelled);
                return;
            }
            HostCollectBossFightPlayers(_hostBossScratch, out _);
            var res = _gather.TryRespond(responder, msg.InviteId, msg.Accept, now, _hostBossScratch.Contains(responder));
            if (!res.Success)
            {
                if (pid == 0) SetGatherNotice(res.Error == GatherError.InBossFight
                    ? Localized("notice.gather_in_boss") : Localized("notice.gather_invalid"));
                if (res.Error != GatherError.InBossFight) return;
                BroadcastGatherResolved(MakeGatherResult(pid, msg.InviteId, GatherResolveReason.Unavailable));
            }
            else if (!msg.Accept)
            {
                var declined = MakeGatherResult(pid, msg.InviteId, GatherResolveReason.Declined);
                BroadcastGatherResolved(declined);
                ShowGatherResult(declined, 0);
            }
            else if (_bossTargets.TryGetValue(res.TargetPlayer, out var target))
            {
                HostStartGatherTeleport(pid, msg.InviteId, target, now);
            }
            else
            {
                BroadcastGatherResolved(MakeGatherResult(pid, msg.InviteId, GatherResolveReason.Failed));
                SetGatherNotice(Localized("notice.gather_target_missing"));
            }
            if (_gather.ActiveInvite == null) BroadcastGatherEnd(msg.InviteId, GatherResolveReason.Completed);
        }

        private static void HostHandleBossGo(byte pid)
        {
            if (InBossChallenge) return;
            if (_hostSession?.State != SessionState.InGame || (pid == 0 ? _pendingHostTp.Active : _gatherTransfers.IsPending(pid))) return;
            var player = new PlayerId(pid);
            var inFight = _hostBossScratch;
            HostCollectBossFightPlayers(inFight, out bool active);
            var res = _gather.TryGoToBoss(player, inFight.Contains(player), active, inFight);
            if (!res.Success)
            {
                if (pid == 0)
                    SetGatherNotice(Localized(res.Error == GatherError.InBossFight ? "notice.boss_already" :
                        res.Error == GatherError.NoBossFight ? "notice.boss_none" : "notice.boss_no_target"));
                else TrySendHostRule(pid, MakeGatherResult(pid, 0, GatherResolveReason.Failed).Encode());
                return;
            }
            HostStartGatherTeleport(pid, 0, _bossTargets[res.TargetPlayer], Time.unscaledTime);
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
                if (!ProtocolValidation.IsValidRules(newRules))
                {
                    InariOnlinePlugin.Log.LogWarning("[Session] 房间规则超出协议范围，保留当前设置");
                    return;
                }
                var settings = new RulesUpdateMsg { Rules = newRules }.Encode();
                if (settings.AsSpan().SequenceEqual(_localRuleSettings)) return;
                _localRuleSettings = settings;
                _hostSession.BroadcastRulesUpdate(newRules);
                ApplyGameplayRules(newRules);
                RebuildCatchUpEngine(newRules);
                try { InariOnline.Game.Coop.CoopBalanceRuntime.RefreshAllInScene(); } catch (Exception) { }
                InariOnlinePlugin.Log.LogInfo("[Session] 房主更新房间规则并已实时下发给客人（全员共同剧情=" + (RoomCoopCutscene ? "开" : "关") + "）");
            }
        }

        public static void RequestGatherFromUi()
        {
            if (ActiveGatherRemaining > 0f) return;
            if (Role == LobbyRole.Host) HostStartGather(PlayerId.Host);
            else if (TrySendGuestRule(SimpleExtraMessages.GatherRequest(_clientSession?.RoundId ?? 0)))
                SetGatherNotice(Localized("notice.gather_requesting"), 3f);
        }

        public static void GoToBossFromUi()
        {
            if (Role == LobbyRole.Host) HostHandleBossGo(0);
            else if (TrySendGuestRule(SimpleExtraMessages.BossGoRequest(_clientSession?.RoundId ?? 0)))
                SetGatherNotice(Localized("notice.boss_requesting"), 3f);
        }

        public static void CancelGatherFromUi()
        {
            if (!CanCancelGather) return;
            if (Role == LobbyRole.Host)
                HostHandleGatherResponse(0, new GatherResponseMsg { InviteId = _gather.ActiveInvite.InviteId, Accept = false });
            else TrySendGuestRule(new GatherResponseMsg
            {
                RoundId = _clientSession.RoundId, InviteId = _guestStartedGather, Accept = false
            }.Encode());
        }

        public static void RespondInviteFromUi(bool accept)
        {
            var inv = PendingInvite;
            if (inv == null || Time.unscaledTime >= PendingInviteDeadline) return;
            var response = new GatherResponseMsg { RoundId = inv.RoundId, InviteId = inv.InviteId, Accept = accept };
            if (Role == LobbyRole.Host)
            {
                ClearGatherPrompt();
                HostHandleGatherResponse(0, response);
            }
            else if (TrySendGuestRule(response.Encode()))
            {
                ClearGatherPrompt();
                SetGatherNotice(accept ? Localized("notice.gather_accepting") : Localized("notice.gather_rejecting"), 3f);
            }
        }

        private static void TryBeginHostLoad(string sceneName)
        {
            if (_hostSession == null || _hostSession.State != SessionState.Lobby || _outgoingHandoff != null || _hostAwaitingOldLeave != null) return;
            bool challenge = BossChallengeRound.IsScene(sceneName);
            if (challenge && sceneName != _hostChallengeScene) return;
            if (_hostSession.JoinedPlayerCount == 0)
            {
                if (challenge)
                {
                    _holdChallengeBoss = false;
                    return;
                }
                _hostBeginLoadPending = true;
                _status = Localized("session.waiting_for_guest_connection");
                return;
            }
            _hostBeginLoadPending = false;
            if (_hostSession.BeginLoad(sceneName, challenge ? BossChallengeRound.ChallengeMode : BossChallengeRound.StoryMode))
            {
                if (challenge) _challengeFailedOpenEntry = false;
                _status = Localized("session.starting_notify_guests");
                InariOnlinePlugin.Log.LogInfo($"[Session] 房主进入游戏场景 {sceneName}，广播 BeginLoad，等待客人 LoadComplete");
            }
            else if (challenge) FailHostChallengeEntry(RoundEndReason.LoadFailed);
        }

        private static bool ObserveHostRoundScene()
        {
            if (_hostSession == null) return false;
            if (PollHostChallengeEntry()) return false;
            bool inGame = IsHostInGameScene(out var sceneName);
            if (inGame && BossChallengeRound.IsScene(sceneName) && sceneName != _hostChallengeScene) inGame = false;
            bool wasInRound = _hostRoundScene.InRound;
            bool titleReady = false;
            if (!inGame && (wasInRound || _hostChallengeScene != null))
            {
                var gm = Singleton<GameManager>.Instance;
                titleReady = gm?.PlayMode == PlayMode.MenuMode && gm.SceneTranslationManager?.IsLoadingScene != true &&
                    gm.SceneTranslationManager?.IsTransitionInProgress != true && IsMainMenuSceneLoaded();
            }
            if (titleReady) _hostChallengeScene = null;
            _hostSession.HostSceneReady = inGame;
            if (_hostRoundScene.Observe(inGame, titleReady))
            {
                _hostBeginLoadPending = false;
                if (_hostSession.State == SessionState.InGame || _hostSession.State == SessionState.Loading)
                    _hostSession.SuspendSessionToLobby("host returned to title");
                else RespawnRuleRuntime.ResetForSession();
            }
            if (inGame && !wasInRound) TryBeginHostLoad(sceneName);
            if (inGame && _hostBeginLoadPending && _hostSession.JoinedPlayerCount > 0) TryBeginHostLoad(sceneName);
            return inGame;
        }

        private static string LoadRecoveryKey(RoundEndReason reason) => reason == RoundEndReason.LoadTimedOut
            ? "ui.lobby.round_load_timeout" : "ui.lobby.round_load_failed";

        private static bool IsSafeForLateJoin()
        {
            var gm = Singleton<GameManager>.Instance;
            return Lobby.AllowLateJoin && _hostSession.HostSceneReady && gm?.PlayMode == PlayMode.GameMode &&
                gm.SceneTranslationManager?.IsLoadingScene == false && !BossFightActive &&
                _cutsceneGates.Count == 0 && !CoopWorldQuery.IsLocalCutsceneActive();
        }

        private static bool CanOpenHostEntry(SessionState state) =>
            !ChallengeEntryClosed() &&
            LobbyPublication.CanOpenEntry(state, state == SessionState.InGame && IsSafeForLateJoin());

        private static void SyncHostLobbyState(SessionState state)
        {
            if (Lobby?.Role != LobbyRole.Host || _outgoingHandoff != null || _hostAwaitingOldLeave != null) return;
            bool joinable = CanOpenHostEntry(state);
            _admission.AllowNewJoins = joinable;
            string phase = LobbyPublication.StateName(state);
            if (Lobby.LobbyState != phase || Lobby.IsJoinable != joinable) Lobby.SetLobbyState(phase, joinable);
        }

        public static void Poll()
        {
            CoopClientGame.PollGuestSaveCleanup();
            if (!InariOnlinePlugin.State.OnlineEntryAvailable) return;

            if (!Attached) TryAttach();
            if (!OnlineEntryReady) return;

            SteamGateway.Pump();
            if (Role == LobbyRole.Guest && _clientGame?.HasActiveTempSave == true)
                RespawnRuleRuntime.Tick(Time.unscaledTime); // 死亡惩罚倒计时
            BossChallengeRuntime.ExpireGuestHazards();
            try { VoiceEngine.Tick(); } catch (Exception) { } // M8 语音采集/转发/解码播放
            uint combatScene = CombatSyncRuntime.GetLocalScene();
            ShurikenFxRuntime.Tick(combatScene);

            float now = Time.unscaledTime;
            float networkDelta = Time.unscaledDeltaTime;
            if (now >= _nextRelayPoll)
            {
                _nextRelayPoll = now + 2f;
                RefreshRelayStatus();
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
                if (_migratedHostAwaitingTitle && IsMainMenuSceneLoaded()) _migratedHostAwaitingTitle = false;
                bool inGame = _hostAwaitingOldLeave == null && !_migratedHostAwaitingTitle && ObserveHostRoundScene();
                if (_hostSession != null) SyncHostLobbyState(_hostSession.State);
                _hostSession?.SetCombatScene(combatScene);
                _hostAdapter?.Poll();
                _admission?.Tick();
                _hostSession?.Tick(networkDelta);
                TickHostHandoff(now);
                if (Role != LobbyRole.Host) return;
                if (_outgoingHandoff == null && _hostAwaitingOldLeave == null && now >= _nextLobbyMetaMaintain)
                {
                    _nextLobbyMetaMaintain = Time.unscaledTime + 1f;
                    if (Lobby.HostedLobbyOwnerChanged())
                    {
                        CloseFailedHandoff();
                        return;
                    }
                    if (Lobby.MaintainHostMetadata() && _status.Key == "lobby.handoff_open_retry")
                        _status = Localized("lobby.handoff_new_host");
                }
                if (_hostAwaitingOldLeave != null || _migratedHostAwaitingTitle) return;
                RegisterHostPlayerIfNeeded();
                PollHostChallenge(now);
                HostPollGather();
                if (inGame)
                {
                    RespawnRuleRuntime.Tick(now);
                    if (!InBossChallenge)
                    {
                        EnsureCatchUpEngine();
                        HostPollCheckpoints(now);
                    }
                }
                HostPollTeamWipe(now, inGame);
                if (!InBossChallenge) HostPollCatchUp(now);
                HostPollCutsceneGates(now);
                TickPendingHostTeleport(now);
                if (_hostSession != null) SyncHostLobbyState(_hostSession.State);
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
                if (!_migrationWaiting && _guestHandoff == null && _joinApprovalWaiting)
                {
                    if (now >= _joinApprovalStartedAt + LobbyAdmission.ApprovalSeconds + PumpProtocol.JoinTimeoutSeconds + PumpProtocol.HelloTimeoutSeconds)
                    {
                        LeaveRoom(Localized("lobby.approval_expired"));
                        return;
                    }
                    if (_joinApprovalRetryAt > 0f && now >= _joinApprovalRetryAt)
                    {
                        _joinApprovalRetryAt = 0f;
                        StartClientTunnel(isRetry: true);
                    }
                }
                if (!_joinApprovalWaiting && !_migrationWaiting && _guestHandoff == null && _clientRetryAt > 0f && now >= _clientRetryAt)
                {
                    _clientRetryAt = 0f;
                    StartClientTunnel(isRetry: true);
                }
                _clientPump?.Poll();
                _clientSession?.SetCombatScene(_clientGame?.HasActiveTempSave == true && IsLocalInGameMode() ? combatScene : 0);
                _clientTransport?.Poll();
                _clientSession?.Tick(networkDelta);
                if (_clientSession?.State == SessionState.InGame)
                    _clientGame?.TickSaveEntry();
                PollGuestGameplayRules(now, _clientGame?.HasActiveTempSave == true);
                if (PendingInvite != null && now >= PendingInviteDeadline)
                {
                    ClearGatherPrompt();
                    SetGatherNotice(Localized("notice.gather_expired_short"));
                }
                if (_guestAutoLeaveAt > 0f && Time.unscaledTime >= _guestAutoLeaveAt)
                {
                    _guestAutoLeaveAt = 0f;
                    LeaveRoom(_guestAutoLeaveStatus);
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
            CutsceneSync.Tick(now);
        }

        private static string RefreshRelayStatus()
        {
            bool ready = SteamGateway.RequestRelayAccess(out var relayText);
            _relayStatus = ready ? Localized("diag.relay_ready") : Localized("diag.relay_pending");
            if (ready != RelayReady)
                InariOnlinePlugin.Log.LogInfo("[Online] 中继网络访问 " + (ready ? "就绪" : "未就绪") + "：" + relayText);
            RelayReady = ready;
            return relayText;
        }

        private static void TryAttach()
        {
            if (!SteamGateway.IsReady()) return;
            var state = InariOnlinePlugin.State;
            if (state.Fingerprint == null) return;
            try
            {
                SteamGateway.LogSink = msg =>
                {
                    if (msg?.StartsWith("[Lobby] 搜索完成，", StringComparison.Ordinal) == true) InariOnlinePlugin.Log.LogDebug(msg);
                    else InariOnlinePlugin.Log.LogInfo(msg);
                };
                InariOnline.Game.Coop.EntitySyncRuntime.Log = msg => InariOnlinePlugin.Log.LogInfo(msg);
                InariOnline.Game.Coop.EntitySyncRuntime.OnHostEntitySpawned = spawn =>
                {
                    try { _hostSession?.BroadcastSpawn(spawn); } catch (Exception) { }
                };
                InariOnline.Game.Coop.EntitySyncRuntime.OnHostEntityDespawned = (id, reason) =>
                {
                    try { _hostSession?.BroadcastDespawn(new EntityDespawnMsg { EntityId = id, Reason = reason }); } catch (Exception) { }
                };
                Lobby = new SteamLobbyService(state.Fingerprint.ShortTag, Localization.T);
                Lobby.InviteJoinRequested += OnInviteJoinRequested;
                Lobby.MemberDeparted += OnSteamMemberDeparted;
                _personaCallback = Callback<PersonaStateChange_t>.Create(OnPersonaStateChanged);
                string relayText = RefreshRelayStatus();
                _status = Localized("status.steam_ready");
                InariOnlinePlugin.Log.LogInfo($"[Online] Steam 已附着：appId={SteamGateway.AppId} overlay={SteamGateway.IsOverlayEnabled} relay={relayText}");
                Attached = true;
                Localization.ApplyLanguage();
                ParseLaunchArgsOnce();
            }
            catch (Exception ex)
            {
                DisposeLobby();
                _status = Localized("error.steam_attach_failed", Localized("error.see_log"));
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
            if (HasLocalChallengeScene())
            {
                ShowChallengeNotice("session.boss_challenge_return_first");
                return;
            }
            Busy = true;
            try
            {
                LeaveLocalSession();
                _lastInviteMessage = null;
                _status = Localized("lobby.creating");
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
                        if (attempt == 0 && ex is LobbyOperationException { CanRetry: true })
                        {
                            _status = Localized("lobby.steam_retry");
                            InariOnlinePlugin.Log.LogWarning("[Online] 创建大厅 NoConnection，2 秒后自动重试一次");
                            await Task.Delay(2000);
                            continue;
                        }
                        break;
                    }
                }
                if (lastError != null) throw lastError;
                if (!OnlineEntryReady) return;
                UiMessage listenerError;
                try
                {
                    StartHostTunnel();
                    if (Lobby.OpenHostedLobby())
                    {
                        _status = Localized("lobby.ready", Lobby.MaxPlayers, id);
                        return;
                    }
                    listenerError = Localized("lobby.open_failed");
                    InariOnlinePlugin.Log.LogError("[Online] OpenHostedLobby 失败");
                }
                catch (Exception ex)
                {
                    listenerError = LobbyError(ex);
                    InariOnlinePlugin.Log.LogError("[Online] StartHostTunnel 失败：" + ex);
                }
                Lobby?.Leave();
                LeaveLocalSession();
                _status = Localized("lobby.listener_failed", listenerError);
            }
            catch (Exception ex)
            {
                _status = Localized("lobby.create_failed", LobbyError(ex));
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
                _status = Localized("lobby.searching");
                var list = await Lobby.SearchAsync();
                SearchResults = list;
                _status = list.Count == 0 ? Localized("lobby.no_joinable_rooms") : Localized("lobby.search_found", list.Count);
            }
            catch (Exception ex)
            {
                _status = Localized("lobby.search_failed", LobbyError(ex));
                InariOnlinePlugin.Log.LogWarning("[Online] SearchFromUi：" + ex.Message);
            }
            finally { Busy = false; }
        }

        public static async void JoinFromUi(ulong lobbyId, string password = null)
        {
            if (!OnlineEntryReady || Busy) return;
            if (Lobby.Role != LobbyRole.None)
            {
                _status = Localized("lobby.already_joined");
                return;
            }
            _joinApprovalWaiting = false;
            Busy = true;
            try
            {
                LeaveLocalSession();
                _status = Localized("lobby.joining", lobbyId);
                await Lobby.JoinAsync(lobbyId, password);
                if (OnlineEntryReady && Lobby.Role == LobbyRole.Guest)
                {
                    if (_kickedLobbyId != 0 && lobbyId != _kickedLobbyId) _kickedLobbyId = 0;
                    _joinAttemptId = NewNonce();
                    _status = Localized("lobby.joined_waiting_tunnel");
                    StartClientTunnel();
                }
            }
            catch (Exception ex)
            {
                _status = Localized("lobby.join_failed", LobbyError(ex));
                InariOnlinePlugin.Log.LogWarning("[Online] JoinFromUi：" + ex.Message);
                if (Lobby != null && Lobby.Role == LobbyRole.None) LeaveLocalSession();
                if (ex is LobbyPasswordException passwordError)
                {
                    try { JoinPasswordPrompt?.Invoke(lobbyId, passwordError.Incorrect); } catch (Exception) { }
                }
            }
            finally { Busy = false; }
        }

        public static void InviteFromUi()
        {
            if (!OnlineEntryReady || Lobby.Role != LobbyRole.Host) return;
            Lobby.OpenInviteDialog();
            if (!SteamGateway.IsOverlayEnabled) _status = Localized("ui.lobby.overlay_disabled");
        }

        public static void SetReadyFromUi(bool ready)
        {
            Lobby?.SetMyReady(ready);
        }

        public static void LeaveFromUi(string statusOverride = null) =>
            LeaveRoom(statusOverride == null ? null : UiMessage.Raw(statusOverride));

        private static void LeaveRoom(UiMessage statusOverride)
        {
            if (Role == LobbyRole.Host)
            {
                if (BeginHostHandoff(statusOverride)) return;
                HostNotifyClose("lobby.host_closed", "host closed the room");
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
            Busy = false;
            _status = statusOverride ?? Localized("lobby.left");
        }

        private static bool BeginHostHandoff(UiMessage leaveStatus)
        {
            if (_outgoingHandoff != null || _hostAwaitingOldLeave != null) return true;
            var candidate = _hostSession?.FindMigrationCandidate(Lobby.IsMember);
            if (candidate == null) return false;
            try
            {
                if (!Lobby.TryCreateHandoff(candidate.SteamId, _admission.GetKickedSteamIds(), _hostSession.Rules, out _outgoingHandoff))
                {
                    _status = Localized("lobby.handoff_policy_failed");
                    return true;
                }
                Busy = true;
                _admission.Paused = true;
                _handoffLeaveStatus = leaveStatus;
                _handoffDeadline = Time.unscaledTime + LobbyHandoff.PrepareSeconds;
                _handoffRetryAt = 0f;
                _handoffRecoveryDeadline = _handoffDepartureDeadline = 0f;
                _transferRequested = false;
                _handoffAborting = !Lobby.PrepareHandoff(_outgoingHandoff);
                if (!_handoffAborting)
                {
                    _hostSession.NotifyHostMigrating(_outgoingHandoff.Successor, _outgoingHandoff.PlanDigest);
                    HostBroadcastSystemChat("chat.system.handoff_paused");
                }
                _status = _handoffAborting ? Localized("lobby.handoff_restoring") : Localized("lobby.handoff_waiting_for_successor", candidate.PlayerId);
            }
            catch (Exception ex)
            {
                _handoffAborting = true;
                _status = Localized("lobby.handoff_prepare_failed");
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
                    bool graceElapsed = now >= _handoffDepartureDeadline;
                    if (!Lobby.CanOpenAfterHandoff(_hostAwaitingOldLeave, graceElapsed))
                    {
                        if (graceElapsed) CloseFailedHandoff();
                        return;
                    }
                    bool opened = Lobby.SetLobbyState("lobby", true);
                    _hostAwaitingOldLeave = null;
                    Busy = false;
                    _status = Localized(opened ? "lobby.handoff_new_host" : "lobby.handoff_open_retry");
                    AddLocalSystemChat(_status);
                    return;
                }

                var handoff = _outgoingHandoff;
                bool committed = _handoffDepartureDeadline > 0f ? Lobby.HasCommittedHandoffOwner(handoff) : Lobby.ConfirmHandoff(handoff);
                if (committed)
                {
                    if (_handoffDepartureDeadline == 0f) _handoffDepartureDeadline = now + LobbyHandoff.OldHostLeaveGraceSeconds;
                    if (now < _handoffDepartureDeadline && !Lobby.HandoffObservedByGuests(handoff)) return;
                    Lobby.LeaveForMigration();
                    var result = _handoffLeaveStatus ?? Localized("lobby.handoff_left");
                    LeaveLocalSession();
                    Busy = false;
                    _status = result;
                    return;
                }
                if (_handoffDepartureDeadline > 0f) _handoffDepartureDeadline = 0f;

                if (_handoffAborting || now >= _handoffDeadline || Lobby.HandoffSuccessorUnavailable(handoff))
                {
                    RecoverHostHandoff(handoff, now);
                    return;
                }
                if (Lobby.GetCurrentOwnerSteamId() != handoff.OldHost) return;

                string response = Lobby.HandoffResponse(handoff);
                bool candidateConnected = _hostPump.TryGetPlayerIdBySteam(handoff.Successor, out var slot) &&
                    _hostSession.TryGetPeer(slot.Value, out var peer) && peer.Connected && peer.Joined && peer.SteamId == handoff.Successor;
                if (response == "!" + handoff.ReadyValue || (!_transferRequested && !candidateConnected))
                {
                    RecoverHostHandoff(handoff, now);
                    return;
                }
                if (_transferRequested || response != handoff.ReadyValue) return;
                _transferRequested = Lobby.TransferLobbyOwnership(handoff);
                _handoffAborting = !_transferRequested;
                _handoffDeadline = now + LobbyHandoff.CommitSeconds;
                _status = _transferRequested ? Localized("lobby.handoff_confirming_owner") : Localized("lobby.handoff_owner_refused");
            }
            catch (Exception ex)
            {
                InariOnlinePlugin.Log.LogWarning("[Migration] 移交处理失败：" + ex.Message);
                if ((_handoffDepartureDeadline > 0f && now >= _handoffDepartureDeadline) ||
                    (_handoffRecoveryDeadline > 0f && now >= _handoffRecoveryDeadline) ||
                    (_handoffDepartureDeadline == 0f && now >= _handoffDeadline + LobbyHandoff.RecoverySeconds))
                {
                    CloseFailedHandoff();
                    return;
                }
                _status = Localized("lobby.handoff_error");
                _handoffRetryAt = now + 1f;
            }
        }

        private static void RecoverHostHandoff(LobbyHandoff handoff, float now)
        {
            _handoffAborting = true;
            if (_handoffRecoveryDeadline == 0f) _handoffRecoveryDeadline = now + LobbyHandoff.RecoverySeconds;
            var state = _hostSession.State;
            bool joinable = CanOpenHostEntry(state);
            switch (Lobby.RecoverHandoff(handoff, LobbyPublication.StateName(state), joinable, now >= _handoffRecoveryDeadline))
            {
                case LobbyHandoffRecovery.Restored:
                    _outgoingHandoff = null;
                    _handoffLeaveStatus = null;
                    _admission.AllowNewJoins = joinable;
                    _admission.Paused = false;
                    Busy = false;
                    _status = Localized("lobby.handoff_restored");
                    HostBroadcastSystemChat("lobby.handoff_cancelled");
                    break;
                case LobbyHandoffRecovery.Failed:
                    CloseFailedHandoff();
                    break;
                default:
                    _status = Localized("lobby.handoff_restore_retry");
                    break;
            }
        }

        private static void CloseFailedHandoff()
        {
            HostNotifyClose("lobby.host_closed", "host handoff failed");
            try
            {
                Lobby.Leave();
                LeaveLocalSession();
            }
            finally
            {
                Busy = false;
                _status = Localized("lobby.handoff_unconfirmed");
            }
        }

        private static void HostNotifyClose(string key, string reason)
        {
            try
            {
                if (_hostSession != null && _hostSession.State != SessionState.Closed)
                {
                    HostBroadcastSystemChat(key);
                    _hostSession.EndSession(reason);
                    _hostTransport?.Poll();
                    _hostTransport?.Poll();
                    InariOnlinePlugin.Log.LogInfo($"[Session] 房主关闭房间，已向客人发送 SessionEnd：{reason}");
                }
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[Session] 发送 SessionEnd 失败：" + ex.Message); }
        }

        // ------------------------------------------------------------------ 房主迁移（客人侧 / 新房主侧）

        private static bool HandleHostGone(string reason)
        {
            if (_migrationWaiting || Lobby?.HostDepartureConfirmed() != true) return false;
            _migrationWaiting = true;
            if (_guestHandoff == null) _migrationDeadline = Time.unscaledTime + 15f;
            _clientRetryAt = 0f;
            _clientRetryScheduled = false;
            if (_guestHandoff == null)
            {
                try { Lobby.CloseEntryAfterHostLoss(); }
                catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[Migration] 无法关闭遗留大厅入口：" + ex.Message); }
            }
            _status = Localized("lobby.handoff_waiting_for_host");
            InariOnlinePlugin.Log.LogInfo("[Migration] " + reason);
            return true;
        }

        private static void TickGuestHandoff(float now)
        {
            if (now < _nextGuestHandoffPoll) return;
            _nextGuestHandoffPoll = now + 0.25f;
            try
            {
                if (_migrationWaiting && _followedHandoff != null)
                {
                    if (TryRestoreFollowedHandoff()) return;
                    if (now >= _handoffRetryAt)
                    {
                        _handoffRetryAt = now + 1f;
                        Lobby.ReturnHandoffOwnership(_followedHandoff);
                    }
                }
                if (Lobby.TryReadHandoff(out var handoff) && Lobby.IsHandoffAuthorized(handoff, _guestHandoff, _hostHandoffNotice))
                {
                    ulong local = SteamGateway.LocalSteamId;
                    bool selected = handoff.Successor == local && _admittedHostNonce == handoff.OldNonce;
                    if (_guestHandoff?.Encoded != handoff.Encoded)
                    {
                        _guestHandoff = handoff;
                        _guestHandoffFailed = false;
                        _handoffRetryAt = 0f;
                        _migrationDeadline = now + LobbyHandoff.GuestWaitSeconds;
                    }
                    if (selected && !_guestHandoffFailed && _guestAutoLeaveAt == 0f) Lobby.RespondToHandoff(handoff, ready: true);
                    ulong owner = Lobby.GetCurrentOwnerSteamId();
                    if (owner == local)
                    {
                        if (selected && !_guestHandoffFailed && _guestAutoLeaveAt == 0f) BecomeMigratedHost(handoff, now);
                        else if (now >= _handoffRetryAt)
                        {
                            _handoffRetryAt = now + 1f;
                            Lobby.ReturnHandoffOwnership(handoff);
                        }
                    }
                    else if (_guestAutoLeaveAt == 0f && Lobby.FollowHandoff(handoff))
                    {
                        try { Lobby.RespondToHandoff(handoff, ready: true); }
                        catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[Migration] 无法确认已跟随移交：" + ex.GetType().Name); }
                        ResetGuestForHandoff();
                        _followedHandoff = handoff;
                        _joinAttemptId = NewNonce();
                        _guestHandoff = null;
                        _hostHandoffNotice = null;
                        _migrationWaiting = false;
                        if (Lobby.TryRefreshJoinPassword()) ResumeMigratedGuest();
                        else RequireHandoffPassword();
                    }
                    else if (owner != 0 && owner != handoff.OldHost) HandleHostGone("Steam 大厅所有权已变化");
                }
                else if ((_guestHandoff != null || _migrationWaiting) && Lobby.HasRestoredHost())
                {
                    bool reconnect = _guestHandoffFailed || _clientSession == null || _clientSession.State == SessionState.Closed;
                    _guestHandoff = null;
                    _hostHandoffNotice = null;
                    _guestHandoffFailed = false;
                    _migrationWaiting = false;
                    _hostLostChecks = 0;
                    _status = Localized("lobby.handoff_cancelled");
                    if (reconnect && _guestAutoLeaveAt == 0f && !_joinApprovalWaiting)
                    {
                        if (Lobby.TryRefreshJoinPassword()) StartClientTunnel(isRetry: true);
                        else RequireHandoffPassword();
                    }
                }
            }
            catch (Exception ex)
            {
                InariOnlinePlugin.Log.LogWarning("[Migration] 无法确认移交状态：" + ex.Message);
            }
            if (Role != LobbyRole.Guest) return;
            if ((_migrationWaiting || _guestHandoff != null) && now >= _migrationDeadline)
                LeaveRoom(Localized("lobby.handoff_unconfirmed"));
            else if (_migrationReconnectDeadline > 0f && now >= _migrationReconnectDeadline)
                LeaveRoom(Localized("lobby.handoff_reconnect_timeout"));
        }

        private static bool TryRestoreFollowedHandoff()
        {
            if (_followedHandoff == null || !Lobby.TryFollowRestoredHandoff(_followedHandoff)) return false;
            ResetGuestForHandoff();
            _followedHandoff = null;
            _migrationWaiting = false;
            _joinAttemptId = NewNonce();
            if (Lobby.TryRefreshJoinPassword()) ResumeMigratedGuest();
            else RequireHandoffPassword();
            return true;
        }

        private static void RequireHandoffPassword()
        {
            if (_handoffPasswordRequired) return;
            _handoffPasswordRequired = true;
            _status = Localized("lobby.handoff_password_required");
            _joinApprovalWaiting = false;
            _joinApprovalRetryAt = _clientRetryAt = 0f;
            _clientRetryScheduled = false;
            _migrationReconnectDeadline = Time.unscaledTime + 60f;
            OpenHandoffPasswordPrompt();
        }

        internal static void OpenHandoffPasswordPrompt() => OpenHandoffPasswordPrompt(incorrect: false);

        private static void OpenHandoffPasswordPrompt(bool incorrect)
        {
            if (!HandoffPasswordNeeded) return;
            ulong id = Lobby.CurrentLobbyId;
            ulong nonce = Lobby.SessionNonce;
            HandoffPasswordPrompt?.Invoke(incorrect, password =>
            {
                if (!HandoffPasswordNeeded || Lobby.CurrentLobbyId != id || Lobby.SessionNonce != nonce) return;
                if (Lobby.TryRefreshJoinPassword(password)) ResumeMigratedGuest();
                else OpenHandoffPasswordPrompt(incorrect: true);
            });
        }

        private static void ResumeMigratedGuest()
        {
            _handoffPasswordRequired = false;
            _migrationReconnectDeadline = Time.unscaledTime + PumpProtocol.JoinTimeoutSeconds * 2 +
                PumpProtocol.HelloTimeoutSeconds + LobbyAdmission.ApprovalSeconds + 5f;
            _status = Localized("lobby.handoff_reconnecting");
            AddLocalSystemChat(_status);
            StartClientTunnel();
        }

        private static void ResetGuestForHandoff()
        {
            try { _clientGame?.ExitSaveToMainMenu(); } catch (Exception) { }
            DisposeClientTunnel();
            CoopRuntime.ResetSession();
            CanGoToBoss = false; SelfInBossFight = false; BossFightActive = false;
            _joinApprovalWaiting = false;
            _joinApprovalRetryAt = 0f;
            _clientRetryAt = 0f;
            _clientRetryScheduled = false;
            _hostLostChecks = 0;
            _pendingHostGoneReason = null;
            _admittedHostNonce = 0;
            _handoffPasswordRequired = false;
            TunnelReady = false;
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
                _handoffDepartureDeadline = now + LobbyHandoff.OldHostLeaveGraceSeconds;
                _status = Localized("lobby.handoff_waiting_for_departure");
            }
            catch (Exception ex)
            {
                DisposeHostTunnel();
                CoopRuntime.ResetSession();
                _guestHandoffFailed = true;
                _migrationWaiting = true;
                _migrationDeadline = now + LobbyHandoff.GuestWaitSeconds;
                _handoffRetryAt = now;
                _status = Localized("lobby.handoff_returning_owner");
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
                _status = Localized("lobby.approval_requested", name, LobbyAdmission.ApprovalSeconds);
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
            // 会话层（M4）：隧道之上跑 Join/Ready/Load/StartSession + 输入/快照/事件/基线
            _hostAdapter = new HostPacketAdapter(_hostTransport, _hostPump);
            _hostGame = new CoopHostGame(HostVoiceSteamId);
            var localRules = BuildRules();
            _localRuleSettings = new RulesUpdateMsg { Rules = localRules }.Encode();
            var options = new HostOptions
            {
                MaxPlayers = (byte)Lobby.MaxPlayers,
                TickRate = 60,
                SnapshotHz = 20,
                GameBuildHash = BuildHashFromTag(fp.ShortTag),
                Rules = handoff?.Rules ?? localRules,
                BuildStorySync = _hostGame.BuildStorySync,
                SupportsBossChallenge = BossChallengeRuntime.Available,
                BossChallengeEntryClosed = ChallengeEntryClosed,
                CombatClockMs = CombatClockMs,
                CombatAttackPower = HostCombatAttackPower,
                Admission = _admission
            };
            _hostSession = new HostSession(_hostAdapter, _hostGame, options);
            AttachHostChallenge();
            CoopRuntime.Rules = _hostSession.Rules;
            _hostRoundScene.Reset();
            _hostBeginLoadPending = false;
            _hostSession.PlayerJoined += pid =>
            {
                ulong steamId = 0;
                if (_hostSession.TryGetPeer(pid, out var peer))
                {
                    steamId = peer.SteamId;
                    CoopRuntime.Players.BindConnection(new PlayerId(pid), peer.CombatConnection);
                    Lobby?.PublishPeerIdentity(pid, steamId);
                }
                if (VoiceAllowed)
                {
                    VoiceEngine.BindHostPeer(pid, HostVoiceSteamId(pid));
                    PublishVoiceRoster();
                }
                _team.Add(pid);
                _catchUpEngine?.EnsurePlayer(new PlayerId(pid));
                TunnelReady = true;
                _status = Localized("ui.lobby.guests_connected", _hostSession.JoinedPlayerCount + 1, Lobby.MaxPlayers);
                InariOnlinePlugin.Log.LogInfo($"[Session] 客人 P{pid} 已加入会话（状态 {_hostSession.State}）");
                if (handoff != null) SendNewHostNotice(pid);
                HostBroadcastSystemChat("chat.system.player_joined", SystemChatPlayerName(pid, steamId));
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
                _bubbleText[pid] = null;
                _bubbleUntil[pid] = 0f;
                RemoveGuestRuleState(pid, disconnected: true);
                InariOnlinePlugin.Log.LogInfo($"[Session] 客人 P{pid} 离开会话：{reason}（状态 {_hostSession.State}）");
                HostBroadcastSystemChat("chat.system.player_left", SystemChatPlayerName(pid, steamId));
                TunnelReady = _hostSession.JoinedPlayerCount > 0;
                _status = _hostSession.JoinedPlayerCount > 0
                    ? Localized("session.room_members_remaining", _hostSession.JoinedPlayerCount)
                    : Localized("ui.lobby.waiting_for_guests");
            };
            _hostSession.StateChanged += st =>
            {
                if (st == SessionState.InGame || (st == SessionState.Lobby && _pendingChallengeScene == null))
                    _holdChallengeBoss = false;
                SyncHostLobbyState(st);
                if (st != SessionState.InGame) ClearCombatRound();
                if (st == SessionState.Loading) StartVoiceRound();
                else if (st == SessionState.Lobby || st == SessionState.Closed)
                {
                    VoiceEngine.EndRound();
                    bool keepHostSave = _hostRoundScene.InRound && !IsMainMenuSceneLoaded();
                    ResetGameplayRound(resumeDeath: st == SessionState.Closed && keepHostSave,
                        keepHostSave: st == SessionState.Lobby && keepHostSave);
                }
                if (st == SessionState.InGame) BeginHostNetworkRound();
                InariOnlinePlugin.Log.LogInfo($"[Session] 房主会话状态 -> {st}");
                if (st == SessionState.Loading)
                {
                    _status = Localized("ui.lobby.waiting_for_guest_load");
                    HostBroadcastSystemChat("chat.system.host_started");
                }
                else if (st == SessionState.InGame)
                {
                    _status = Localized("ui.lobby.host_in_game");
                    HostBroadcastSystemChat("chat.system.coop_started");
                    try { InariOnline.Game.Coop.CoopBalanceRuntime.RefreshAllInScene(); } catch (Exception) { }
                }
                else if (st == SessionState.Lobby)
                {
                    _hostGame.ResetRound();
                    _hostBeginLoadPending = _hostRoundScene.InRound && _hostSession.JoinedPlayerCount == 0;
                    if (_hostChallengeScene != null && _hostSession.LastRoundEndReason is RoundEndReason.LoadFailed or RoundEndReason.LoadTimedOut)
                        _challengeFailedOpenEntry = true;
                    string key = _hostSession.LastRoundEndReason switch
                    {
                        RoundEndReason.HostReturned => "chat.local.host_round_ended",
                        RoundEndReason.ChallengeReload => "session.boss_challenge_reloading",
                        _ => LoadRecoveryKey(_hostSession.LastRoundEndReason)
                    };
                    _status = Localized(key);
                    if (_hostSession.LastRoundEndReason != RoundEndReason.ChallengeReload) HostBroadcastSystemChat(key);
                }
            };
            _hostSession.BaselineSent += (pid, id) => InariOnlinePlugin.Log.LogDebug($"[Session] 已向 P{pid} 下发基线 #{id}");
            _hostSession.BaselineSendFailed += (pid, err) => InariOnlinePlugin.Log.LogWarning($"[Session] P{pid} 基线发送失败：{err}");
            _hostSession.StorySyncFailed += (pid, err) => InariOnlinePlugin.Log.LogWarning($"[StorySync] P{pid} 同步失败，将重试：{err}");
            _hostSession.PlayerLoadFailed += (pid, reason) => InariOnlinePlugin.Log.LogWarning($"[Session] P{pid} 加载失败：{reason}");
            _hostSession.GatherRequested += pid => HostStartGather(new PlayerId(pid));
            _hostSession.GatherResponded += HostHandleGatherResponse;
            _hostSession.GatherArrivalReceived += HostReceiveGatherArrival;
            _hostSession.BossGoRequested += HostHandleBossGo;
            _hostSession.ChatSendRequested += (pid, msg) => HostAcceptChat(pid, msg != null ? msg.Text : string.Empty);
            _hostSession.CutsceneTriggerReceived += HostReceiveCutscene;
            _hostSession.SavePresenceReceived += (pid, inSave) =>
            {
                _hostGame?.SetPlayerInSave(pid, inSave);
                HostObservePresence(pid, inSave);
            };
            _hostSession.PlayerPresenceReceived += (pid, inGame) =>
            {
                if (inGame) _guestGatherVisibleSince.TryAdd(pid, Time.unscaledTime);
                else _guestGatherVisibleSince.Remove(pid);
                InariOnlinePlugin.Log.LogInfo($"[Presence] 客人 P{pid} {(inGame ? "进入游戏" : "退出存档回到标题")}");
                try { _hostGame?.SetPlayerPresent(pid, inGame); } catch (Exception) { }
            };
            _hostSession.RespawnPointActivatedReceived += HostReceiveCheckpoint;
            _hostSession.DeathStateReceived += HostReceiveLife;
            _hostSession.CatchUpArrivalReceived += HostReceiveCatchUpArrival;
            _hostSession.CatchUpRequested += HostHandleCatchUpRequest;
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
                if (HostObserveGuestPose(pid, msg)) HostApplyGuestAvatar(pid, msg);
            };
            AttachGameplayRules();
            ResetGatherState();
            ResetChatState();
            AddLocalSystemChat(Localized("ui.lobby.room_created"));

            TunnelReady = false;
            _tunnelInfo = Localized("diag.tunnel.host_listening", _hostTransport.LocalPort);
            InariOnlinePlugin.Log.LogInfo($"[Tunnel] 房主隧道已启动：SNS 监听 socket={_snsListener.ListenSocket.m_HSteamListenSocket}，LNL 回环端口={_hostTransport.LocalPort}");
        }

        private static void SendNewHostNotice(byte playerId)
        {
            try
            {
                _hostSession.SendSystemChat(playerId, new SystemChatMsg
                {
                    Key = "chat.system.host_changed",
                    Args = new[] { TruncateUtf8(SystemChatPlayerName(0, Lobby.HostSteamId), SystemChatMsg.MaxArgBytes) }
                });
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning($"[Chat] P{playerId}: {ex.Message}"); }
        }

        private static void OnHostPeerOpened(PlayerIdValue player, ulong steamId)
        {
            InariOnlinePlugin.Log.LogInfo($"[Tunnel] 客人 P{player.Value}（SteamID {steamId}）通过隧道握手，等待 LiteNetLib 连接…");
            _status = Localized("session.player_connecting", player.Value);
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

        private static void TryScheduleClientRetry(UiMessage reason)
        {
            bool wasConnected = TunnelReady;
            TunnelReady = false;
            if (_clientRetryScheduled || _migrationWaiting || _handoffPasswordRequired || _guestAutoLeaveAt > 0f || Role != LobbyRole.Guest) return;
            if (Lobby.HostDepartureConfirmed())
            {
                _pendingHostGoneReason = reason.Render();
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
            _status = Localized("lobby.retry_delay", reason, delay.ToString("0.#", CultureInfo.InvariantCulture));
            if (wasConnected) AddLocalSystemChat(_status);
        }

        private static void StartClientTunnel(bool isRetry = false)
        {
            try { OpenClientTunnel(isRetry); }
            catch (Exception ex)
            {
                DisposeClientTunnel(preserveGame: isRetry);
                InariOnlinePlugin.Log.LogWarning("[Tunnel] 无法建立客人隧道：" + ex.Message);
                TryScheduleClientRetry(Localized("error.connection_failed"));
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
                ModVersion = GameBuildCatalog.WireCompatibleVersion,
                PasswordProof = Lobby.PasswordProof
            };
            _clientPump = new ClientPump(_clientLink, hello);
            _clientPump.Opened += OnClientPumpOpened;
            _clientPump.Rejected += OnClientPumpRejected;

            _clientTransport = new LiteNetTransport();
            _clientTransport.StartClient();
            _clientPump.AttachLiteNet(new IPEndPoint(IPAddress.Loopback, _clientTransport.LocalPort));
            _clientTransport.PeerConnected += OnClientLiteNetConnected;
            _clientTransport.PacketReceived += (_, channel, data) =>
                InariOnlinePlugin.Log.LogDebug($"[Tunnel] 客人收到数据：channel={channel} bytes={data.Length}");

            // 会话层（M4）
            _clientAdapter = new ClientPacketAdapter(_clientTransport, _clientPump);
            _clientGame = _clientGame ?? new CoopClientGame();
            BossChallengeRuntime.CanSelect = CanSelectBossChallenge;
            _clientGame.SyncStoryEnabled = InariOnlinePlugin.Cfg.SyncStoryWithHost.Value;
            _clientGame.IsRejoin = rejoin;
            if (rejoin) InariOnlinePlugin.Log.LogInfo("[Tunnel] 本次为重连恢复模式：不重复剧情/场景同步，仅恢复快照与位置对齐");
            _clientGame.OnBeginLoadCallback = scene =>
            {
                _status = _clientGame?.HasPersonalSaveInUse == true
                    ? Localized("session.exit_save_first")
                    : Localized("session.host_started_preparing");
                AddLocalSystemChat(_status);
                InariOnlinePlugin.Log.LogInfo($"[Session] 收到 BeginLoad（场景 {scene}）。{Status}");
            };
            _clientGame.OnSessionEndedCallback = (reason, message) =>
            {
                var rejection = _clientSession?.LastJoinRejection;
                if (rejection == JoinRejectReason.InvalidPassword && _migrationReconnectDeadline > 0f)
                {
                    RequireHandoffPassword();
                    return;
                }
                bool kicked = reason == DisconnectReasonCode.Kicked || rejection == JoinRejectReason.Kicked;
                bool lostChallenge = BossChallengeRuntime.IsGuestSave;
                bool challengeHandoff = lostChallenge && (_hostHandoffNotice != null || _guestHandoff != null ||
                    _migrationWaiting || Lobby.HostDepartureConfirmed());
                UiMessage leaveStatus = kicked ? Localized("lobby.kicked") : (reason, rejection) switch
                {
                    (_, JoinRejectReason.InvalidPassword) => Localized("lobby.password_changed"),
                    (_, JoinRejectReason.VersionMismatch) => Localized("ui.lobby.protocol_mismatch"),
                    (_, JoinRejectReason.GameBuildMismatch) => Localized("ui.lobby.build_mismatch"),
                    (_, JoinRejectReason.GameInProgress) when message == $"{JoinRejectReason.GameInProgress}: {BossChallengeRound.AdmissionClosed}" =>
                        Localized("session.boss_challenge_no_late_join"),
                    (DisconnectReasonCode.SessionEnded, _) => Localized("lobby.host_closed"),
                    (DisconnectReasonCode.LocalClosed, _) => Localized("session.host_left"),
                    _ => lostChallenge && !challengeHandoff ? Localized("session.boss_challenge_no_late_join") : null
                };
                if (lostChallenge) _clientGame?.ExitSaveToMainMenu();
                ResetGameplayRound(resumeDeath: leaveStatus == null && _clientGame?.HasActiveTempSave == true);
                if (leaveStatus != null) QueueGuestLeave(leaveStatus, kicked);
                else
                {
                    InariOnlinePlugin.Log.LogInfo($"[Session] 客人连接断开：{reason} {message}");
                    TryScheduleClientRetry((reason, rejection) switch
                    {
                        (DisconnectReasonCode.Timeout, _) => Localized("error.timeout"),
                        (_, JoinRejectReason.LobbyFull) => Localized("ui.lobby.room_full"),
                        (_, JoinRejectReason.GameInProgress) => Localized("ui.lobby.status_in_game"),
                        (_, JoinRejectReason.NotReady) => Localized("lobby.host_not_ready"),
                        _ => Localized("error.connection_failed")
                    });
                }
            };
            _clientSession = new ClientSession(_clientAdapter, _clientGame, new ClientOptions
            {
                GameBuildHash = BuildHashFromTag(fp.ShortTag),
                ClientNonce = _joinAttemptId,
                ExpectedMaxPlayers = (byte)Lobby.MaxPlayers,
                InputRedundancy = 4,
                SupportsBossChallenge = BossChallengeRuntime.Available,
                CombatClockMs = CombatClockMs,
                PasswordProof = Lobby.PasswordProof ?? Array.Empty<byte>()
            });
            _clientSession.Joined += () =>
            {
                _clientPump.CompleteJoin();
                _admittedHostNonce = Lobby.SessionNonce;
                _migrationReconnectDeadline = 0f;
                _clientConnectAttempts = 0;
                _clientRetryAt = 0f;
                _clientRetryScheduled = false;
                _kickedLobbyId = 0;
                TunnelReady = true;
                Lobby.SetMySlot(_clientSession.LocalPlayerId);
                Lobby.SetMyReady(true);
                _status = Localized("ui.lobby.joined_room");
                InariOnlinePlugin.Log.LogInfo($"[Session] 已加入会话，本地玩家 P{_clientSession.LocalPlayerId}，自动标记准备");
                AddLocalSystemChat(_status);
                if (_clientGame?.HasPersonalSaveInUse == true)
                {
                    AddLocalSystemChat(Localized("session.exit_save_first"));
                    InariOnlinePlugin.Log.LogInfo("[GuestSave] 已保留当前普通存档与房间资格。");
                }
                _clientSession.SetReady(true);
                if (!TunnelReady) _status = Localized("session.waiting_for_host_connection");
            };
            _clientSession.StateChanged += st =>
            {
                if (st != SessionState.InGame) ClearCombatRound();
                if (st == SessionState.Lobby || st == SessionState.Closed) VoiceEngine.EndRound();
                if (st == SessionState.Lobby || st == SessionState.Loading) ResetGameplayRound();
                if (st == SessionState.InGame)
                {
                    RespawnRuleRuntime.ResetForRound(_clientSession.RoundId);
                    CoopRuntime.Rules = _clientSession.Rules;
                    if (_clientSession.IsBossChallenge)
                    {
                        RespawnRuleRuntime.BeginChallengeEntry(_clientSession.RoundId);
                        var player = Singleton<GameManager>.Instance?.PlayerStateMachine;
                        bool alive = player != null && player.CurrentStateType != PlayerStateType.Dead && player.Entity?.IsDead != true;
                        if (!alive) alive = BossChallengeRuntime.RecoverGuestEntryPlayer(Singleton<GameManager>.Instance);
                        RespawnRuleRuntime.CompleteChallengeEntryIfAlive(_clientSession.RoundId, alive);
                    }
                }
                else if (st == SessionState.Loading && _clientSession.IsBossChallenge)
                {
                    CoopRuntime.Rules = _clientSession.Rules;
                    RespawnRuleRuntime.BeginChallengeEntry(_clientSession.RoundId);
                }
                InariOnlinePlugin.Log.LogInfo($"[Session] 客人会话状态 -> {st}");
                if (st == SessionState.InGame)
                {
                    _status = _clientGame?.HasPersonalSaveInUse == true
                        ? Localized("session.exit_save_first")
                        : (_clientGame.IsRejoin ? Localized("session.rejoined_continue") : Localized("session.host_in_game"));
                    AddLocalSystemChat(_status);
                }
            };
            _clientSession.BaselineApplied += bytes => InariOnlinePlugin.Log.LogDebug($"[Session] 客人收到基线 {bytes.Length} 字节");
            _clientSession.BaselineRecoveryFailed += err => InariOnlinePlugin.Log.LogWarning($"[Session] 基线恢复耗尽重试：{err}");
            _clientSession.CutsceneSyncReceived += GuestReceiveCutscene;
            _clientSession.CheckpointConfirmed += GuestReceiveCheckpoint;
            _clientSession.BossChallengeStateReceived += BossChallengeRuntime.ReceiveState;
            _clientSession.CatchUpStateReceived += st =>
            {
                if (_clientGame?.HasActiveTempSave == true) ApplyCatchUpUiState(st);
            };
            CombatSyncRuntime.OnGuestAttack = (scene, msg) =>
            {
                _clientSession?.SetCombatScene(scene);
                return _clientSession?.SendCombatAttack(scene, msg) == true;
            };
            _clientSession.TeamRespawnReceivedWithGeneration += RespawnRuleRuntime.OnTeamWipeRespawn;
            _clientSession.PlayerHurtReceived += msg =>
            {
                if (_clientGame?.HasActiveTempSave == true) CombatSyncRuntime.ApplyGuestHurt(msg);
            };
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
                ApplyGameplayRules(rules);
                if (_clientGame?.HasActiveTempSave == true) InariOnline.Game.Coop.CoopBalanceRuntime.RefreshAllInScene();
                InariOnlinePlugin.Log.LogInfo($"[Session] 客人收到房主更新的房间规则：死亡模式={rules.DeathMode} 惩罚={rules.DeathPenaltyEnabled} 追赶={rules.CatchUpEnabled} 平衡={rules.BalanceEnabled}");
            };
            _clientSession.CatchUpTeleportReceived += GuestReceiveCatchUp;
            _clientSession.StorySyncReceived += msg =>
            {
                InariOnlinePlugin.Log.LogInfo($"[StorySync] 客人收到剧情同步数据：场景={msg.Scene} 记录={msg.PlayedKeys.Length} 条，开关={(InariOnlinePlugin.Cfg.SyncStoryWithHost.Value ? "开" : "关")}");
            };
            _clientSession.HostMigratingReceived += msg =>
            {
                if (msg == null) return;
                // The notice prepares a handoff. DisposeClientTunnel clears voice and gameplay state on the actual switch.
                _hostHandoffNotice = msg;
            };
            _clientSession.ReturnedToLobbyReceived += msg =>
            {
                InariOnlinePlugin.Log.LogInfo($"[Session] 回合 {msg.RoundId} 返回大厅：{msg.Code} {msg.Reason}");
                _status = Localized(msg.Code switch
                {
                    RoundEndReason.HostReturned => "session.host_round_ended",
                    RoundEndReason.ChallengeReload => "session.boss_challenge_reloading",
                    _ => LoadRecoveryKey(msg.Code)
                });
            };
            _clientSession.ChatBroadcastReceived += msg => AddPlayerChatToLog(msg.Sender, msg.Text);
            _clientSession.SystemChatReceived += AddSystemChat;
            _clientSession.GatherInviteReceived += msg =>
            {
                if (_clientGame?.HasActiveTempSave != true || msg.Summoner == _clientSession.LocalPlayerId) return;
                PendingInvite = msg;
                float remaining = msg.RemainingMs / 1000f;
                PendingInviteDeadline = Time.unscaledTime + remaining;
                SetGatherNotice(Localized("notice.gather_invite", PlayerNameArgument(msg.Summoner)), remaining);
            };
            _clientSession.GatherStateReceived += msg =>
            {
                SelfInBossFight = msg.SelfInBossFight;
                BossFightActive = msg.BossActive;
                CanGoToBoss = msg.BossActive && !msg.SelfInBossFight && msg.GoTarget != 255;
            };
            _clientSession.GatherStartedReceived += msg =>
            {
                _guestStartedGather = msg.Recipients == 0 ? 0 : msg.InviteId;
                _guestStartedGatherDeadline = msg.Recipients == 0 ? 0f : Time.unscaledTime + GatherRuleEngine.GatherDurationSeconds;
                ShowGatherStarted(_clientSession.LocalPlayerId, msg.Recipients);
            };
            _clientSession.GatherTeleportReceived += GuestReceiveGatherTeleport;
            _clientSession.GatherResolvedReceived += GuestReceiveGatherResult;
            ResetGatherState();
            ResetChatState();

            CoopRuntime.ResetSession();
            CoopRuntime.Role = CoopNetRole.Guest;
            AttachGameplayRules();
            TunnelReady = false;
            _tunnelInfo = Localized("diag.tunnel.client_connecting", _clientPump.ListenPort, Lobby.HostSteamId);
            InariOnlinePlugin.Log.LogInfo($"[Tunnel] 客人隧道已启动：pumpPort={_clientPump.ListenPort} forceRelay={InariOnlinePlugin.Cfg.ForceRelay.Value}");
        }

        private static void OnClientPumpOpened(PlayerIdValue playerId, string token)
        {
            bool approvalGranted = _joinApprovalWaiting;
            _joinApprovalWaiting = false;
            _joinApprovalRetryAt = 0f;
            InariOnlinePlugin.Log.LogInfo($"[Tunnel] 收到 PumpWelcome：playerId=P{playerId.Value}，开始 LiteNetLib 回环连接");
            if (_clientTransport.Connect("127.0.0.1", _clientPump.ListenPort, token) == null)
            {
                _clientPump.Close();
                TryScheduleClientRetry(Localized("error.connection_failed"));
                return;
            }
            _status = Localized("session.tunnel_handshake");
            if (approvalGranted) AddLocalSystemChat(Localized("lobby.approval_granted_self"));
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
                _status = Localized("error.join_request_pending");
                return;
            }
            switch (reason)
            {
                case PumpRejectReason.Kicked: QueueGuestLeave(Localized("lobby.kicked"), kicked: true); break;
                case PumpRejectReason.ApprovalRejected: QueueGuestLeave(Localized("lobby.approval_rejected"), kicked: true); break;
                case PumpRejectReason.ApprovalExpired: QueueGuestLeave(Localized("lobby.approval_expired"), kicked: true); break;
                case PumpRejectReason.ApprovalCancelled: QueueGuestLeave(Localized("lobby.approval_cancelled"), kicked: true); break;
                case PumpRejectReason.ApprovalVanished: QueueGuestLeave(Localized("lobby.approval_vanished"), kicked: true); break;
                case PumpRejectReason.SessionClosed: QueueGuestLeave(Localized("lobby.host_closed")); break;
                case PumpRejectReason.InvalidPassword:
                    if (_migrationReconnectDeadline > 0f) RequireHandoffPassword();
                    else QueueGuestLeave(Localized("lobby.password_changed"));
                    break;
                case PumpRejectReason.VersionMismatch: QueueGuestLeave(Localized("ui.lobby.protocol_mismatch")); break;
                case PumpRejectReason.GameBuildMismatch: QueueGuestLeave(Localized("ui.lobby.build_mismatch")); break;
                case PumpRejectReason.NotMember: QueueGuestLeave(Localized("lobby.not_member")); break;
                case PumpRejectReason.LobbyFull: TryScheduleClientRetry(Localized("ui.lobby.room_full")); break;
                case PumpRejectReason.GameInProgress:
                    if (message == BossChallengeRound.AdmissionClosed) QueueGuestLeave(Localized("session.boss_challenge_no_late_join"));
                    else TryScheduleClientRetry(Localized("ui.lobby.status_in_game"));
                    break;
                case PumpRejectReason.StaleSession: TryScheduleClientRetry(Localized("lobby.host_not_ready")); break;
                default: TryScheduleClientRetry(Localized("error.connection_failed")); break;
            }
        }

        private static void QueueGuestLeave(UiMessage message, bool kicked = false)
        {
            if (kicked && Lobby != null) _kickedLobbyId = Lobby.CurrentLobbyId;
            _joinApprovalWaiting = false;
            _joinApprovalRetryAt = 0f;
            _clientRetryAt = 0f;
            _clientRetryScheduled = false;
            _guestAutoLeaveStatus = message;
            _guestAutoLeaveAt = Time.unscaledTime + 0.15f;
            TunnelReady = false;
            _status = message;
        }

        private static void OnClientLiteNetConnected(NetPeer hostPeer)
        {
            var q = _clientLink != null ? _clientLink.GetQuality() : new SnsQuality();
            _tunnelInfo = Localized("diag.tunnel.connected", _clientPump.PlayerId.Value, hostPeer.RoundTripTime, q);
            _status = Localized("session.connected_joining");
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
            BossChallengeRuntime.ClearHazards();
            CoopRuntime.Marks.Clear();
        }

        private static void DisposeHostTunnel()
        {
            ClearHostChallenge();
            ResetGatherState();
            VoiceEngine.Reset();
            CombatSyncRuntime.OnHostSendHurt = null;
            CombatSyncRuntime.GetHostCombatPose = null;
            ShurikenFxRuntime.OnLocalFx = null;
            ClearCombatRound();
            if (_hostSession != null) DetachGameplayRules(resumeDeath: _hostRoundScene.InRound && !IsMainMenuSceneLoaded());
            try { _hostSession?.Dispose(); } catch { }
            _hostSession = null;
            _hostAdapter?.Dispose();
            _hostAdapter = null;
            _hostGame = null;
            _localRuleSettings = null;
            _hostBeginLoadPending = false;
            _hostRoundScene.Reset();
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
            if (_clientSession != null) DetachGameplayRules(resumeDeath: preserveGame);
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
            _guestAutoLeaveStatus = Localized("lobby.host_left_and_left");
            _guestPresenceInGame = null;
            if (_clientTransport != null) { try { _clientTransport.Dispose(); } catch { } _clientTransport = null; }
            if (_clientPump != null) { try { _clientPump.Dispose(); } catch { } _clientPump = null; }
            _clientLink = null;
            if (_clientSnsListener != null) { try { _clientSnsListener.Dispose(); } catch { } _clientSnsListener = null; }
        }

        private static void LeaveLocalSession()
        {
            _hostHandoffNotice = null;
            _pendingHostGoneReason = null;
            _migrationWaiting = false;
            _migrationReconnectDeadline = 0f;
            _nextGuestHandoffPoll = 0f;
            _outgoingHandoff = null;
            _handoffLeaveStatus = null;
            _guestHandoff = null;
            _guestHandoffFailed = false;
            _followedHandoff = null;
            _hostAwaitingOldLeave = null;
            _migratedHostAwaitingTitle = false;
            _admittedHostNonce = 0;
            _handoffPasswordRequired = false;
            _handoffDeadline = _handoffRecoveryDeadline = _handoffDepartureDeadline = _handoffRetryAt = 0f;
            _nextLobbyMetaMaintain = 0f;
            _joinAttemptId = 0;
            _joinApprovalRetryAt = 0f;
            _joinApprovalWaiting = false;
            _clientConnectAttempts = 0;
            _clientRetryAt = 0f;
            _clientRetryScheduled = false;
            _hostLostChecks = 0;
            ResetChatState();
            DisposeHostTunnel();
            DisposeClientTunnel();
            CoopRuntime.ResetSession();
            TunnelReady = false;
            _tunnelInfo = null;
        }

        public static void Shutdown()
        {
            if (Role == LobbyRole.Host && (_outgoingHandoff == null || Lobby.GetCurrentOwnerSteamId() == Lobby.HostSteamId))
                HostNotifyClose("lobby.host_game_closed", "host closed the game");
            try { Lobby?.Leave(); } catch { }
            LeaveLocalSession();
            CoopClientGame.PollGuestSaveCleanup();
            DisposeLobby();
        }

        private static void DisposeLobby()
        {
            Attached = false;
            RelayReady = false;
            _relayStatus = Localized("diag.relay_uninitialized");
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
