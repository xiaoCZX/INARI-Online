using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Threading.Tasks;
using InariOnline.Core.GameBuild;
using InariOnline.Core.Localization;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using Steamworks;

namespace InariOnline.Steam
{
    public class LobbyOperationException : InvalidOperationException
    {
        internal LobbyOperationException(LocalizedText messageText, string message, bool canRetry = false) : base(message)
        {
            MessageText = messageText;
            CanRetry = canRetry;
        }

        public LocalizedText MessageText { get; }
        public bool CanRetry { get; }
    }

    public sealed class LobbyPasswordException : LobbyOperationException
    {
        internal LobbyPasswordException(LocalizedText messageText, string message, bool incorrect)
            : base(messageText, message) => Incorrect = incorrect;
        public bool Incorrect { get; }
    }

    public enum LobbyRole
    {
        None = 0,
        Host = 1,
        Guest = 2
    }

    public sealed class LobbyMemberInfo
    {
        public ulong SteamId;
        public string Name;
        public bool IsHost;
        public string Slot;
        public string Ready;
        public string Load;
        public string Version;
    }

    public sealed class LobbySummary
    {
        public ulong LobbyId;
        public ulong HostSteamId;
        public ulong OwnerSteamId;
        public string HostName;
        public string GameTag;
        public string State;
        public string Mode;
        public int Members;
        public int MaxPlayers;
        public bool Compatible;
        public string Incompatibility;
        public bool HasPassword;
        public bool IsPublic;
    }

    /// <summary>
    /// Steam 大厅服务（M2）：创建/搜索/加入/离开、好友邀请、富状态 connect、元数据与成员数据。
    /// 键名 io_* 与文档 02 §4.2 一致；游戏版本门禁通过 io_proto + io_game（指纹 ShortTag）双校验。
    /// </summary>
    public sealed class SteamLobbyService : IDisposable
    {
        public const string KeyProto = "io_proto";
        public const string KeyMod = "io_mod";
        public const string KeyGame = "io_game";
        public const string KeyMode = "io_mode";
        public const string KeyState = LobbyPublication.StateKey;
        public const string KeyJoin = LobbyPublication.JoinKey;
        public const string KeyMax = LobbyPublication.MaxKey;
        public const string KeyHost = LobbyPublication.HostKey;
        public const string KeyNonce = LobbyPublication.NonceKey;
        public const string KeyScene = "io_scene";
        public const string KeySlot = "io_slot";
        public const string KeyReady = "io_ready";
        public const string KeyLoad = "io_load";
        public const string KeyVer = "io_ver";
        public const string KeyPw = LobbyPublication.PasswordKey;
        public const string KeyVis = "io_vis";
        private const string KeyHandoffReady = "io_handoff_ready";

        private readonly string _gameTag;
        private readonly Func<string, string> _localize;
        private readonly Callback<GameLobbyJoinRequested_t> _inviteCallback;
        private readonly Callback<LobbyDataUpdate_t> _dataCallback;
        private readonly Callback<LobbyChatUpdate_t> _chatCallback;
        private readonly CallResult<LobbyCreated_t> _createResult;
        private readonly CallResult<LobbyEnter_t> _joinResult;
        private readonly CallResult<LobbyMatchList_t> _searchResult;
        private TaskCompletionSource<ulong> _pendingCreate;
        private TaskCompletionSource<bool> _pendingJoin;
        private TaskCompletionSource<List<LobbySummary>> _pendingSearch;
        private string _pendingRoomPassword = string.Empty;
        private bool _pendingPublicLobby;
        private int _pendingMaxPlayers;
        private bool _isPublicLobby;
        private bool _entryPublished;
        private string _pendingJoinPassword = string.Empty;
        private readonly HashSet<string> _loggedIncompat = new HashSet<string>();
        private string _lastMetaRepairLog = string.Empty;

        public LobbyRole Role { get; private set; } = LobbyRole.None;
        public ulong CurrentLobbyId { get; private set; }
        public ulong HostSteamId { get; private set; }
        public ulong SessionNonce { get; private set; }
        public ulong PasswordSalt { get; private set; }
        public int MaxPlayers { get; private set; } = ProtocolConstants.MaxPlayers;
        public bool IsJoinable { get; private set; }
        public bool AllowLateJoin { get; private set; } = true;
        public string LobbyState { get; private set; } = "lobby";
        public string LastError { get; private set; } = string.Empty;
        /// <summary>当前房间/本次加入的密码校验值（8 字节）；无密码为空。</summary>
        public byte[] PasswordProof { get; private set; } = System.Array.Empty<byte>();
        public bool HasPassword => PasswordProof != null && PasswordProof.Length > 0;
        public bool IsPublicLobby => _isPublicLobby;

        public event Action Changed;
        public event Action<ulong> InviteJoinRequested;
        public event Action<ulong> MemberDeparted;

        public SteamLobbyService(string gameTag, Func<string, string> localize)
        {
            _gameTag = gameTag;
            _localize = localize ?? throw new ArgumentNullException(nameof(localize));
            _inviteCallback = Callback<GameLobbyJoinRequested_t>.Create(OnGameLobbyJoinRequested);
            _dataCallback = Callback<LobbyDataUpdate_t>.Create(OnLobbyDataUpdate);
            _chatCallback = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
            _createResult = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
            _joinResult = CallResult<LobbyEnter_t>.Create(OnLobbyEnter);
            _searchResult = CallResult<LobbyMatchList_t>.Create(OnLobbyMatchList);
        }

        private void OnGameLobbyJoinRequested(GameLobbyJoinRequested_t data)
        {
            ulong lobbyId = data.m_steamIDLobby.m_SteamID;
            SteamGateway.Log($"[Lobby] 收到好友邀请加入请求 lobby={lobbyId}");
            InviteJoinRequested?.Invoke(lobbyId);
        }

        private void OnLobbyDataUpdate(LobbyDataUpdate_t data)
        {
            if (CurrentLobbyId != 0 && data.m_ulSteamIDLobby == CurrentLobbyId)
            {
                Changed?.Invoke();
            }
        }

