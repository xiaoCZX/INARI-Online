using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Threading.Tasks;
using InariOnline.Core.GameBuild;
using Steamworks;

namespace InariOnline.Steam
{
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
        public const string KeyState = "io_state";
        public const string KeyJoin = "io_join";
        public const string KeyMax = "io_max";
        public const string KeyHost = "io_host";
        public const string KeyNonce = "io_nonce";
        public const string KeyScene = "io_scene";
        public const string KeySlot = "io_slot";
        public const string KeyReady = "io_ready";
        public const string KeyLoad = "io_load";
        public const string KeyVer = "io_ver";
        public const string KeyPw = "io_pw";
        public const string KeyVis = "io_vis";

        private readonly string _gameTag;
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
        private bool _isPublicLobby;
        private string _pendingJoinPassword = string.Empty;
        private readonly HashSet<string> _loggedIncompat = new HashSet<string>();
        private string _lastMetaRepairLog = string.Empty;

        public LobbyRole Role { get; private set; } = LobbyRole.None;
        public ulong CurrentLobbyId { get; private set; }
        public ulong HostSteamId { get; private set; }
        public ulong SessionNonce { get; private set; }
        public int MaxPlayers { get; private set; } = 2;
        public bool IsJoinable { get; private set; }
        public string LobbyState { get; private set; } = "lobby";
        public string LastError { get; private set; } = string.Empty;
        /// <summary>当前房间/本次加入的密码校验值（8 字节）；无密码为空。</summary>
        public byte[] PasswordProof { get; private set; } = System.Array.Empty<byte>();
        public bool HasPassword => PasswordProof != null && PasswordProof.Length > 0;
        public bool IsPublicLobby => _isPublicLobby;

        public event Action Changed;
        public event Action<ulong> InviteJoinRequested;