        private void OnLobbyChatUpdate(LobbyChatUpdate_t data)
        {
            if (CurrentLobbyId != 0 && data.m_ulSteamIDLobby == CurrentLobbyId)
            {
                const EChatMemberStateChange departed = EChatMemberStateChange.k_EChatMemberStateChangeLeft |
                    EChatMemberStateChange.k_EChatMemberStateChangeDisconnected | EChatMemberStateChange.k_EChatMemberStateChangeKicked |
                    EChatMemberStateChange.k_EChatMemberStateChangeBanned;
                if (((EChatMemberStateChange)data.m_rgfChatMemberStateChange & departed) != 0) MemberDeparted?.Invoke(data.m_ulSteamIDUserChanged);
                Changed?.Invoke();
            }
        }

        // ------------------------------------------------------------------ 房主：创建大厅

        public async Task<ulong> HostAsync(int maxPlayers, bool publicLobby = false, bool allowLateJoin = true, string roomPassword = null)
        {
            if (Role != LobbyRole.None) throw CreateError("lobby.already_joined");
            if (!SteamGateway.IsReady()) throw CreateError("lobby.steam_not_ready");
            if (!await WaitForSteamLoggedOnAsync(5000).ConfigureAwait(true))
                throw CreateError(new LocalizedText("lobby.steam_unreachable"), canRetry: true);
            if (Role != LobbyRole.None || _pendingCreate != null) throw CreateError("lobby.already_joined");
            _pendingMaxPlayers = LobbyPublication.NormalizeCapacity(maxPlayers);
            LastError = string.Empty;
            _pendingRoomPassword = roomPassword ?? string.Empty;
            _pendingPublicLobby = publicLobby;
            AllowLateJoin = allowLateJoin;
            PasswordProof = System.Array.Empty<byte>();
            var tcs = new TaskCompletionSource<ulong>();
            _pendingCreate = tcs;
            var call = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypePrivate, _pendingMaxPlayers);
            _createResult.Set(call);
            var finished = await Task.WhenAny(tcs.Task, Task.Delay(15000)).ConfigureAwait(true);
            if (finished != tcs.Task || !tcs.Task.IsCompleted)
            {
                if (ReferenceEquals(_pendingCreate, tcs)) _pendingCreate = null;
                throw new TimeoutException(_localize("error.timeout"));
            }
            return await tcs.Task.ConfigureAwait(true);
        }

        private void OnLobbyCreated(LobbyCreated_t result, bool ioFailure)
        {
            var tcs = _pendingCreate;
            _pendingCreate = null;
            if (tcs == null)
            {
                if (!ioFailure && result.m_eResult == EResult.k_EResultOK) SteamMatchmaking.LeaveLobby(new CSteamID(result.m_ulSteamIDLobby));
                return;
            }
            if (ioFailure || result.m_eResult != EResult.k_EResultOK || result.m_ulSteamIDLobby == 0)
            {
                var error = MapCreateError(result.m_eResult, ioFailure);
                LastError = error.Message;
                SteamGateway.Log($"[Lobby] 创建大厅失败 ioFailure={ioFailure} result={result.m_eResult} -> {LastError}");
                tcs.TrySetException(error);
                return;
            }

            ulong lobbyId = result.m_ulSteamIDLobby;
            var lobby = new CSteamID(lobbyId);
            Role = LobbyRole.Host;
            CurrentLobbyId = lobbyId;
            HostSteamId = SteamGateway.LocalSteamId;
            SessionNonce = NewNonce();
            PasswordSalt = SessionNonce;
            MaxPlayers = _pendingMaxPlayers;
            LobbyState = "lobby";
            _isPublicLobby = _pendingPublicLobby;
            PasswordProof = string.IsNullOrEmpty(_pendingRoomPassword) ? Array.Empty<byte>() : RoomPassword.ComputeProof(_pendingRoomPassword, PasswordSalt);
            _pendingRoomPassword = string.Empty;
            var store = new SteamLobbyStore(lobby, MaxPlayers);
            try
            {
                if (!LobbyPublication.SetEntry(store, false) || !LobbyPublication.Publish(store, _gameTag, HostSteamId, SessionNonce, MaxPlayers,
                        LobbyState, _isPublicLobby, PasswordSalt, PasswordProof))
                    throw CreateError("lobby.publish_failed");
                SetHostMemberData(lobby);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Leave();
                tcs.TrySetException(ex);
                return;
            }
            SteamGateway.Log($"[Lobby] 大厅已创建 max={MaxPlayers} public={_isPublicLobby}");
            tcs.TrySetResult(lobbyId);
            Changed?.Invoke();
        }

        public bool OpenHostedLobby()
        {
            if (Role != LobbyRole.Host || CurrentLobbyId == 0) return false;
            var lobby = new CSteamID(CurrentLobbyId);
            if (CurrentStore.Owner != HostSteamId || !SetLobbyVisibility(lobby, _isPublicLobby) || !SetLobbyState("lobby", true)) return false;
            UpdateHostPresence();
            return true;
        }

        private void UpdateHostPresence()
        {
            SteamFriends.SetRichPresence("connect", "+connect_lobby " + LobbyPublication.Id(CurrentLobbyId));
            SteamFriends.SetRichPresence("status", _localize("lobby.steam_presence"));
        }

        private static bool SetLobbyVisibility(CSteamID lobby, bool isPublic) =>
            SteamMatchmaking.SetLobbyType(lobby, isPublic ? ELobbyType.k_ELobbyTypePublic : ELobbyType.k_ELobbyTypeFriendsOnly);

        private static void SetHostMemberData(CSteamID lobby)
        {
            SteamMatchmaking.SetLobbyMemberData(lobby, KeySlot, "0");
            SteamMatchmaking.SetLobbyMemberData(lobby, KeyReady, "1");
            SteamMatchmaking.SetLobbyMemberData(lobby, KeyVer, GameBuildCatalog.WireCompatibleVersion);
        }

        // ------------------------------------------------------------------ 搜索

        public async Task<List<LobbySummary>> SearchAsync()
        {
            if (!SteamGateway.IsReady()) throw CreateError("lobby.steam_not_ready");
            if (!await WaitForSteamLoggedOnAsync(3000).ConfigureAwait(true))
                throw CreateError("lobby.steam_unreachable");
            LastError = string.Empty;
            var tcs = new TaskCompletionSource<List<LobbySummary>>();
            _pendingSearch = tcs;
            SteamMatchmaking.AddRequestLobbyListStringFilter(KeyProto, GameBuildCatalog.ProtocolVersion.ToString(CultureInfo.InvariantCulture), ELobbyComparison.k_ELobbyComparisonEqual);
            SteamMatchmaking.AddRequestLobbyListStringFilter(KeyMode, "coop", ELobbyComparison.k_ELobbyComparisonEqual);
            SteamMatchmaking.AddRequestLobbyListStringFilter(KeyJoin, "1", ELobbyComparison.k_ELobbyComparisonEqual);
            SteamMatchmaking.AddRequestLobbyListFilterSlotsAvailable(1);
            SteamMatchmaking.AddRequestLobbyListResultCountFilter(50);
            SteamMatchmaking.AddRequestLobbyListDistanceFilter(ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);
            var call = SteamMatchmaking.RequestLobbyList();
            _searchResult.Set(call);
            var finished = await Task.WhenAny(tcs.Task, Task.Delay(10000)).ConfigureAwait(true);
            if (finished != tcs.Task || !tcs.Task.IsCompleted)
            {
                if (ReferenceEquals(_pendingSearch, tcs)) _pendingSearch = null;
                throw new TimeoutException(_localize("error.timeout"));
            }
            return await tcs.Task.ConfigureAwait(true);
        }

        private void OnLobbyMatchList(LobbyMatchList_t result, bool ioFailure)
        {
            var tcs = _pendingSearch;
            _pendingSearch = null;
            if (tcs == null) return;
            var list = new List<LobbySummary>();
            if (ioFailure)
            {
                tcs.TrySetException(CreateError("lobby.steam_network_error"));
                return;
            }
            int count = Math.Min((int)result.m_nLobbiesMatching, 50);
            for (int i = 0; i < count; i++)
            {
                var lobby = SteamMatchmaking.GetLobbyByIndex(i);
                if (!lobby.IsValid() || !LobbyPublication.IsEntryOpen(new SteamLobbyStore(lobby))) continue;
                var s = ReadSummary(lobby);
                // 只列出公开房间：FriendsOnly 私密房间即使被 Steam 返回也不展示（可通过好友邀请/加入码加入）
                if (s != null && s.IsPublic) list.Add(s);
            }
            list.Sort((a, b) =>
            {
                int c = b.Compatible.CompareTo(a.Compatible);
                if (c != 0) return c;
                c = (a.State == "lobby" ? 0 : 1).CompareTo(b.State == "lobby" ? 0 : 1);
                if (c != 0) return c;
                return b.Members.CompareTo(a.Members);
            });
            SteamGateway.Log($"[Lobby] 搜索完成，共 {list.Count} 个候选大厅");
            tcs.TrySetResult(list);
        }

        private LobbySummary ReadSummary(CSteamID lobby)
        {
            ulong id = lobby.m_SteamID;
            string hostStr = SteamMatchmaking.GetLobbyData(lobby, KeyHost);
            if (!ulong.TryParse(hostStr, NumberStyles.None, CultureInfo.InvariantCulture, out var host) || host == 0)
            {
                host = SteamMatchmaking.GetLobbyOwner(lobby).m_SteamID;
            }
            ulong owner = SteamMatchmaking.GetLobbyOwner(lobby).m_SteamID;
            // Steam 在“搜索结果（尚未加入大厅）”上调用 GetLobbyOwner 经常返回 0（属正常行为，仅大厅成员可稳定查询）；
            // owner=0 时不能当作僵尸大厅，否则同版本公开房会被误判为“房主已离开”而无法加入。
            if (owner == 0) owner = host;
            string tag = SteamMatchmaking.GetLobbyData(lobby, KeyGame);
            string protoStr = SteamMatchmaking.GetLobbyData(lobby, KeyProto);
            string modVersion = SteamMatchmaking.GetLobbyData(lobby, KeyMod);
            string mode = SteamMatchmaking.GetLobbyData(lobby, KeyMode);
            string state = SteamMatchmaking.GetLobbyData(lobby, KeyState);
            bool validCapacity = LobbyPublication.TryReadCapacity(new SteamLobbyStore(lobby), out int max);
            var summary = new LobbySummary
            {
                LobbyId = id,
                HostSteamId = host,
                OwnerSteamId = owner,
                HostName = SafePersona(host),
                GameTag = tag,
                State = state,
                Mode = mode,
                Members = SteamMatchmaking.GetNumLobbyMembers(lobby),
                MaxPlayers = validCapacity ? max : ProtocolConstants.MaxPlayers,
                Compatible = true,
                Incompatibility = string.Empty,
                HasPassword = !string.IsNullOrEmpty(SteamMatchmaking.GetLobbyData(lobby, KeyPw)),
                IsPublic = string.Equals(SteamMatchmaking.GetLobbyData(lobby, KeyVis), "public", StringComparison.OrdinalIgnoreCase)
            };
            if (owner == 0 || owner != host)
            {
                summary.Compatible = false;
                summary.Incompatibility = "房主已离开（僵尸大厅）";
                LogIncompatible(summary, protoStr, mode, tag, owner, host, "房主已离开（owner≠io_host）");
                return summary; // 在 UI 层过滤
            }
            if (!validCapacity)
            {
                summary.Compatible = false;
                summary.Incompatibility = _localize("lobby.invalid_capacity");
                LogIncompatible(summary, protoStr, mode, tag, owner, host, summary.Incompatibility);
            }
            else if (!int.TryParse(protoStr, out var proto) || proto != GameBuildCatalog.ProtocolVersion)
            {
                summary.Compatible = false;
                summary.Incompatibility = $"协议版本不一致（{protoStr}）";
                LogIncompatible(summary, protoStr, mode, tag, owner, host, summary.Incompatibility);
            }
            else if (!string.IsNullOrEmpty(modVersion) && !GameBuildCatalog.IsWireCompatibleVersion(modVersion))
            {
                summary.Compatible = false;
                summary.Incompatibility = _localize("ui.lobby.protocol_mismatch");
                LogIncompatible(summary, protoStr, mode, tag, owner, host, summary.Incompatibility);
            }
            else if (!string.Equals(mode, "coop", StringComparison.Ordinal))
            {
                summary.Compatible = false;
                summary.Incompatibility = $"不支持的模式（{mode}）";
                LogIncompatible(summary, protoStr, mode, tag, owner, host, summary.Incompatibility);
            }
            else if (!string.Equals(tag, _gameTag, StringComparison.OrdinalIgnoreCase))
            {
                summary.Compatible = false;
                summary.Incompatibility = $"游戏版本不一致（{tag} ≠ {_gameTag}）";
                LogIncompatible(summary, protoStr, mode, tag, owner, host, summary.Incompatibility);
            }
            return summary;
        }