        public SteamLobbyService(string gameTag)
        {
            _gameTag = gameTag;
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
                Changed?.Invoke();
            }
        }

        // ------------------------------------------------------------------ 房主：创建大厅

        public async Task<ulong> HostAsync(int maxPlayers, bool publicLobby = false, bool allowLateJoin = true, string roomPassword = null)
        {
            if (Role != LobbyRole.None) throw new InvalidOperationException("already in a lobby");
            if (!SteamGateway.IsReady()) throw new InvalidOperationException("Steam 未就绪");
            if (!await WaitForSteamLoggedOnAsync(5000).ConfigureAwait(true))
                throw new InvalidOperationException("无法连接 Steam 服务器：请确认 Steam 已在线（不是离线模式）、网络正常，然后稍后重试");
            maxPlayers = Math.Max(2, Math.Min(4, maxPlayers));
            LastError = string.Empty;
            _pendingRoomPassword = roomPassword ?? string.Empty;
            _pendingPublicLobby = publicLobby;
            PasswordProof = System.Array.Empty<byte>();
            var tcs = new TaskCompletionSource<ulong>();
            _pendingCreate = tcs;
            var call = SteamMatchmaking.CreateLobby(publicLobby ? ELobbyType.k_ELobbyTypePublic : ELobbyType.k_ELobbyTypeFriendsOnly, maxPlayers);
            _createResult.Set(call);
            var finished = await Task.WhenAny(tcs.Task, Task.Delay(15000)).ConfigureAwait(true);
            if (finished != tcs.Task || !tcs.Task.IsCompleted)
            {
                if (ReferenceEquals(_pendingCreate, tcs)) _pendingCreate = null;
                throw new TimeoutException("创建大厅超时");
            }
            return await tcs.Task.ConfigureAwait(true);
        }

        private void OnLobbyCreated(LobbyCreated_t result, bool ioFailure)
        {
            var tcs = _pendingCreate;
            _pendingCreate = null;
            if (tcs == null) return;
            if (ioFailure || result.m_eResult != EResult.k_EResultOK || result.m_ulSteamIDLobby == 0)
            {
                LastError = MapCreateError(result.m_eResult, ioFailure);
                SteamGateway.Log($"[Lobby] 创建大厅失败 ioFailure={ioFailure} result={result.m_eResult} -> {LastError}");
                tcs.TrySetException(new InvalidOperationException(LastError));
                return;
            }

            ulong lobbyId = result.m_ulSteamIDLobby;
            var lobby = new CSteamID(lobbyId);
            Role = LobbyRole.Host;
            CurrentLobbyId = lobbyId;
            HostSteamId = SteamGateway.LocalSteamId;
            SessionNonce = NewNonce();
            MaxPlayers = GetMaxPlayersFromLobby(lobby);
            LobbyState = "lobby";
            IsJoinable = true;

            // 写入会合元数据（键名与文档一致；失败时记录但继续）
            bool ok = true;
            ok &= SteamMatchmaking.SetLobbyData(lobby, KeyProto, GameBuildCatalog.ProtocolVersion.ToString(CultureInfo.InvariantCulture));
            ok &= SteamMatchmaking.SetLobbyData(lobby, KeyMod, GameBuildCatalog.ModVersion);
            ok &= SteamMatchmaking.SetLobbyData(lobby, KeyGame, _gameTag);
            ok &= SteamMatchmaking.SetLobbyData(lobby, KeyMode, "coop");
            ok &= SteamMatchmaking.SetLobbyData(lobby, KeyState, LobbyState);
            ok &= SteamMatchmaking.SetLobbyData(lobby, KeyJoin, "1");
            ok &= SteamMatchmaking.SetLobbyData(lobby, KeyMax, MaxPlayers.ToString(CultureInfo.InvariantCulture));
            ok &= SteamMatchmaking.SetLobbyData(lobby, KeyHost, HostSteamId.ToString(CultureInfo.InvariantCulture));
            ok &= SteamMatchmaking.SetLobbyData(lobby, KeyNonce, SessionNonce.ToString("x16", CultureInfo.InvariantCulture));
            _isPublicLobby = _pendingPublicLobby;
            ok &= SteamMatchmaking.SetLobbyData(lobby, KeyVis, _isPublicLobby ? "public" : "private");
            if (!string.IsNullOrEmpty(_pendingRoomPassword))
            {
                PasswordProof = InariOnline.Core.Protocol.RoomPassword.ComputeProof(_pendingRoomPassword, SessionNonce);
                ok &= SteamMatchmaking.SetLobbyData(lobby, KeyPw, InariOnline.Core.Protocol.RoomPassword.ToHex(PasswordProof));
            }
            else
            {
                PasswordProof = System.Array.Empty<byte>();
                ok &= SteamMatchmaking.SetLobbyData(lobby, KeyPw, string.Empty);
            }
            ok &= SteamMatchmaking.SetLobbyJoinable(lobby, true);
            SteamMatchmaking.SetLobbyMemberData(lobby, KeySlot, "0");
            SteamMatchmaking.SetLobbyMemberData(lobby, KeyReady, "1");
            SteamMatchmaking.SetLobbyMemberData(lobby, KeyVer, GameBuildCatalog.ModVersion);
            SteamFriends.SetRichPresence("connect", "+connect_lobby " + lobbyId.ToString(CultureInfo.InvariantCulture));
            SteamFriends.SetRichPresence("status", "INARI Online 大厅（等待队友）");
            SteamGateway.Log($"[Lobby] 大厅已创建 lobby={lobbyId} max={MaxPlayers} public={_pendingPublicLobby} password={HasPassword} nonce={SessionNonce:x16} metadataOk={ok}");
            tcs.TrySetResult(lobbyId);
            Changed?.Invoke();
        }

        // ------------------------------------------------------------------ 搜索

        public async Task<List<LobbySummary>> SearchAsync()
        {
            if (!SteamGateway.IsReady()) throw new InvalidOperationException("Steam 未就绪");
            if (!await WaitForSteamLoggedOnAsync(3000).ConfigureAwait(true))
                throw new InvalidOperationException("无法连接 Steam 服务器：请确认 Steam 已在线（不是离线模式），然后稍后重试");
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
                throw new TimeoutException("搜索大厅超时");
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
                tcs.TrySetException(new InvalidOperationException("RequestLobbyList failed (ioFailure)"));
                return;
            }
            int count = Math.Min((int)result.m_nLobbiesMatching, 50);
            for (int i = 0; i < count; i++)
            {
                var lobby = SteamMatchmaking.GetLobbyByIndex(i);
                if (!lobby.IsValid()) continue;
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
            string mode = SteamMatchmaking.GetLobbyData(lobby, KeyMode);
            string state = SteamMatchmaking.GetLobbyData(lobby, KeyState);
            int.TryParse(SteamMatchmaking.GetLobbyData(lobby, KeyMax), out var max);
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
                MaxPlayers = max <= 0 ? 2 : max,
                Compatible = true,
                Incompatibility = string.Empty,
                HasPassword = !string.IsNullOrEmpty(SteamMatchmaking.GetLobbyData(lobby, KeyPw)),
                IsPublic = string.Equals(SteamMatchmaking.GetLobbyData(lobby, KeyVis), "public", StringComparison.OrdinalIgnoreCase)
            };
            if (owner != host)
            {
                summary.Compatible = false;
                summary.Incompatibility = "房主已离开（僵尸大厅）";
                LogIncompatible(summary, protoStr, mode, tag, owner, host, "房主已离开（owner≠io_host）");
                return summary; // 在 UI 层过滤
            }
            if (!int.TryParse(protoStr, out var proto) || proto != GameBuildCatalog.ProtocolVersion)
            {
                summary.Compatible = false;
                summary.Incompatibility = $"协议版本不一致（{protoStr}）";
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
        public void MaintainHostMetadata()
        {
            if (Role != LobbyRole.Host || CurrentLobbyId == 0) return;
            try
            {
                var lobby = new CSteamID(CurrentLobbyId);
                string pwHex = PasswordProof != null && PasswordProof.Length > 0 ? InariOnline.Core.Protocol.RoomPassword.ToHex(PasswordProof) : string.Empty;
                var expected = new[]
                {
                    KeyProto, GameBuildCatalog.ProtocolVersion.ToString(CultureInfo.InvariantCulture),
                    KeyMod, GameBuildCatalog.ModVersion,
                    KeyGame, _gameTag ?? string.Empty,
                    KeyMode, "coop",
                    KeyHost, HostSteamId.ToString(CultureInfo.InvariantCulture),
                    KeyNonce, SessionNonce.ToString("x16", CultureInfo.InvariantCulture),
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
                    bool ok = SteamMatchmaking.SetLobbyData(lobby, key, want);
                    repaired++;
                    string log = $"[Lobby] 修复大厅元数据 {key}：'{cur}' -> '{want}' ok={ok}";
                    if (_lastMetaRepairLog != log)
                    {
                        _lastMetaRepairLog = log;
                        SteamGateway.Log(log);
                    }
                }
                if (repaired == 0) _lastMetaRepairLog = string.Empty;
            }
            catch (Exception ex) { SteamGateway.LogThrottled("meta-repair", "[Lobby] MaintainHostMetadata 异常：" + ex.Message); }
        }

        // ------------------------------------------------------------------ 客人：加入

        public async Task<bool> JoinAsync(ulong lobbyId, string password = null)
        {
            if (Role != LobbyRole.None) throw new InvalidOperationException("already in a lobby");
            if (!SteamGateway.IsReady()) throw new InvalidOperationException("Steam 未就绪");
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
                if (ReferenceEquals(_pendingJoin, tcs)) _pendingJoin = null;
                throw new TimeoutException("加入大厅超时");
            }
            return await tcs.Task.ConfigureAwait(true);
        }

        private void OnLobbyEnter(LobbyEnter_t result, bool ioFailure)
        {
            var tcs = _pendingJoin;
            _pendingJoin = null;
            if (tcs == null) return; // 自己创建大厅触发的 LobbyEnter：忽略
            var lobby = new CSteamID(result.m_ulSteamIDLobby);
            if (ioFailure || result.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                var resp = (EChatRoomEnterResponse)result.m_EChatRoomEnterResponse;
                LastError = MapEnterError(resp, ioFailure);
                SteamGateway.Log($"[Lobby] 加入大厅失败 lobby={result.m_ulSteamIDLobby} response={resp} -> {LastError}");
                tcs.TrySetException(new InvalidOperationException(LastError));
                return;
            }

            string protoStr = SteamMatchmaking.GetLobbyData(lobby, KeyProto);
            string tag = SteamMatchmaking.GetLobbyData(lobby, KeyGame);
            string mode = SteamMatchmaking.GetLobbyData(lobby, KeyMode);
            string hostStr = SteamMatchmaking.GetLobbyData(lobby, KeyHost);
            string nonceStr = SteamMatchmaking.GetLobbyData(lobby, KeyNonce);
            string ownerStr = SteamMatchmaking.GetLobbyOwner(lobby).m_SteamID.ToString(CultureInfo.InvariantCulture);
            if (ownerStr == "0" && !string.IsNullOrEmpty(hostStr)) ownerStr = hostStr; // 极少数情况刚进大厅查不到 owner：以 io_host 为准

            string reason = null;
            ulong nonce = 0;
            if (!int.TryParse(protoStr, out var proto) || proto != GameBuildCatalog.ProtocolVersion) reason = $"协议版本不一致（大厅 {protoStr}，本地 {GameBuildCatalog.ProtocolVersion}）";
            else if (!string.Equals(mode, "coop", StringComparison.Ordinal)) reason = "大厅模式不是 coop";
            else if (!string.Equals(tag, _gameTag, StringComparison.OrdinalIgnoreCase)) reason = $"游戏版本不一致（大厅 {tag}，本地 {_gameTag}）";
            else if (hostStr != ownerStr) reason = "房主已离开（大厅所有权已转移）";
            else if (!ulong.TryParse(nonceStr, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out nonce)) reason = "大厅缺少会话 nonce";

            if (reason == null)
            {
                // 密码校验：大厅数据 io_pw 非空表示加密，用 SHA256(password + nonce) 前 8 字节比对
                string pwHash = SteamMatchmaking.GetLobbyData(lobby, KeyPw);
                if (!string.IsNullOrEmpty(pwHash))
                {
                    if (string.IsNullOrEmpty(_pendingJoinPassword)) reason = "该房间已加密，请输入房间密码";
                    else
                    {
                        var proof = InariOnline.Core.Protocol.RoomPassword.ComputeProof(_pendingJoinPassword, nonce);
                        if (!string.Equals(InariOnline.Core.Protocol.RoomPassword.ToHex(proof), pwHash, StringComparison.OrdinalIgnoreCase))
                            reason = "房间密码错误，请重新输入";
                        else PasswordProof = proof;
                    }
                }
            }

            if (reason != null)
            {
                LastError = reason;
                SteamGateway.Log($"[Lobby] 拒绝加入 lobby={lobby.m_SteamID}：{reason}");
                SteamMatchmaking.LeaveLobby(lobby);
                tcs.TrySetException(new InvalidOperationException(reason));
                return;
            }

            if (!ulong.TryParse(hostStr, NumberStyles.None, CultureInfo.InvariantCulture, out var hostId)) hostId = new CSteamID(result.m_ulSteamIDLobby).m_SteamID;
            SessionNonce = nonce;
            HostSteamId = hostId;
            CurrentLobbyId = lobby.m_SteamID;
            Role = LobbyRole.Guest;
            LobbyState = SteamMatchmaking.GetLobbyData(lobby, KeyState);
            int.TryParse(SteamMatchmaking.GetLobbyData(lobby, KeyMax), out var max);
            MaxPlayers = max <= 0 ? 2 : max;
            SteamMatchmaking.SetLobbyMemberData(lobby, KeyVer, GameBuildCatalog.ModVersion);
            SteamMatchmaking.SetLobbyMemberData(lobby, KeyReady, "0");
            SteamMatchmaking.SetLobbyMemberData(lobby, KeyLoad, "0");
            SteamGateway.Log($"[Lobby] 已加入大厅 lobby={lobby.m_SteamID} host={hostId} nonce={nonce:x16} state={LobbyState} max={MaxPlayers}");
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

        private static string MapCreateError(EResult result, bool ioFailure)
        {
            if (ioFailure) return "Steam 网络异常，创建房间失败，请稍后重试";
            switch (result)
            {
                case EResult.k_EResultNoConnection:
                    return "无法连接 Steam 服务器：请确认 Steam 已在线（不是离线模式）且网络正常，然后稍后重试";
                case EResult.k_EResultTimeout:
                    return "Steam 服务器响应超时，请稍后重试";
                case EResult.k_EResultLimitExceeded:
                case EResult.k_EResultRateLimitExceeded:
                    return "操作太频繁，请等待几秒后重试";
                case EResult.k_EResultLoggedInElsewhere:
                    return "Steam 账号在其他地方登录，请检查 Steam 登录状态";
                case EResult.k_EResultServiceUnavailable:
                case EResult.k_EResultBusy:
                    return "Steam 服务暂时不可用，请稍后重试";
                case EResult.k_EResultAccessDenied:
                    return "Steam 拒绝创建房间（请确认账号状态正常、游戏是通过 Steam 启动的）";
                default:
                    return $"创建房间失败（Steam 返回 {result}），请稍后重试";
            }
        }

        private static string MapEnterError(EChatRoomEnterResponse resp, bool ioFailure)
        {
            if (ioFailure) return "Steam 网络异常，加入失败，请重试";
            switch (resp)
            {
                case EChatRoomEnterResponse.k_EChatRoomEnterResponseDoesntExist:
                    return "房间不存在或已关闭：请确认房主仍在房间中，并重新复制完整的加入码";
                case EChatRoomEnterResponse.k_EChatRoomEnterResponseFull:
                    return "房间已满";
                case EChatRoomEnterResponse.k_EChatRoomEnterResponseNotAllowed:
                    return "房主未开放加入";
                case EChatRoomEnterResponse.k_EChatRoomEnterResponseBanned:
                    return "你已被房主屏蔽，无法加入";
                case EChatRoomEnterResponse.k_EChatRoomEnterResponseLimited:
                    return "Steam 账号受限，无法加入";
                case EChatRoomEnterResponse.k_EChatRoomEnterResponseMemberBlockedYou:
                case EChatRoomEnterResponse.k_EChatRoomEnterResponseYouBlockedMember:
                    return "存在屏蔽关系，无法加入";
                default:
                    return $"加入失败（Steam 返回 {resp}），请重试";
            }
        }

        /// <summary>房主调整房间可见性：公开（Public，可在列表搜索到）/ 私密（FriendsOnly，仅好友/邀请/加入码）。</summary>
        public bool SetVisibility(bool publicLobby)
        {
            if (Role != LobbyRole.Host || CurrentLobbyId == 0) return false;
            try
            {
                bool ok = SteamMatchmaking.SetLobbyType(new CSteamID(CurrentLobbyId), publicLobby ? ELobbyType.k_ELobbyTypePublic : ELobbyType.k_ELobbyTypeFriendsOnly);
                _isPublicLobby = publicLobby;
                ok &= SteamMatchmaking.SetLobbyData(new CSteamID(CurrentLobbyId), KeyVis, publicLobby ? "public" : "private");
                SteamGateway.Log($"[Lobby] 房间可见性设为 {(publicLobby ? "公开" : "私密")} ok={ok}");
                return ok;
            }
            catch (Exception ex) { SteamGateway.Log("[Lobby] SetVisibility 异常：" + ex.Message); return false; }
        }

        /// <summary>房主设置/清除房间密码：proof 为空表示清除密码。写入大厅数据 io_pw。</summary>
        public bool UpdatePassword(byte[] proof)
        {
            if (Role != LobbyRole.Host || CurrentLobbyId == 0) return false;
            PasswordProof = proof ?? System.Array.Empty<byte>();
            string hex = PasswordProof.Length > 0 ? InariOnline.Core.Protocol.RoomPassword.ToHex(PasswordProof) : string.Empty;
            bool ok = SteamMatchmaking.SetLobbyData(new CSteamID(CurrentLobbyId), KeyPw, hex);
            SteamGateway.Log($"[Lobby] 更新房间密码 password={HasPassword} ok={ok}");
            return ok;
        }

        // ------------------------------------------------------------------ 房主迁移

        public ulong GetCurrentOwnerSteamId()
        {
            if (CurrentLobbyId == 0) return 0;
            try { return SteamMatchmaking.GetLobbyOwner(new CSteamID(CurrentLobbyId)).m_SteamID; } catch (Exception) { return 0; }
        }

        /// <summary>房主退出前选出“下一位客人”：按大厅成员槽位 io_slot（P1→P2→P3）最小者；槽位缺失时按成员顺序兜底。</summary>
        public bool TryGetNextGuestCandidate(out ulong steamId, out byte slot)
        {
            steamId = 0; slot = 0;
            try
            {
                ulong self = SteamGateway.LocalSteamId;
                var members = GetMembers();
                int bestSlot = int.MaxValue;
                foreach (var m in members)
                {
                    if (m.SteamId == self) continue;
                    int s = 0;
                    int.TryParse(m.Slot, out s);
                    int rank = s > 0 ? s : 100;
                    if (rank < bestSlot || (rank == bestSlot && (steamId == 0 || m.SteamId < steamId)))
                    {
                        bestSlot = rank;
                        steamId = m.SteamId;
                        slot = s > 0 ? (byte)Math.Min(255, s) : (byte)0;
                    }
                }
                return steamId != 0;
            }
            catch (Exception) { return false; }
        }

        /// <summary>把大厅所有权转交给指定新房主（仅原房主调用）。</summary>
        public bool TransferLobbyOwnership(ulong newOwnerSteamId)
        {
            if (Role != LobbyRole.Host || CurrentLobbyId == 0 || newOwnerSteamId == 0) return false;
            try
            {
                bool ok = SteamMatchmaking.SetLobbyOwner(new CSteamID(CurrentLobbyId), new CSteamID(newOwnerSteamId));
                SteamGateway.Log($"[Lobby] 房主迁移：转交大厅所有权给 {newOwnerSteamId} ok={ok}");
                return ok;
            }
            catch (Exception ex) { SteamGateway.Log("[Lobby] TransferLobbyOwnership 异常：" + ex.Message); return false; }
        }

        /// <summary>房主迁移离开大厅：不写 closed/joinable=false，避免把正在移交的房间关掉。</summary>
        public void LeaveForMigration()
        {
            ulong id = CurrentLobbyId;
            try
            {
                if (id != 0)
                {
                    SteamFriends.ClearRichPresence();
                    SteamMatchmaking.LeaveLobby(new CSteamID(id));
                }
            }
            catch (Exception ex) { SteamGateway.Log("[Lobby] LeaveForMigration 异常：" + ex.Message); }
            SteamGateway.Log($"[Lobby] 原房主离开大厅（等待新房主接管）lobby={id}");
            ResetState();
            Changed?.Invoke();
        }

        /// <summary>被顺延为新房主的客人：把自己切换为 Host，写入新房主元数据/新的会话 nonce。</summary>
        public bool PromoteToHostAfterMigration(out string error)
        {
            error = string.Empty;
            if (CurrentLobbyId == 0) { error = "不在大厅中"; return false; }
            try
            {
                var lobby = new CSteamID(CurrentLobbyId);
                ulong owner = SteamMatchmaking.GetLobbyOwner(lobby).m_SteamID;
                if (owner != SteamGateway.LocalSteamId)
                {
                    bool setOk = SteamMatchmaking.SetLobbyOwner(lobby, new CSteamID(SteamGateway.LocalSteamId));
                    SteamGateway.Log($"[Lobby] 房主迁移：本地不是大厅 owner({owner})，尝试 SetLobbyOwner ok={setOk}");
                    owner = SteamMatchmaking.GetLobbyOwner(lobby).m_SteamID;
                    if (owner != SteamGateway.LocalSteamId)
                    {
                        error = $"无法成为大厅 owner（当前 owner={owner}）";
                        return false;
                    }
                }
                Role = LobbyRole.Host;
                HostSteamId = SteamGateway.LocalSteamId;
                SessionNonce = NewNonce();
                MaxPlayers = GetMaxPlayersFromLobby(lobby);
                LobbyState = "lobby";
                IsJoinable = true;
                PasswordProof = System.Array.Empty<byte>();
                _pendingRoomPassword = string.Empty;
                _isPublicLobby = string.Equals(SteamMatchmaking.GetLobbyData(lobby, KeyVis), "public", StringComparison.OrdinalIgnoreCase);
                _pendingPublicLobby = _isPublicLobby;
                _loggedIncompat.Clear();
                bool ok = true;
                ok &= SteamMatchmaking.SetLobbyData(lobby, KeyProto, GameBuildCatalog.ProtocolVersion.ToString(CultureInfo.InvariantCulture));
                ok &= SteamMatchmaking.SetLobbyData(lobby, KeyMod, GameBuildCatalog.ModVersion);
                ok &= SteamMatchmaking.SetLobbyData(lobby, KeyGame, _gameTag);
                ok &= SteamMatchmaking.SetLobbyData(lobby, KeyMode, "coop");
                ok &= SteamMatchmaking.SetLobbyData(lobby, KeyState, LobbyState);
                ok &= SteamMatchmaking.SetLobbyData(lobby, KeyJoin, "1");
                ok &= SteamMatchmaking.SetLobbyData(lobby, KeyMax, MaxPlayers.ToString(CultureInfo.InvariantCulture));
                ok &= SteamMatchmaking.SetLobbyData(lobby, KeyHost, HostSteamId.ToString(CultureInfo.InvariantCulture));
                ok &= SteamMatchmaking.SetLobbyData(lobby, KeyNonce, SessionNonce.ToString("x16", CultureInfo.InvariantCulture));
                ok &= SteamMatchmaking.SetLobbyData(lobby, KeyVis, _isPublicLobby ? "public" : "private");
                ok &= SteamMatchmaking.SetLobbyData(lobby, KeyPw, string.Empty);
                ok &= SteamMatchmaking.SetLobbyJoinable(lobby, true);
                SteamMatchmaking.SetLobbyMemberData(lobby, KeySlot, "0");
                SteamMatchmaking.SetLobbyMemberData(lobby, KeyReady, "1");
                SteamMatchmaking.SetLobbyMemberData(lobby, KeyVer, GameBuildCatalog.ModVersion);
                SteamFriends.SetRichPresence("connect", "+connect_lobby " + CurrentLobbyId.ToString(CultureInfo.InvariantCulture));
                SteamFriends.SetRichPresence("status", "INARI Online 大厅（新房主）");
                SteamGateway.Log($"[Lobby] 房主迁移：本地成为新房主 lobby={CurrentLobbyId} max={MaxPlayers} public={_isPublicLobby} nonce={SessionNonce:x16} metadataOk={ok}");
                Changed?.Invoke();
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        /// <summary>等待中的客人从大厅元数据读取新房主信息（KeyHost/KeyNonce 已由新房主更新）。</summary>
        public bool TryRefreshHostFromMetadata(ulong oldHostSteamId, out ulong newHostSteamId, out ulong newNonce)
        {
            newHostSteamId = 0; newNonce = 0;
            if (CurrentLobbyId == 0) return false;
            try
            {
                var lobby = new CSteamID(CurrentLobbyId);
                string hostStr = SteamMatchmaking.GetLobbyData(lobby, KeyHost);
                string nonceStr = SteamMatchmaking.GetLobbyData(lobby, KeyNonce);
                if (!ulong.TryParse(hostStr, NumberStyles.None, CultureInfo.InvariantCulture, out ulong host) || host == 0) return false;
                if (host == oldHostSteamId || host == SteamGateway.LocalSteamId) return false;
                if (!ulong.TryParse(nonceStr, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong nonce) || nonce == 0) return false;
                newHostSteamId = host; newNonce = nonce;
            }
            catch (Exception) { return false; }
            HostSteamId = newHostSteamId;
            SessionNonce = newNonce;
            PasswordProof = System.Array.Empty<byte>();
            try
            {
                var lobby = new CSteamID(CurrentLobbyId);
                LobbyState = SteamMatchmaking.GetLobbyData(lobby, KeyState);
                if (string.IsNullOrEmpty(LobbyState)) LobbyState = "lobby";
                int.TryParse(SteamMatchmaking.GetLobbyData(lobby, KeyMax), out int max);
                if (max >= 2) MaxPlayers = max;
            }
            catch (Exception) { }
            SteamGateway.Log($"[Lobby] 房主迁移：已从大厅元数据发现新房主 {HostSteamId}，nonce={SessionNonce:x16}，准备重新连接");
            return true;
        }

        // ------------------------------------------------------------------ 离开 / 关闭

        public void Leave()
        {
            if (CurrentLobbyId == 0) { ResetState(); return; }
            var lobby = new CSteamID(CurrentLobbyId);
            try
            {
                if (Role == LobbyRole.Host)
                {
                    SteamMatchmaking.SetLobbyData(lobby, KeyJoin, "0");
                    SteamMatchmaking.SetLobbyData(lobby, KeyState, "closed");
                    SteamMatchmaking.SetLobbyJoinable(lobby, false);
                }
                SteamFriends.ClearRichPresence();
                SteamMatchmaking.LeaveLobby(lobby);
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
            IsJoinable = false;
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

        public void SetLobbyState(string state, bool joinable)
        {
            if (Role != LobbyRole.Host || CurrentLobbyId == 0) return;
            var lobby = new CSteamID(CurrentLobbyId);
            if (LobbyState != state)
            {
                LobbyState = state;
                SteamMatchmaking.SetLobbyData(lobby, KeyState, state);
            }
            if (IsJoinable != joinable)
            {
                IsJoinable = joinable;
                SteamMatchmaking.SetLobbyData(lobby, KeyJoin, joinable ? "1" : "0");
                SteamMatchmaking.SetLobbyJoinable(lobby, joinable);
            }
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

        /// <summary>当前大厅成员列表里是否仍有主机（主机退出/关闭房间后很快消失，用于客人判定房主已离开）。</summary>
        public bool IsHostInLobby()
        {
            if (CurrentLobbyId == 0) return false;
            try
            {
                var lobby = new CSteamID(CurrentLobbyId);
                int n = SteamMatchmaking.GetNumLobbyMembers(lobby);
                for (int i = 0; i < n; i++)
                {
                    if (SteamMatchmaking.GetLobbyMemberByIndex(lobby, i).m_SteamID == HostSteamId) return true;
                }
                return false;
            }
            catch (Exception) { return true; }
        }

        public bool IsHostStillOwner()
        {
            if (CurrentLobbyId == 0) return false;
            try
            {
                ulong owner = SteamMatchmaking.GetLobbyOwner(new CSteamID(CurrentLobbyId)).m_SteamID;
                if (owner == 0) return true; // 暂时取不到（Steam 抖动/正在离开）：不据此判定房主离开，避免误退出房间
                return owner == HostSteamId;
            }
            catch (Exception)
            {
                return true;
            }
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

        private static int GetMaxPlayersFromLobby(CSteamID lobby)
        {
            int.TryParse(SteamMatchmaking.GetLobbyData(lobby, KeyMax), out var max);
            return max <= 0 ? 2 : max;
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