        private void LogIncompatible(LobbySummary s, string protoStr, string mode, string tag, ulong owner, ulong host, string reason)
        {
            string key = $"{s.LobbyId}|{reason}";
            if (!_loggedIncompat.Add(key)) return;
            SteamGateway.Log($"[Lobby] 发现不兼容公开大厅 lobby={s.LobbyId} 名称={s.HostName} 人数={s.Members}/{s.MaxPlayers} 状态={s.State} 可见={s.IsPublic} " +
                             $"proto={protoStr}(本地 {GameBuildCatalog.ProtocolVersion}) mode={mode} tag={tag}(本地 {_gameTag}) owner={owner} io_host={host} 原因：{reason}");
        }

        /// <summary>
        /// 房主端大厅元数据自检与修复：Steam 的 SetLobbyData 在创建瞬间连续写入多个键时可能有个别写入失败/未生效，
        /// 定期对比大厅数据与期望值，缺失/不一致的键重新写入（避免客人搜到房间却显示“版本不同/不可加入”）。
        /// </summary>
        public bool MaintainHostMetadata()
        {
            if (Role != LobbyRole.Host || CurrentLobbyId == 0) return false;
            try
            {
                var lobby = new CSteamID(CurrentLobbyId);
                var store = new SteamLobbyStore(lobby);
                if (store.Owner != HostSteamId) return false;
                string pwHex = PasswordProof != null && PasswordProof.Length > 0 ? InariOnline.Core.Protocol.RoomPassword.ToHex(PasswordProof) : string.Empty;
                var expected = new[]
                {
                    KeyProto, GameBuildCatalog.ProtocolVersion.ToString(CultureInfo.InvariantCulture),
                    KeyMod, GameBuildCatalog.WireCompatibleVersion,
                    KeyGame, _gameTag ?? string.Empty,
                    KeyMode, "coop",
                    KeyHost, HostSteamId.ToString(CultureInfo.InvariantCulture),
                    KeyNonce, SessionNonce.ToString("x16", CultureInfo.InvariantCulture),
                    LobbyPublication.EpochKey, LobbyPublication.Epoch(HostSteamId, SessionNonce),
                    LobbyPublication.PasswordSaltKey, LobbyPublication.Nonce(PasswordSalt),
                    KeyMax, MaxPlayers.ToString(CultureInfo.InvariantCulture),
                    KeyVis, _isPublicLobby ? "public" : "private",
                    KeyPw, pwHex
                };
                int repaired = 0;
                for (int i = 0; i + 1 < expected.Length; i += 2)
                {
                    string key = expected[i];
                    string want = expected[i + 1];
                    string cur = SteamMatchmaking.GetLobbyData(lobby, key) ?? string.Empty;
                    if (string.Equals(cur, want, StringComparison.Ordinal)) continue;
                    bool ok = store.Write(key, want);
                    repaired++;
                    string log = $"[Lobby] 修复大厅元数据 {key} ok={ok}";
                    if (_lastMetaRepairLog != log)
                    {
                        _lastMetaRepairLog = log;
                        SteamGateway.Log(log);
                    }
                }
                bool stateDrift = store.Read(KeyState) != LobbyState || store.Read(KeyJoin) != (IsJoinable ? "1" : "0");
                if (stateDrift || !_entryPublished)
                {
                    _entryPublished = LobbyPublication.RepairState(store, HostSteamId, LobbyState, IsJoinable, _entryPublished);
                    SteamGateway.LogThrottled("meta-entry", $"[Lobby] 修复大厅元数据 io_state/io_join ok={_entryPublished}");
                }
                else if (repaired == 0) _lastMetaRepairLog = string.Empty;
                return _entryPublished;
            }
            catch (Exception ex)
            {
                SteamGateway.LogThrottled("meta-repair", "[Lobby] MaintainHostMetadata 异常：" + ex.GetType().Name);
                return false;
            }
        }

        // ------------------------------------------------------------------ 客人：加入

        public async Task<bool> JoinAsync(ulong lobbyId, string password = null)
        {
            if (Role != LobbyRole.None) throw CreateError("lobby.already_joined");
            if (!SteamGateway.IsReady()) throw CreateError("lobby.steam_not_ready");
            LastError = string.Empty;
            _pendingJoinPassword = password ?? string.Empty;
            PasswordProof = System.Array.Empty<byte>();
            var tcs = new TaskCompletionSource<bool>();
            _pendingJoin = tcs;
            var call = SteamMatchmaking.JoinLobby(new CSteamID(lobbyId));
            _joinResult.Set(call);
            var finished = await Task.WhenAny(tcs.Task, Task.Delay(15000)).ConfigureAwait(true);
            if (finished != tcs.Task || !tcs.Task.IsCompleted)
            {
                if (ReferenceEquals(_pendingJoin, tcs))
                {
                    _pendingJoin = null;
                    _pendingJoinPassword = string.Empty;
                }
                throw new TimeoutException(_localize("error.timeout"));
            }
            return await tcs.Task.ConfigureAwait(true);
        }

        private void OnLobbyEnter(LobbyEnter_t result, bool ioFailure)
        {
            var tcs = _pendingJoin;
            _pendingJoin = null;
            string password = _pendingJoinPassword;
            _pendingJoinPassword = string.Empty;
            var lobby = new CSteamID(result.m_ulSteamIDLobby);
            if (tcs == null)
            {
                if (!ioFailure && result.m_EChatRoomEnterResponse == (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
                    SteamMatchmaking.LeaveLobby(lobby);
                return;
            }
            if (ioFailure || result.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                var resp = (EChatRoomEnterResponse)result.m_EChatRoomEnterResponse;
                var error = MapEnterError(resp, ioFailure);
                LastError = error.Message;
                SteamGateway.Log($"[Lobby] 加入大厅失败 lobby={result.m_ulSteamIDLobby} response={resp} -> {LastError}");
                tcs.TrySetException(error);
                return;
            }

            string protoStr = SteamMatchmaking.GetLobbyData(lobby, KeyProto);
            string modVersion = SteamMatchmaking.GetLobbyData(lobby, KeyMod);
            string tag = SteamMatchmaking.GetLobbyData(lobby, KeyGame);
            string mode = SteamMatchmaking.GetLobbyData(lobby, KeyMode);
            string hostStr = SteamMatchmaking.GetLobbyData(lobby, KeyHost);
            string nonceStr = SteamMatchmaking.GetLobbyData(lobby, KeyNonce);
            var store = new SteamLobbyStore(lobby);
            ulong owner = store.Owner;

            LocalizedText reason = null;
            bool? incorrectPassword = null;
            ulong nonce = 0;
            ulong salt = 0;
            int max = 0;
            if (!int.TryParse(protoStr, out var proto) || proto != GameBuildCatalog.ProtocolVersion)
                reason = new LocalizedText("lobby.protocol_mismatch_detail", protoStr, GameBuildCatalog.ProtocolVersion);
            else if (!string.IsNullOrEmpty(modVersion) && !GameBuildCatalog.IsWireCompatibleVersion(modVersion))
                reason = new LocalizedText("ui.lobby.protocol_mismatch");
            else if (!string.Equals(mode, "coop", StringComparison.Ordinal)) reason = new LocalizedText("ui.lobby.mode_mismatch");
            else if (!string.Equals(tag, _gameTag, StringComparison.OrdinalIgnoreCase))
                reason = new LocalizedText("lobby.build_mismatch_detail", tag, _gameTag);
            else if (owner == 0 || hostStr != LobbyPublication.Id(owner)) reason = new LocalizedText("lobby.host_not_ready");
            else if (!ulong.TryParse(nonceStr, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out nonce) || nonce == 0 ||
                store.Read(LobbyPublication.EpochKey) != LobbyPublication.Epoch(owner, nonce) || !LobbyPublication.IsEntryOpen(store)) reason = new LocalizedText("lobby.entry_not_ready");
            else if (!LobbyPublication.TryReadCapacity(store, out max)) reason = new LocalizedText("lobby.invalid_capacity");
            else if (!ulong.TryParse(store.Read(LobbyPublication.PasswordSaltKey), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out salt) || salt == 0) reason = new LocalizedText("lobby.password_not_ready");

            if (reason == null)
            {
                string pwHash = SteamMatchmaking.GetLobbyData(lobby, KeyPw);
                if (!string.IsNullOrEmpty(pwHash))
                {
                    if (string.IsNullOrEmpty(password))
                    {
                        reason = new LocalizedText("ui.launcher.enter_room_password");
                        incorrectPassword = false;
                    }
                    else
                    {
                        if (!LobbyPublication.TryMatchPassword(pwHash, RoomPassword.ComputeProof(password, salt), out var proof))
                        {
                            reason = new LocalizedText("error.incorrect_password");
                            incorrectPassword = true;
                        }
                        else PasswordProof = proof;
                    }
                }
            }

            if (reason != null)
            {
                LastError = FormatError(reason);
                SteamGateway.Log($"[Lobby] 拒绝加入 lobby={lobby.m_SteamID}：{LastError}");
                SteamMatchmaking.LeaveLobby(lobby);
                tcs.TrySetException(incorrectPassword.HasValue
                    ? new LobbyPasswordException(reason, LastError, incorrectPassword.Value)
                    : new LobbyOperationException(reason, LastError));
                return;
            }

            SessionNonce = nonce;
            PasswordSalt = salt;
            HostSteamId = owner;
            CurrentLobbyId = lobby.m_SteamID;
            Role = LobbyRole.Guest;
            LobbyState = SteamMatchmaking.GetLobbyData(lobby, KeyState);
            MaxPlayers = max;
            _isPublicLobby = store.Read(KeyVis) == "public";
            SteamMatchmaking.SetLobbyMemberData(lobby, KeyVer, GameBuildCatalog.WireCompatibleVersion);
            SteamMatchmaking.SetLobbyMemberData(lobby, KeyReady, "0");
            SteamMatchmaking.SetLobbyMemberData(lobby, KeyLoad, "0");
            SteamGateway.Log($"[Lobby] 已加入大厅 state={LobbyState} max={MaxPlayers}");
            tcs.TrySetResult(true);
            Changed?.Invoke();
        }

        private static async Task<bool> WaitForSteamLoggedOnAsync(int timeoutMs)
        {
            int waited = 0;
            while (waited <= timeoutMs)
            {
                if (SteamGateway.IsLoggedOn()) return true;
                await Task.Delay(250).ConfigureAwait(true);
                waited += 250;
            }
            return SteamGateway.IsLoggedOn();
        }

        private string FormatError(LocalizedText message) => PlaceholderFormatter.Format(_localize(message.Key), message.Args, null);

        private LobbyOperationException CreateError(string key, params object[] args) => CreateError(new LocalizedText(key, args));

        private LobbyOperationException CreateError(LocalizedText message, bool canRetry = false) =>
            new LobbyOperationException(message, FormatError(message), canRetry);

        private LobbyOperationException MapCreateError(EResult result, bool ioFailure)
        {
            if (ioFailure) return CreateError("lobby.steam_network_error");
            switch (result)
            {
                case EResult.k_EResultNoConnection:
                    return CreateError(new LocalizedText("lobby.steam_unreachable"), canRetry: true);
                case EResult.k_EResultTimeout:
                    return CreateError("lobby.steam_timeout");
                case EResult.k_EResultLimitExceeded:
                case EResult.k_EResultRateLimitExceeded:
                    return CreateError("lobby.steam_rate_limited");
                case EResult.k_EResultLoggedInElsewhere:
                    return CreateError("lobby.steam_logged_in_elsewhere");
                case EResult.k_EResultServiceUnavailable:
                case EResult.k_EResultBusy:
                    return CreateError("lobby.steam_service_unavailable");
                case EResult.k_EResultAccessDenied:
                    return CreateError("lobby.steam_create_denied");
                default:
                    return CreateError("lobby.steam_result", result);
            }
        }

        private LobbyOperationException MapEnterError(EChatRoomEnterResponse resp, bool ioFailure)
        {
            if (ioFailure) return CreateError("lobby.steam_network_error");
            switch (resp)
            {
                case EChatRoomEnterResponse.k_EChatRoomEnterResponseDoesntExist:
                    return CreateError("error.room_not_found");
                case EChatRoomEnterResponse.k_EChatRoomEnterResponseFull:
                    return CreateError("ui.lobby.room_full");
                case EChatRoomEnterResponse.k_EChatRoomEnterResponseNotAllowed:
                    return CreateError("error.host_not_accepting");
                case EChatRoomEnterResponse.k_EChatRoomEnterResponseBanned:
                    return CreateError("lobby.steam_host_blocked");
                case EChatRoomEnterResponse.k_EChatRoomEnterResponseLimited:
                    return CreateError("lobby.steam_account_limited");
                case EChatRoomEnterResponse.k_EChatRoomEnterResponseMemberBlockedYou:
                case EChatRoomEnterResponse.k_EChatRoomEnterResponseYouBlockedMember:
                    return CreateError("lobby.steam_players_blocked");
                default:
                    return CreateError("lobby.steam_result", resp);
            }
        }

        /// <summary>房主调整房间可见性：公开（Public，可在列表搜索到）/ 私密（FriendsOnly，仅好友/邀请/加入码）。</summary>
        public bool SetVisibility(bool publicLobby)
        {
            if (Role != LobbyRole.Host || CurrentLobbyId == 0) return false;
            try
            {
                var lobby = new CSteamID(CurrentLobbyId);
                if (!SetLobbyVisibility(lobby, publicLobby)) return false;
                if (!LobbyPublication.WriteChecked(new SteamLobbyStore(lobby), KeyVis, publicLobby ? "public" : "private"))
                {
                    SetLobbyVisibility(lobby, _isPublicLobby);
                    return false;
                }
                _isPublicLobby = publicLobby;
                return true;
            }
            catch (Exception ex) { SteamGateway.Log("[Lobby] SetVisibility 异常：" + ex.Message); return false; }
        }

        /// <summary>房主设置/清除房间密码：proof 为空表示清除密码。写入大厅数据 io_pw。</summary>
        public bool UpdatePassword(byte[] proof)
        {
            if (Role != LobbyRole.Host || CurrentLobbyId == 0) return false;
            if (!LobbyPublication.WriteChecked(CurrentStore, KeyPw, RoomPassword.ToHex(proof))) return false;
            PasswordProof = proof ?? Array.Empty<byte>();
            return true;
        }

        // ------------------------------------------------------------------ 房主迁移

        private SteamLobbyStore CurrentStore => new SteamLobbyStore(new CSteamID(CurrentLobbyId));

        public ulong GetCurrentOwnerSteamId() => CurrentLobbyId == 0 ? 0 : CurrentStore.Owner;

        public bool HostedLobbyOwnerChanged()
        {
            if (Role != LobbyRole.Host || CurrentLobbyId == 0) return false;
            try { return LobbyPublication.OwnerChanged(CurrentStore, HostSteamId); }
            catch (Exception ex) { SteamGateway.LogThrottled("migration-owner", "[Lobby] 无法确认大厅所有权：" + ex.GetType().Name); return false; }
        }

        public bool IsMember(ulong steamId) => CurrentLobbyId != 0 && CurrentStore.Contains(steamId);

        public bool HostDepartureConfirmed()
        {
            if (CurrentLobbyId == 0 || Role != LobbyRole.Guest) return false;
            try { return LobbyPublication.HostDepartureConfirmed(CurrentStore, SteamGateway.LocalSteamId, HostSteamId, SessionNonce); }
            catch (Exception ex) { SteamGateway.LogThrottled("migration-owner", "[Lobby] 无法确认大厅所有权：" + ex.Message); return false; }
        }

        public void CloseEntryAfterHostLoss()
        {
            if (Role != LobbyRole.Guest || CurrentLobbyId == 0) return;
            var store = CurrentStore;
            if (store.Owner == SteamGateway.LocalSteamId && store.Read(LobbyPublication.EpochKey) == LobbyPublication.Epoch(HostSteamId, SessionNonce))
                LobbyPublication.SetEntry(store, false);
        }

        public bool TryCreateHandoff(ulong successor, ulong[] kicked, SessionRules rules, out LobbyHandoff handoff) =>
            LobbyHandoff.TryCreate(HostSteamId, SessionNonce, successor, NewNonce(), IsJoinable, LobbyState, _isPublicLobby,
                PasswordSalt, PasswordProof, kicked, rules, out handoff);

        public bool PrepareHandoff(LobbyHandoff handoff)
        {
            if (!handoff.TryPrepare(CurrentStore, _gameTag)) return false;
            SetHandoffMemberData(handoff.PlanDigest);
            return true;
        }

        public bool IsHandoffAuthorized(LobbyHandoff handoff, LobbyHandoff observed, HostMigratingMsg notice) =>
            handoff.IsAuthorized(CurrentStore, _gameTag, observed, notice,
                SteamMatchmaking.GetLobbyMemberData(new CSteamID(CurrentLobbyId), new CSteamID(handoff.OldHost), KeyHandoffReady));

        public bool TransferLobbyOwnership(LobbyHandoff handoff)
        {
            SetHandoffMemberData(handoff.PlanDigest);
            return handoff.TryTransfer(CurrentStore);
        }
        public bool HandoffSuccessorUnavailable(LobbyHandoff handoff) => handoff.SuccessorUnavailable(CurrentStore);
        public bool HasCommittedHandoffOwner(LobbyHandoff handoff) => handoff.IsCommittedOwner(CurrentStore);
        public bool CanOpenAfterHandoff(LobbyHandoff handoff, bool departureGraceElapsed) => handoff.CanOpenAfterHandoff(CurrentStore, departureGraceElapsed);

        public LobbyHandoffRecovery RecoverHandoff(LobbyHandoff handoff, string state, bool joinable, bool expired)
        {
            var result = handoff.Recover(CurrentStore, _gameTag, state, joinable, expired);
            if (result == LobbyHandoffRecovery.Restored)
            {
                LobbyState = state;
                IsJoinable = joinable;
                _entryPublished = true;
            }
            return result;
        }

        public bool ConfirmHandoff(LobbyHandoff handoff) => handoff.IsCommitted(CurrentStore, _gameTag);
        public bool ReturnHandoffOwnership(LobbyHandoff handoff) => handoff.TryReturnOwnership(CurrentStore, SteamGateway.LocalSteamId);

        public bool HasRestoredHost()
        {
            var store = CurrentStore;
            return store.Owner == HostSteamId && store.Contains(SteamGateway.LocalSteamId) &&
                store.Read(LobbyPublication.EpochKey) == LobbyPublication.Epoch(HostSteamId, SessionNonce) &&
                store.Read(KeyHost) == LobbyPublication.Id(HostSteamId) && store.Read(KeyState) != "closed" &&
                string.IsNullOrEmpty(store.Read(LobbyHandoff.Key));
        }

        public bool TryReadHandoff(out LobbyHandoff handoff) => LobbyHandoff.TryDecode(CurrentStore.Read(LobbyHandoff.Key), out handoff) &&
            handoff.OldHost == HostSteamId && handoff.OldNonce == SessionNonce && handoff.Capacity == MaxPlayers && handoff.PasswordSalt == PasswordSalt;

        public string HandoffResponse(LobbyHandoff handoff) => SteamMatchmaking.GetLobbyMemberData(new CSteamID(CurrentLobbyId), new CSteamID(handoff.Successor), KeyHandoffReady);

        public void RespondToHandoff(LobbyHandoff handoff, bool ready) => SetHandoffMemberData(ready ? handoff.ReadyValue : "!" + handoff.ReadyValue);

        private void SetHandoffMemberData(string value)
        {
            var lobby = new CSteamID(CurrentLobbyId);
            var local = new CSteamID(SteamGateway.LocalSteamId);
            if (SteamMatchmaking.GetLobbyMemberData(lobby, local, KeyHandoffReady) != value)
                SteamMatchmaking.SetLobbyMemberData(lobby, KeyHandoffReady, value);
        }

        public bool HandoffObservedByGuests(LobbyHandoff handoff)
        {
            var lobby = new CSteamID(CurrentLobbyId);
            int count = SteamMatchmaking.GetNumLobbyMembers(lobby);
            for (int i = 0; i < count; i++)
            {
                var member = SteamMatchmaking.GetLobbyMemberByIndex(lobby, i);
                if (member.m_SteamID == handoff.OldHost || member.m_SteamID == handoff.Successor) continue;
                if (SteamMatchmaking.GetLobbyMemberData(lobby, member, KeyHandoffReady) != handoff.ReadyValue) return false;
            }
            return true;
        }

        public bool CommitHandoff(LobbyHandoff handoff)
        {
            var lobby = new CSteamID(CurrentLobbyId);
            if (SteamGateway.LocalSteamId != handoff.Successor) return false;
            var store = new SteamLobbyStore(lobby);
            if (!handoff.TryCommit(store, _gameTag) && !handoff.IsCommitted(store, _gameTag)) return false;
            Role = LobbyRole.Host;
            ApplyHandoff(handoff);
            PasswordProof = (byte[])handoff.PasswordProof.Clone();
            IsJoinable = false;
            _entryPublished = true;
            try { UpdateHostPresence(); } catch (Exception ex) { SteamGateway.Log("[Lobby] 更新新房主状态失败：" + ex.GetType().Name); }
            try { SetHostMemberData(lobby); } catch (Exception ex) { SteamGateway.Log("[Lobby] 更新新房主成员状态失败：" + ex.Message); }
            return true;
        }

        public bool FollowHandoff(LobbyHandoff handoff)
        {
            if (Role != LobbyRole.Guest || !handoff.CanFollow(CurrentStore, _gameTag, SteamGateway.LocalSteamId, HostSteamId, SessionNonce)) return false;
            ApplyHandoff(handoff);
            return true;
        }

        public bool TryFollowRestoredHandoff(LobbyHandoff handoff)
        {
            if (Role != LobbyRole.Guest || HostSteamId != handoff.Successor || SessionNonce != handoff.NewNonce || !handoff.IsRestored(CurrentStore, _gameTag))
                return false;
            HostSteamId = handoff.OldHost;
            SessionNonce = handoff.OldNonce;
            LobbyState = CurrentStore.Read(KeyState);
            return true;
        }

        public bool TryRefreshJoinPassword(string password = null)
        {
            if (Role != LobbyRole.Guest || CurrentLobbyId == 0) return false;
            var store = CurrentStore;
            if (store.Owner != HostSteamId || store.Read(LobbyPublication.EpochKey) != LobbyPublication.Epoch(HostSteamId, SessionNonce)) return false;
            byte[] candidate = password == null ? PasswordProof : RoomPassword.ComputeProof(password, PasswordSalt);
            if (!LobbyPublication.TryMatchPassword(store.Read(KeyPw), candidate, out var proof)) return false;
            PasswordProof = proof;
            return true;
        }

        private void ApplyHandoff(LobbyHandoff handoff)
        {
            HostSteamId = handoff.Successor;
            SessionNonce = handoff.NewNonce;
            MaxPlayers = handoff.Capacity;
            PasswordSalt = handoff.PasswordSalt;
            LobbyState = "lobby";
            _isPublicLobby = handoff.IsPublic;
        }

        public void LeaveForMigration()
        {
            try { SteamMatchmaking.LeaveLobby(new CSteamID(CurrentLobbyId)); }
            catch (Exception ex) { SteamGateway.Log("[Lobby] 移交后离开大厅失败：" + ex.GetType().Name); }
            try { SteamFriends.ClearRichPresence(); }
            catch (Exception ex) { SteamGateway.Log("[Lobby] 清除富状态失败：" + ex.GetType().Name); }
            ResetState();
            Changed?.Invoke();
        }

        private sealed class SteamLobbyStore : ILobbyMigrationStore
        {
            private readonly CSteamID _lobby;
            private readonly int _requestedCapacity;

            public SteamLobbyStore(CSteamID lobby, int requestedCapacity = 0)
            {
                _lobby = lobby;
                _requestedCapacity = requestedCapacity;
            }

            public ulong Owner => SteamMatchmaking.GetLobbyOwner(_lobby).m_SteamID;
            public int MemberLimit
            {
                get
                {
                    int limit = SteamMatchmaking.GetLobbyMemberLimit(_lobby);
                    return limit == 0 ? _requestedCapacity : limit;
                }
            }
            public bool Contains(ulong steamId)
            {
                int count = SteamMatchmaking.GetNumLobbyMembers(_lobby);
                for (int i = 0; i < count; i++)
                    if (SteamMatchmaking.GetLobbyMemberByIndex(_lobby, i).m_SteamID == steamId) return true;
                return false;
            }
            public string Read(string key) => SteamMatchmaking.GetLobbyData(_lobby, key);
            public bool Write(string key, string value) => value.Length == 0
                ? SteamMatchmaking.DeleteLobbyData(_lobby, key)
                : SteamMatchmaking.SetLobbyData(_lobby, key, value);
            public bool SetJoinable(bool joinable) => SteamMatchmaking.SetLobbyJoinable(_lobby, joinable);
            public bool SetOwner(ulong steamId) => SteamMatchmaking.SetLobbyOwner(_lobby, new CSteamID(steamId));
        }

        // ------------------------------------------------------------------ 离开 / 关闭

        public void Leave()
        {
            if (CurrentLobbyId == 0) { ResetState(); return; }
            var lobby = new CSteamID(CurrentLobbyId);
            try
            {
                var store = new SteamLobbyStore(lobby);
                ulong local = SteamGateway.LocalSteamId;
                if (Role == LobbyRole.Host && store.Owner == local)
                {
                    LobbyPublication.SetState(store, local, "closed", false);
                    LobbyPublication.WriteChecked(store, LobbyHandoff.Key, string.Empty);
                }
                else if (Role == LobbyRole.Guest)
                    LobbyPublication.TryCloseAbandoned(store, local, HostSteamId, SessionNonce);
            }
            catch (Exception ex) { SteamGateway.Log("[Lobby] 关闭大厅入口失败：" + ex.GetType().Name); }
            try
            {
                SteamMatchmaking.LeaveLobby(lobby);
                SteamFriends.ClearRichPresence();
            }
            catch (Exception ex)
            {
                SteamGateway.Log($"[Lobby] Leave 异常：{ex.Message}");
            }
            SteamGateway.Log($"[Lobby] 已离开大厅 lobby={CurrentLobbyId} role={Role}");
            ResetState();
            Changed?.Invoke();
        }

        private void ResetState()
        {
            Role = LobbyRole.None;
            CurrentLobbyId = 0;
            HostSteamId = 0;
            SessionNonce = 0;
            PasswordSalt = 0;
            MaxPlayers = ProtocolConstants.MaxPlayers;
            IsJoinable = false;
            AllowLateJoin = true;
            _entryPublished = false;
            LobbyState = "lobby";
            PasswordProof = System.Array.Empty<byte>();
            _isPublicLobby = false;
            _pendingRoomPassword = string.Empty;
            _pendingJoinPassword = string.Empty;
        }

        public void OpenInviteDialog()
        {
            if (CurrentLobbyId == 0) return;
            if (SteamGateway.IsOverlayEnabled) SteamFriends.ActivateGameOverlayInviteDialog(new CSteamID(CurrentLobbyId));
            else SteamGateway.Log("[Lobby] Steam 覆盖层未启用，无法弹出邀请对话框");
        }

        public bool SetLobbyState(string state, bool joinable)
        {
            if (Role != LobbyRole.Host || CurrentLobbyId == 0) return false;
            LobbyState = state;
            IsJoinable = joinable;
            _entryPublished = false;
            try { _entryPublished = LobbyPublication.SetState(CurrentStore, HostSteamId, state, joinable); }
            catch (Exception ex)
            {
                SteamGateway.LogThrottled("meta-state", "[Lobby] 发布大厅状态失败：" + ex.GetType().Name);
            }
            return _entryPublished;
        }

        public void SetMyReady(bool ready)
        {
            if (CurrentLobbyId == 0) return;
            SteamMatchmaking.SetLobbyMemberData(new CSteamID(CurrentLobbyId), KeyReady, ready ? "1" : "0");
        }

        public void SetMySlot(byte slot)
        {
            if (CurrentLobbyId == 0) return;
            SteamMatchmaking.SetLobbyMemberData(new CSteamID(CurrentLobbyId), KeySlot, slot.ToString(CultureInfo.InvariantCulture));
        }

        public void PublishPeerIdentity(byte slot, ulong steamId)
        {
            if (Role != LobbyRole.Host || slot == 0 || slot >= MaxPlayers) return;
            try
            {
                var store = CurrentStore;
                if (store.Owner == HostSteamId && !LobbyPublication.WriteChecked(store, "io_peer" + slot, LobbyPublication.Epoch(steamId, SessionNonce)))
                    SteamGateway.Log("[Lobby] 无法更新客人身份 " + slot);
            }
            catch (Exception ex) { SteamGateway.Log("[Lobby] 无法更新客人身份：" + ex.Message); }
        }

        public ulong GetPeerIdentity(byte slot)
        {
            if (slot == 0) return HostSteamId;
            if (CurrentLobbyId == 0 || slot >= MaxPlayers) return 0;
            var store = CurrentStore;
            if (store.Owner != HostSteamId) return 0;
            string value = store.Read("io_peer" + slot) ?? string.Empty;
            int split = value.IndexOf('/');
            return split > 0 && ulong.TryParse(value.Substring(0, split), out ulong steamId) &&
                value == LobbyPublication.Epoch(steamId, SessionNonce) && store.Contains(steamId) ? steamId : 0;
        }

        // ------------------------------------------------------------------ 成员

        public List<LobbyMemberInfo> GetMembers()
        {
            var list = new List<LobbyMemberInfo>();
            if (CurrentLobbyId == 0) return list;
            try
            {
                var lobby = new CSteamID(CurrentLobbyId);
                int n = SteamMatchmaking.GetNumLobbyMembers(lobby);
                for (int i = 0; i < n; i++)
                {
                    var m = SteamMatchmaking.GetLobbyMemberByIndex(lobby, i);
                    ulong id = m.m_SteamID;
                    list.Add(new LobbyMemberInfo
                    {
                        SteamId = id,
                        Name = SafePersona(id),
                        IsHost = id == HostSteamId,
                        Slot = SteamMatchmaking.GetLobbyMemberData(lobby, m, KeySlot),
                        Ready = SteamMatchmaking.GetLobbyMemberData(lobby, m, KeyReady),
                        Load = SteamMatchmaking.GetLobbyMemberData(lobby, m, KeyLoad),
                        Version = SteamMatchmaking.GetLobbyMemberData(lobby, m, KeyVer)
                    });
                }
            }
            catch (Exception ex)
            {
                SteamGateway.LogThrottled("members", "[Lobby] GetMembers 异常：" + ex.Message);
            }
            return list;
        }


        private static string SafePersona(ulong steamId)
        {
            try
            {
                var id = new CSteamID(steamId);
                string name = SteamFriends.GetFriendPersonaName(id);
                return string.IsNullOrEmpty(name) ? steamId.ToString(CultureInfo.InvariantCulture) : name;
            }
            catch
            {
                return steamId.ToString(CultureInfo.InvariantCulture);
            }
        }


        private static ulong NewNonce()
        {
            var bytes = new byte[8];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            ulong value = 0;
            for (int i = 0; i < 8; i++) value = (value << 8) | bytes[i];
            return value == 0 ? 1UL : value;
        }

        public void Dispose()
        {
            Leave();
            _inviteCallback.Dispose();
            _dataCallback.Dispose();
            _chatCallback.Dispose();
            _createResult.Dispose();
            _joinResult.Dispose();
            _searchResult.Dispose();
        }
    }
}
