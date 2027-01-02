using System;
using System.Collections.Generic;
using InariOnline.Core.GameBuild;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;

namespace InariOnline.Core.Net
{
    public sealed class HostOptions
    {
        public byte MaxPlayers = ProtocolConstants.MaxPlayers;
        public ushort TickRate = 60;
        public byte SnapshotHz = 20;
        public float InputStaleSeconds = 0.25f;
        public float LoadTimeoutSeconds = 60f;
        public byte ProtocolVersion = GameBuildCatalog.ProtocolVersion;
        public string ModVersion = GameBuildCatalog.WireCompatibleVersion;
        public uint GameBuildHash;
        public SessionRules Rules = new SessionRules();
        public int SnapshotByteBudget = 900;
        public Func<uint> CombatClockMs;
        public Func<float> CombatAttackPower;
        public Func<StorySyncMsg> BuildStorySync;
        public bool SupportsBossChallenge;
        public Func<bool> BossChallengeEntryClosed;
        /// <summary>房间密码校验值；非空时 JoinRequest 必须携带匹配的 PasswordProof。</summary>
        public byte[] RequiredPasswordProof = Array.Empty<byte>();
        public LobbyAdmission Admission;
    }

    public sealed class HostPeerState
    {
        public byte PlayerId;
        public HostConnection Connection { get; internal set; }
        public ulong SteamId => Connection.SteamId;
        public bool Connected = true;
        public bool Joined;
        public bool Ready;
        internal uint LoadedRoundId;
        internal bool StoryAcknowledged;
        internal bool SupportsBossChallenge;
        internal float NextStorySendAt;
        internal byte[] StoryPayload;
        public byte[] RejoinToken = new byte[16]; // Reserved wire field. Host admission currently uses Steam identity.
        public readonly InputBuffer Input = new InputBuffer();
        public ushort LastConsumedInputSeq;
        public uint LastBaselineId;
        public int KickedOrLeft;
        internal float KickedDisconnectAt = -1f;
        public uint CombatConnection { get; internal set; }
        internal uint CombatScene, CombatVisit, LastFx;
        internal bool CombatPresent;
        internal AvatarStateMsg CombatPose;
        internal ShurikenFxMsg KunaiLaunch;
        internal readonly ShurikenFxState KunaiVisuals = new ShurikenFxState();
        internal CombatAttackRate AttackRate = new CombatAttackRate();

        internal void ResetCombat()
        {
            CombatVisit = LastFx = 0;
            CombatPresent = false;
            InvalidateCombatScene();
            AttackRate = new CombatAttackRate();
        }

        internal void InvalidateCombatScene()
        {
            CombatScene = 0;
            CombatPose = null;
            KunaiLaunch = null;
            KunaiVisuals.Clear();
        }
    }

    /// <summary>
    /// 房主侧会话状态机（M4）：JoinRequest 校验 → JoinAccepted → PlayerReady → BeginLoad → LoadComplete → StartSession → 输入/快照/事件/基线。
    /// 纯逻辑，不依赖 Unity/Steam/LiteNetLib；所有时间由 Tick(dt) 推进，便于确定性测试。
    /// </summary>
    public sealed class HostSession
    {
        private readonly IPacketTransport _transport;
        private readonly IHostPacketTransport _hostTransport;
        private readonly IHostGame _game;
        private readonly HostOptions _options;
        private readonly Dictionary<byte, HostPeerState> _peers = new Dictionary<byte, HostPeerState>();
        private readonly ulong[] _latestGeneration = new ulong[byte.MaxValue + 1];
        private readonly byte[] _tokenScratch = new byte[16];
        private float _clock;
        private double _tickAccumulator;
        private float _loadStartedAt;
        private uint _hostTick;
        private ushort _snapshotSeq;
        private uint _baselineCounter;
        private uint _eventId;
        private uint _teamRespawnGeneration;
        private string _currentSceneId = string.Empty;
        private uint _roundCounter;
        private byte[] _loadingStory;
        private bool _disposed;
        private uint _combatRound, _combatConnection, _combatScene, _combatVisit, _combatSequence;
        private readonly ShurikenFxState _kunaiVisuals = new ShurikenFxState();
        private ulong _legacyGeneration;

        private sealed class PeerRate
        {
            public double ControlTokens = 60, InputTokens = 120, AvatarTokens = 120, VoiceTokens = 180, ChatTokens = 10;
            public float ControlLast = -9999f, InputLast = -9999f, AvatarLast = -9999f, VoiceLast = -9999f, ChatLast = -9999f;
            public float StateSyncLast = -9999f;
        }

        private readonly Dictionary<byte, PeerRate> _rates = new Dictionary<byte, PeerRate>();
        /// <summary>因超速/限频被丢弃的包计数（控制 30/s、输入 120/s、姿态 120/s、语音 180/s、留言 10/s、状态同步请求 1 次/5s）。</summary>
        public long RateLimitedPackets { get; private set; }

        public SessionState State { get; private set; } = SessionState.Lobby;
        public uint RoundId { get; private set; }
        public bool IsBossChallenge { get; private set; }
        private bool SendsStory => !IsBossChallenge && _options.BuildStorySync != null;
        public bool HostSceneReady { get; set; } = true;
        public RoundEndReason LastRoundEndReason { get; private set; }
        public uint HostTick => _hostTick;
        public float Clock => _clock;
        public int JoinedPlayerCount
        {
            get
            {
                int n = 0;
                foreach (var p in _peers.Values) if (p.Joined) n++;
                return n;
            }
        }
        public long SnapshotEntitiesDropped { get; private set; }
        public long SnapshotHazardWarningsDropped { get; private set; }
        public HostOptions Options => _options;
        public SessionRules Rules => _options.Rules;
        public long SnapshotsSent { get; private set; }
        public long InputTicksApplied { get; private set; }
        public long UnknownPackets { get; private set; }
        public long InvalidPackets { get; private set; }

        public event Action<byte> PlayerJoined;
        public event Action<byte, DisconnectReasonCode> PlayerLeft;
        public event Action<byte> PlayerReadyChanged;
        public event Action<SessionState> StateChanged;
        public event Action<byte, string> BaselineSent;
        public event Action<byte, string> BaselineSendFailed;
        public event Action<byte, string> StorySyncFailed;
        public event Action<byte, LoadFailure> PlayerLoadFailed;
        public event Action<byte> GatherRequested;
        public event Action<byte, GatherResponseMsg> GatherResponded;
        public event Action<byte, GatherArrivalMsg> GatherArrivalReceived;
        public event Action<byte> BossGoRequested;
        public event Action<byte, ChatSendMsg> ChatSendRequested;
        public event Action<byte, CutsceneTriggerMsg> CutsceneTriggerReceived;
        public event Action<byte, bool> PlayerPresenceReceived;
        public event Action<byte, bool> SavePresenceReceived;
        public event Action<byte, AvatarStateMsg> AvatarStateReceived;
        public event Action<byte, RespawnActivatedMsg> RespawnPointActivatedReceived;
        public event Action<byte, DeathStateMsg> DeathStateReceived;
        public event Action<byte, CatchUpArrivalMsg> CatchUpArrivalReceived;
        public event Action<byte> CatchUpRequested;
        public event Action<byte, CombatAttackMsg> CombatAttackReceived;
        public event Action<byte, ShurikenFxMsg> ShurikenFxReceived;
        /// <summary>房主端：收到某客人发来的语音包（尚未校验/重写 sender；由 VoiceRouter 处理）。</summary>
        public event Action<byte, byte[]> VoicePacketReceived;
        public long VoicePacketsSent { get; private set; }

        public HostSession(IPacketTransport transport, IHostGame game, HostOptions options)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _hostTransport = transport as IHostPacketTransport;
            _game = game ?? throw new ArgumentNullException(nameof(game));
            _options = options ?? new HostOptions();
            if (!LobbyPublication.IsCapacity(_options.MaxPlayers)) _options.MaxPlayers = ProtocolConstants.MaxPlayers;
            if (!SetRules(_options.Rules)) _options.Rules = new SessionRules { MaxPlayers = _options.MaxPlayers };
            if (_options.TickRate < 10 || _options.TickRate > 120) _options.TickRate = 60;
            if (_options.SnapshotHz < 1 || _options.SnapshotHz > _options.TickRate) _options.SnapshotHz = 20;
            if (_hostTransport != null)
            {
                _hostTransport.ConnectionOpened += OnConnectionOpened;
                _hostTransport.ConnectionClosed += OnConnectionClosed;
                _hostTransport.ConnectionPacketReceived += OnConnectionPacket;
            }
            else
            {
                _transport.PeerConnected += OnPeerConnected;
                _transport.PeerDisconnected += OnPeerDisconnected;
                _transport.PacketReceived += OnPacketReceived;
            }
        }

        public bool TryGetPeer(byte playerId, out HostPeerState peer) => _peers.TryGetValue(playerId, out peer);

        public HostPeerState FindMigrationCandidate(Func<ulong, bool> canHost)
        {
            for (byte id = 1; id < _options.MaxPlayers; id++)
                if (_peers.TryGetValue(id, out var peer) && peer.Joined && peer.Connected && peer.SteamId != 0 && canHost(peer.SteamId))
                    return peer;
            return null;
        }

        private bool TryGetRoundPeer(byte peerId, uint roundId, out HostPeerState peer) =>
            _peers.TryGetValue(peerId, out peer) && peer.Joined && peer.Connected &&
            State == SessionState.InGame && RoundId == roundId;

        // ------------------------------------------------------------------ 传输事件

        private void OnPeerConnected(byte peerId) => OnConnectionOpened(new HostConnection(peerId, 0, ++_legacyGeneration, 0));

        private void OnConnectionOpened(HostConnection connection)
        {
            if (_latestGeneration[connection.PlayerId] >= connection.Generation) return;
            _latestGeneration[connection.PlayerId] = connection.Generation;
            if (_peers.TryGetValue(connection.PlayerId, out var previous)) RemovePeer(previous, DisconnectReasonCode.TransportClosed);
            _peers[connection.PlayerId] = new HostPeerState { PlayerId = connection.PlayerId, Connection = connection };
        }

        private void OnConnectionClosed(HostConnection connection, DisconnectReasonCode reason)
        {
            if (_peers.TryGetValue(connection.PlayerId, out var peer) && peer.Connection.Matches(connection)) RemovePeer(peer, reason);
        }

        private void OnConnectionPacket(HostConnection connection, PacketChannel channel, byte[] payload)
        {
            if (_peers.TryGetValue(connection.PlayerId, out var peer) && peer.Connection.Matches(connection))
                OnPacketReceived(connection.PlayerId, channel, payload);
        }

        private PeerRate RateFor(byte peerId)
        {
            if (!_rates.TryGetValue(peerId, out var r))
            {
                r = new PeerRate();
                _rates[peerId] = r;
            }
            return r;
        }

        private bool TakeToken(ref double tokens, ref float last, double ratePerSecond, double capacity)
        {
            float dt = _clock - last;
            if (dt < 0f) dt = 0f;
            if (dt > 10f) dt = 10f;
            last = _clock;
            tokens = Math.Min(capacity, tokens + dt * ratePerSecond);
            if (tokens < 1.0) return false;
            tokens -= 1.0;
            return true;
        }

        private void OnPeerDisconnected(byte peerId, DisconnectReasonCode reason)
        {
            if (_peers.TryGetValue(peerId, out var peer)) RemovePeer(peer, reason);
        }

        private void RemovePeer(HostPeerState peer, DisconnectReasonCode reason)
        {
            byte peerId = peer.PlayerId;
            peer.Connected = false;
            bool wasJoined = peer.Joined;
            try
            {
                if (wasJoined)
                {
                    peer.Joined = false;
                    InvalidateCombatScene(peer);
                    try { _game.OnPlayerLeft(peerId, reason); }
                    finally { PlayerLeft?.Invoke(peerId, reason); }
                    TryFinishLoadingAfterRemoval();
                }
            }
            finally
            {
                if (_peers.TryGetValue(peerId, out var current) && ReferenceEquals(peer, current))
                {
                    _peers.Remove(peerId);
                    _rates.Remove(peerId);
                }
            }
        }

        private void OnPacketReceived(byte peerId, PacketChannel channel, byte[] payload)
        {
            if (_disposed || payload == null || payload.Length == 0) { InvalidPackets++; return; }
            if (!_peers.TryGetValue(peerId, out var peer) || !peer.Connected) return;
            var rate = RateFor(peerId);
            switch (channel)
            {
                case PacketChannel.Control:
                    if (!TakeToken(ref rate.ControlTokens, ref rate.ControlLast, 30.0, 60.0)) { RateLimitedPackets++; return; }
                    break;
                case PacketChannel.Input:
                    if (!TakeToken(ref rate.InputTokens, ref rate.InputLast, 120.0, 120.0)) { RateLimitedPackets++; return; }
                    break;
                case PacketChannel.Avatar:
                    if (!TakeToken(ref rate.AvatarTokens, ref rate.AvatarLast, 120.0, 120.0)) { RateLimitedPackets++; return; }
                    break;
                case PacketChannel.Voice:
                    if (!TakeToken(ref rate.VoiceTokens, ref rate.VoiceLast, 180.0, 180.0)) { RateLimitedPackets++; return; }
                    break;
            }
            var id = (MsgId)payload[0];
            var r = new PacketReader(payload, 1, payload.Length - 1);
            switch (channel)
            {
                case PacketChannel.Control:
                    HandleControl(peerId, id, ref r);
                    break;
                case PacketChannel.Input:
                    HandleInput(peerId, id, ref r);
                    break;
                case PacketChannel.Avatar:
                    HandleAvatar(peerId, id, ref r);
                    break;
                case PacketChannel.Voice:
                    HandleVoice(peerId, payload);
                    break;
                default:
                    UnknownPackets++;
                    break;
            }
        }

        private void HandleControl(byte peerId, MsgId id, ref PacketReader r)
        {
            switch (id)
            {
                case MsgId.JoinRequest:
                    if (JoinRequestMsg.TryDecode(r, out var join)) HandleJoinRequest(peerId, join);
                    else InvalidPackets++;
                    break;
                case MsgId.PlayerReady:
                    if (!PlayerReadyMsg.TryDecode(r, out var ready)) { InvalidPackets++; break; }
                    if (State == SessionState.Lobby && _peers.TryGetValue(peerId, out var p) && p.Joined)
                    {
                        p.Ready = ready.Ready;
                        PlayerReadyChanged?.Invoke(peerId);
                    }
                    break;
                case MsgId.BossChallengeSupport:
                    if (!r.IsAtEnd) { InvalidPackets++; break; }
                    if (State != SessionState.Closed && _peers.TryGetValue(peerId, out var capable) && capable.Joined && capable.Connected)
                        capable.SupportsBossChallenge = true;
                    break;
                case MsgId.LoadComplete:
                    if (!LoadCompleteMsg.TryDecode(r, out var lc)) { InvalidPackets++; break; }
                    if (State == SessionState.Loading && lc.RoundId == RoundId && lc.SceneId == _currentSceneId &&
                        _peers.TryGetValue(peerId, out var pl) && pl.Joined)
                    {
                        if (!lc.Ok) HandleLoadFailure(pl, lc.Failure);
                        else
                        {
                            pl.LoadedRoundId = RoundId;
                            StartSession();
                        }
                    }
                    break;
                case MsgId.StateSyncRequest:
                    if (!SimpleExtraMessages.TryDecodeRound(r, out var syncRound)) { InvalidPackets++; break; }
                    if (TryGetRoundPeer(peerId, syncRound, out var ps))
                    {
                        var rss = RateFor(peerId);
                        if (_clock - rss.StateSyncLast < 5f) { RateLimitedPackets++; break; } // 基线请求限频 1 次/5 秒
                        rss.StateSyncLast = _clock;
                        SendBaseline(ps);
                    }
                    break;
                case MsgId.StorySyncAck:
                    if (!SimpleExtraMessages.TryDecodeRound(r, out var storyRound)) { InvalidPackets++; break; }
                    if (storyRound == RoundId && _peers.TryGetValue(peerId, out var storyPeer) && storyPeer.Joined && storyPeer.StoryPayload != null)
                    {
                        storyPeer.StoryAcknowledged = true;
                        storyPeer.StoryPayload = null;
                        if (State == SessionState.Loading) StartSession();
                    }
                    break;
                case MsgId.Ping:
                    if (PingMsg.TryDecodePing(r, out var clientTime))
                    {
                        Send(peerId, PacketChannel.Control, PacketDelivery.ReliableOrdered, PingMsg.EncodePong(clientTime, CombatNowMs));
                    }
                    else InvalidPackets++;
                    break;
                case MsgId.GatherRequest:
                    if (!SimpleExtraMessages.TryDecodeRound(r, out var gatherRound)) InvalidPackets++;
                    else if (TryGetRoundPeer(peerId, gatherRound, out _)) GatherRequested?.Invoke(peerId);
                    break;
                case MsgId.GatherResponse:
                    if (GatherResponseMsg.TryDecode(r, out var gr))
                    {
                        if (TryGetRoundPeer(peerId, gr.RoundId, out _)) GatherResponded?.Invoke(peerId, gr);
                    }
                    else InvalidPackets++;
                    break;
                case MsgId.GatherArrival:
                    if (!GatherArrivalMsg.TryDecode(r, out var gatherArrival)) InvalidPackets++;
                    else if (TryGetRoundPeer(peerId, gatherArrival.RoundId, out _)) GatherArrivalReceived?.Invoke(peerId, gatherArrival);
                    break;
                case MsgId.BossGoRequest:
                    if (!SimpleExtraMessages.TryDecodeRound(r, out var bossRound)) InvalidPackets++;
                    else if (TryGetRoundPeer(peerId, bossRound, out _)) BossGoRequested?.Invoke(peerId);
                    break;
                case MsgId.ChatSend:
                    if (ChatSendMsg.TryDecode(r, out var chat))
                    {
                        if (_peers.TryGetValue(peerId, out var pc) && pc.Joined)
                        {
                            var rchat = RateFor(peerId);
                            if (!TakeToken(ref rchat.ChatTokens, ref rchat.ChatLast, 10.0, 10.0)) { RateLimitedPackets++; break; } // 留言限频 10/s
                            ChatSendRequested?.Invoke(peerId, chat);
                        }
                    }
                    else InvalidPackets++;
                    break;
                case MsgId.SystemChat:
                case MsgId.CutsceneSync:
                    InvalidPackets++;
                    break;
                case MsgId.CutsceneTrigger:
                    if (CutsceneTriggerMsg.TryDecode(r, out var ct))
                    {
                        if (TryGetRoundPeer(peerId, ct.RoundId, out _)) CutsceneTriggerReceived?.Invoke(peerId, ct);
                    }
                    else InvalidPackets++;
                    break;
                case MsgId.PlayerPresence:
                    if (PlayerPresenceMsg.TryDecode(r, out var pp))
                    {
                        if (TryGetRoundPeer(peerId, pp.RoundId, out var presencePeer))
                        {
                            presencePeer.CombatPresent = pp.InGame;
                            if (!presencePeer.CombatPresent) InvalidateCombatScene(presencePeer);
                            SavePresenceReceived?.Invoke(peerId, pp.InSave);
                            PlayerPresenceReceived?.Invoke(peerId, pp.InGame);
                        }
                    }
                    else InvalidPackets++;
                    break;
                case MsgId.RespawnPointActivated:
                    if (RespawnActivatedMsg.TryDecode(r, out var rp))
                    {
                        if (rp.Index != 0 || !ProtocolValidation.IsCheckpointPosition(rp.X, rp.Y)) { InvalidPackets++; break; }
                        if (TryGetRoundPeer(peerId, rp.RoundId, out _))
                        {
                            if (rp.PlayerId != peerId) rp.PlayerId = peerId;
                            RespawnPointActivatedReceived?.Invoke(peerId, rp);
                        }
                    }
                    else InvalidPackets++;
                    break;
                case MsgId.CatchUpRequest:
                    if (!SimpleExtraMessages.TryDecodeRound(r, out var cuRound)) InvalidPackets++;
                    else if (TryGetRoundPeer(peerId, cuRound, out _)) CatchUpRequested?.Invoke(peerId);
                    break;
                case MsgId.DeathState:
                    if (!DeathStateMsg.TryDecode(r, out var death)) InvalidPackets++;
                    else if (TryGetRoundPeer(peerId, death.RoundId, out _)) DeathStateReceived?.Invoke(peerId, death);
                    break;
                case MsgId.CatchUpArrival:
                    if (!CatchUpArrivalMsg.TryDecode(r, out var arrival)) InvalidPackets++;
                    else if (TryGetRoundPeer(peerId, arrival.RoundId, out _)) CatchUpArrivalReceived?.Invoke(peerId, arrival);
                    break;
                case MsgId.CombatAttack:
                    if (CombatAttackMsg.TryDecode(r, out var ca))
                    {
                        if (!ProtocolValidation.ValidateCombatAttack(ca)) { InvalidPackets++; break; }
                        HandleCombatAttack(peerId, ca);
                    }
                    else InvalidPackets++;
                    break;
                case MsgId.ShurikenFx:
                    if (ShurikenFxMsg.TryDecode(r, out var sfx))
                    {
                        if (!ProtocolValidation.ValidateShurikenFx(sfx)) { InvalidPackets++; break; }
                        HandleShurikenFx(peerId, sfx);
                    }
                    else InvalidPackets++;
                    break;
                case MsgId.CombatScene:
                    if (!CombatSceneMsg.TryDecode(r, out var visit)) { InvalidPackets++; break; }
                    if (State == SessionState.InGame && _peers.TryGetValue(peerId, out var combatPeer) && combatPeer.Joined &&
                        visit.Round == _combatRound && visit.Connection == combatPeer.CombatConnection &&
                        CombatPolicy.IsNewer(visit.Visit, combatPeer.CombatVisit))
                    {
                        InvalidateCombatScene(combatPeer);
                        combatPeer.CombatScene = visit.SceneHash;
                        combatPeer.CombatVisit = visit.Visit;
                    }
                    break;
                default:
                    UnknownPackets++;
                    break;
            }
        }

        private void HandleAvatar(byte peerId, MsgId id, ref PacketReader r)
        {
            if (id != MsgId.AvatarState) { UnknownPackets++; return; }
            if (!AvatarStateMsg.TryDecode(r, out var msg)) { InvalidPackets++; return; }
            if (!ProtocolValidation.ValidateAndClampAvatar(ref msg)) { InvalidPackets++; return; }
            if (!TryGetRoundPeer(peerId, msg.RoundId, out var peer)) return;
            if (msg.PlayerId != peerId) msg.PlayerId = peerId; // 身份以隧道分配为准，防止伪造
            if (msg.CombatRound == _combatRound && msg.CombatConnection == peer.CombatConnection &&
                msg.CombatVisit != 0 && CombatPolicy.IsFresh(CombatNowMs, msg.CombatTimeMs, CombatPolicy.PoseLifetimeMs))
            {
                // An avatar can overtake the reliable visit announcement. It can invalidate the old pose
                // immediately, but cannot authorize combat in the new visit until the announcement arrives.
                if (CombatPolicy.IsNewer(msg.CombatVisit, peer.CombatVisit)) InvalidateCombatScene(peer);
                if (msg.CombatVisit == peer.CombatVisit && msg.SceneHash == peer.CombatScene && peer.CombatPresent &&
                    (peer.CombatPose == null || Sequence.IsNewer(msg.Seq, peer.CombatPose.Seq)))
                    peer.CombatPose = msg;
            }
            AvatarStateReceived?.Invoke(peerId, msg);
        }

        private uint CombatNowMs => _options.CombatClockMs?.Invoke() ?? NowMs();

        public void SetCombatScene(uint sceneHash)
        {
            if (State != SessionState.InGame || _combatScene == sceneHash) return;
            ClearShurikenFx(_kunaiVisuals, _combatScene);
            _combatScene = sceneHash;
            CombatPolicy.Next(ref _combatVisit);
            foreach (var peer in _peers.Values)
                if (peer.Joined) SendCombatScene(peer);
        }

        private void SendCombatScene(HostPeerState peer) => SendControl(peer.PlayerId, new CombatSceneMsg
        {
            Round = _combatRound, Connection = peer.CombatConnection, SceneHash = _combatScene, Visit = _combatVisit
        }.Encode());

        public bool TryGetCombatPose(byte playerId, uint scene, out AvatarStateMsg pose)
        {
            pose = null;
            if (State != SessionState.InGame || !_peers.TryGetValue(playerId, out var peer) || !peer.Connected || !peer.Joined ||
                !peer.CombatPresent || peer.CombatScene != scene || !CombatPolicy.IsPresent(peer.CombatPose, scene) ||
                !CombatPolicy.IsFresh(CombatNowMs, peer.CombatPose.CombatTimeMs, CombatPolicy.PoseLifetimeMs)) return false;
            pose = peer.CombatPose;
            return true;
        }

        private void HandleCombatAttack(byte playerId, CombatAttackMsg attack)
        {
            uint now = CombatNowMs;
            if (attack.HostVisit != _combatVisit || !TryGetCombatPose(playerId, _combatScene, out var pose) ||
                !MatchesCombatPeer(attack.Stamp, _peers[playerId], now, CombatPolicy.AttackLifetimeMs) ||
                !CombatPolicy.AuthorizeAttack(attack, pose, _combatScene, _options.CombatAttackPower?.Invoke() ?? 10f)) return;
            var peer = _peers[playerId];
            bool kunaiTeleport = attack.Shape == CombatAttackMsg.KunaiTeleportShape;
            if (kunaiTeleport && !CombatPolicy.MatchesKunaiThrow(attack, peer.KunaiLaunch)) return;
            if (!peer.AttackRate.TryTake(attack, now)) { RateLimitedPackets++; return; }
            if (kunaiTeleport) peer.KunaiLaunch = null;
            CombatAttackReceived?.Invoke(playerId, attack);
        }

        private void HandleShurikenFx(byte playerId, ShurikenFxMsg fx)
        {
            if (!TryGetRoundPeer(playerId, fx.Stamp.Round, out var peer) || !peer.CombatPresent ||
                !fx.Stamp.IsFor(_combatRound, peer.CombatConnection, peer.CombatScene, peer.CombatVisit) ||
                (peer.LastFx != 0 && !CombatPolicy.IsNewer(fx.Stamp.Sequence, peer.LastFx))) return;
            if (fx.Kind != ShurikenFxMsg.Remove &&
                (!CombatPolicy.IsFresh(CombatNowMs, fx.Stamp.TimeMs, CombatPolicy.FxLifetimeMs) ||
                 !TryGetCombatPose(playerId, fx.Stamp.SceneHash, out var pose) || !CombatPolicy.IsFxNearPose(fx, pose))) return;

            peer.LastFx = fx.Stamp.Sequence;
            if (!peer.KunaiVisuals.TryApply(fx)) return;
            if (fx.Kind == ShurikenFxMsg.Throw) peer.KunaiLaunch = fx;
            RelayShurikenFx(fx, fx.Stamp.SceneHash, fx.Stamp.TimeMs, playerId);
            if (fx.Stamp.SceneHash == _combatScene) ShurikenFxReceived?.Invoke(playerId, fx);
        }

        private void InvalidateCombatScene(HostPeerState peer)
        {
            ClearShurikenFx(peer.KunaiVisuals, peer.CombatScene, peer);
            peer.InvalidateCombatScene();
        }

        private void ClearShurikenFx(ShurikenFxState visuals, uint scene, HostPeerState source = null)
        {
            if (State == SessionState.InGame && scene != 0)
            {
                uint now = CombatNowMs;
                byte owner = source?.PlayerId ?? 0;
                foreach (ulong id in visuals.VisualIds)
                {
                    var remove = new ShurikenFxMsg { Kind = ShurikenFxMsg.Remove, VisualId = id };
                    RelayShurikenFx(remove, scene, now, owner);
                    if (source != null && scene == _combatScene)
                    {
                        remove.Stamp = MakeCombatStamp(source, scene, now);
                        ShurikenFxReceived?.Invoke(owner, remove);
                    }
                }
            }
            visuals.Clear();
        }

        private bool MatchesCombatPeer(CombatStamp stamp, HostPeerState peer, uint now, int lifetimeMs) =>
            stamp.IsFor(_combatRound, peer.CombatConnection, peer.CombatScene, peer.CombatVisit) &&
            CombatPolicy.IsFresh(now, stamp.TimeMs, lifetimeMs);

        public bool SendPlayerHurt(byte playerId, uint scene, PlayerHurtMsg hurt)
        {
            if (hurt == null || scene != _combatScene || !TryGetCombatPose(playerId, scene, out _)) return false;
            hurt.Target = playerId;
            if (!ProtocolValidation.ValidateAndClampPlayerHurt(ref hurt)) return false;
            hurt.Stamp = MakeCombatStamp(_peers[playerId], scene, CombatNowMs);
            hurt.HostVisit = _combatVisit;
            SendControl(playerId, hurt.Encode());
            return true;
        }

        public void SendShurikenFx(uint scene, ShurikenFxMsg fx)
        {
            if (State != SessionState.InGame || scene == 0 || scene != _combatScene ||
                !ProtocolValidation.ValidateShurikenFx(fx) || !_kunaiVisuals.TryApply(fx)) return;
            RelayShurikenFx(fx, scene, CombatNowMs, 0);
        }

        private void RelayShurikenFx(ShurikenFxMsg fx, uint scene, uint time, byte owner)
        {
            var original = fx.Stamp;
            fx.Owner = owner;
            try
            {
                foreach (var peer in _peers.Values)
                {
                    if (peer.PlayerId == owner || !peer.Joined || !peer.Connected || peer.CombatScene != scene) continue;
                    if (fx.Kind != ShurikenFxMsg.Remove && !TryGetCombatPose(peer.PlayerId, scene, out _)) continue;
                    fx.Stamp = MakeCombatStamp(peer, scene, time);
                    SendControl(peer.PlayerId, fx.Encode());
                }
            }
            finally { fx.Stamp = original; }
        }

        private CombatStamp MakeCombatStamp(HostPeerState peer, uint scene, uint time) =>
            new CombatStamp(_combatRound, peer.CombatConnection, scene, peer.CombatVisit, CombatPolicy.Next(ref _combatSequence), time);

        private void HandleVoice(byte peerId, byte[] payload)
        {
            if (payload == null || payload.Length < VoiceConstants.HeaderBytes || payload.Length > VoiceConstants.MaxPacketBytes) { InvalidPackets++; return; }
            if (State != SessionState.InGame && State != SessionState.Loading) return;
            if (!_peers.TryGetValue(peerId, out var peer) || !peer.Joined) return;
            VoicePacketReceived?.Invoke(peerId, payload);
        }

        private void HandleInput(byte peerId, MsgId id, ref PacketReader r)
        {
            if (id != MsgId.InputFrame) { UnknownPackets++; return; }
            if (!InputFrame.TryDecode(r, out var frame)) { InvalidPackets++; return; }
            if (!TryGetRoundPeer(peerId, frame.RoundId, out var peer)) return;
            peer.Input.AddFrame(frame, _clock);
        }

        private void HandleJoinRequest(byte peerId, JoinRequestMsg req)
        {
            if (!_peers.TryGetValue(peerId, out var peer) || peer.Joined || !peer.Connected) return;

            if (req.ProtoVersion != GameBuildCatalog.ProtocolVersion || req.ProtoVersion != _options.ProtocolVersion)
            {
                RejectJoin(peerId, JoinRejectReason.VersionMismatch, $"protocol {req.ProtoVersion} != {_options.ProtocolVersion}");
                return;
            }
            if (!string.Equals(req.ModVersion, _options.ModVersion, StringComparison.Ordinal))
            {
                RejectJoin(peerId, JoinRejectReason.VersionMismatch, $"mod {req.ModVersion} != {_options.ModVersion}");
                return;
            }
            if (req.GameBuildHash != _options.GameBuildHash)
            {
                RejectJoin(peerId, JoinRejectReason.GameBuildMismatch, $"game build {req.GameBuildHash:x8} != {_options.GameBuildHash:x8}");
                return;
            }
            if (IsBossChallenge || _options.BossChallengeEntryClosed?.Invoke() == true)
            {
                RejectJoin(peerId, JoinRejectReason.GameInProgress, BossChallengeRound.AdmissionClosed);
                return;
            }
            var admissionRejection = _options.Admission?.ValidateJoin(peer.Connection, req);
            if (admissionRejection.HasValue)
            {
                RejectJoin(peerId, admissionRejection.Value, "lobby admission denied");
                return;
            }
            if (_options.Admission == null && _options.RequiredPasswordProof != null && _options.RequiredPasswordProof.Length > 0 &&
                !RoomPassword.ProofEquals(req.PasswordProof, _options.RequiredPasswordProof))
            {
                RejectJoin(peerId, JoinRejectReason.InvalidPassword, "room password required");
                return;
            }
            if (State != SessionState.Lobby && State != SessionState.InGame)
            {
                // 加载/切换阶段暂不接受；大厅阶段正常加入；游戏进行中允许“迟到加入”：客人先进入房间会话，由客人点击“进入游戏”后再进入关卡
                RejectJoin(peerId, JoinRejectReason.GameInProgress, $"session state {State}");
                return;
            }
            if (peerId == 0 || peerId >= _options.MaxPlayers)
            {
                RejectJoin(peerId, JoinRejectReason.LobbyFull, "player id out of range");
                return;
            }
            if (JoinedPlayerCount + 1 >= _options.MaxPlayers) // +1 房主
            {
                RejectJoin(peerId, JoinRejectReason.LobbyFull, "room is full");
                return;
            }

            FillRandom(peer.RejoinToken);
            peer.Joined = true;
            peer.ResetCombat();
            peer.CombatConnection = CombatPolicy.Next(ref _combatConnection);
            peer.Ready = false;
            peer.Input.StaleAfterSeconds = _options.InputStaleSeconds;
            _game.OnPlayerJoined(peerId);
            _options.Admission?.Joined(peer.Connection);
            _hostTransport?.CompleteJoin(peer.Connection);

            var accepted = new JoinAcceptedMsg
            {
                PlayerId = peerId,
                Slot = peerId,
                TickRate = _options.TickRate,
                SnapshotHz = _options.SnapshotHz,
                HostTick = _hostTick,
                RejoinToken = peer.RejoinToken,
                Rules = _options.Rules
            };
            Send(peerId, PacketChannel.Control, PacketDelivery.ReliableOrdered, accepted.Encode());
            if (State == SessionState.InGame)
            {
                // 迟到加入（房主已在游戏中）：把当前会话规则/开始消息与基线/剧情同步一并补发给新客人
                SendStartSession(peer, _hostTick);
                TrySendStory(peer);
                SendBaseline(peer);
            }
            PlayerJoined?.Invoke(peerId);
        }

        private void RejectJoin(byte peerId, JoinRejectReason reason, string message)
        {
            if (_hostTransport != null && _peers.TryGetValue(peerId, out var peer))
            {
                _hostTransport.RejectJoin(peer.Connection, reason, message);
                return;
            }
            var frame = new JoinRejectedMsg { Reason = reason, Message = message };
            var bytes = frame.Encode();
            _transport.Send(peerId, PacketChannel.Control, PacketDelivery.ReliableOrdered, bytes);
        }

        // ------------------------------------------------------------------ 房主 API

        private bool SetRules(SessionRules rules)
        {
            rules = rules ?? new SessionRules();
            rules.MaxPlayers = _options.MaxPlayers;
            if (!ProtocolValidation.IsValidRules(rules)) return false;
            _options.Rules = rules;
            return true;
        }

        /// <summary>把最新房间规则立即广播给所有已加入客人。</summary>
        public bool BroadcastRulesUpdate(SessionRules rules)
        {
            if (State == SessionState.Closed || !SetRules(rules ?? _options.Rules)) return false;
            var bytes = new RulesUpdateMsg { RoundId = RoundId, Rules = _options.Rules }.Encode();
            Broadcast(PacketChannel.Control, PacketDelivery.ReliableOrdered, bytes);
            return true;
        }

        public void SetRequiredPasswordProof(byte[] proof)
        {
            _options.RequiredPasswordProof = proof ?? Array.Empty<byte>();
            _options.Admission?.SetPassword(proof);
        }

        /// <summary>开始加载场景：Lobby → Loading，广播 BeginLoad；所有已加入客人 LoadComplete 后自动 StartSession。</summary>
        public bool CanBeginBossChallenge()
        {
            if (!_options.SupportsBossChallenge) return false;
            foreach (var peer in _peers.Values)
                if (peer.Joined && !peer.SupportsBossChallenge) return false;
            return true;
        }

        public bool BeginLoad(string sceneId, byte mode = BossChallengeRound.StoryMode)
        {
            if (State != SessionState.Lobby || !HostSceneReady || !ProtocolValidation.IsSceneName(sceneId) ||
                !BossChallengeRound.MatchesScene(mode, sceneId)) return false;
            bool challenge = mode == BossChallengeRound.ChallengeMode;
            if (challenge && !CanBeginBossChallenge()) return false;
            IsBossChallenge = challenge;
            _currentSceneId = sceneId;
            RoundId = CombatPolicy.Next(ref _roundCounter);
            _loadStartedAt = _clock;
            foreach (var peer in _peers.Values) ResetPeerRound(peer);
            SetState(SessionState.Loading);
            var msg = new BeginLoadMsg
            {
                RoundId = RoundId, SceneId = sceneId, Mode = mode, HostTick = _hostTick, IncludesStory = SendsStory
            };
            var bytes = msg.Encode();
            foreach (var p in _peers.Values)
            {
                if (!p.Joined) continue;
                Send(p.PlayerId, PacketChannel.Control, PacketDelivery.ReliableOrdered, bytes);
                TrySendStory(p);
            }
            return true;
        }

        private bool IsPeerLoaded(HostPeerState peer) => peer.LoadedRoundId == RoundId &&
            (!SendsStory || peer.StoryAcknowledged);

        private bool AllJoinedLoaded()
        {
            bool any = false;
            foreach (var p in _peers.Values)
            {
                if (!p.Joined) continue;
                any = true;
                if (!IsPeerLoaded(p)) return false;
            }
            return any;
        }

        /// <summary>进入 InGame：下发 StartSession 并给每个客人发基线。</summary>
        public void StartSession()
        {
            if (!HostSceneReady || (State != SessionState.Loading && State != SessionState.Lobby)) return;
            if (State == SessionState.Loading && !AllJoinedLoaded()) return;
            if (State == SessionState.Lobby)
            {
                if (JoinedPlayerCount != 0) return;
                RoundId = CombatPolicy.Next(ref _roundCounter);
            }
            _loadingStory = null;
            _teamRespawnGeneration = 0;
            _combatRound = RoundId;
            _combatScene = _combatSequence = 0;
            _combatVisit = 1;
            foreach (var peer in _peers.Values) peer.ResetCombat();
            SetState(SessionState.InGame);
            _game.OnSessionStarted(_options.Rules);
            foreach (var p in _peers.Values)
            {
                if (!p.Joined) continue;
                SendStartSession(p, _hostTick + 1);
                SendBaseline(p);
            }
        }

        private void TrySendStory(HostPeerState peer)
        {
            if (!SendsStory || !peer.Joined || peer.StoryAcknowledged || _clock < peer.NextStorySendAt) return;
            peer.NextStorySendAt = _clock + 5f;
            try
            {
                if (peer.StoryPayload == null)
                {
                    if (State == SessionState.Loading)
                        peer.StoryPayload = _loadingStory ??= BuildStoryPayload(_currentSceneId);
                    else
                        peer.StoryPayload = BuildStoryPayload(null);
                }
                SendControl(peer.PlayerId, peer.StoryPayload);
            }
            catch (Exception ex)
            {
                StorySyncFailed?.Invoke(peer.PlayerId, ex.Message);
            }
        }

        private byte[] BuildStoryPayload(string expectedScene)
        {
            var story = _options.BuildStorySync() ?? throw new InvalidOperationException("story data unavailable");
            if (expectedScene != null && story.Scene != expectedScene)
                throw new InvalidOperationException("story scene does not match the round's entry scene");
            story.RoundId = RoundId;
            return story.Encode();
        }

        private void SendStartSession(HostPeerState peer, uint tick)
        {
            SendControl(peer.PlayerId, new StartSessionMsg
            {
                StartHostTick = tick, RoundId = RoundId, CombatRound = _combatRound, CombatConnection = peer.CombatConnection,
                Rules = _options.Rules
            }.Encode());
            SendCombatScene(peer);
        }

        /// <summary>向指定客人发送一条可靠有序的控制消息（召集/剧情同步等扩展消息用）。</summary>
        public void SendControl(byte playerId, byte[] data)
        {
            if (data != null) Send(playerId, PacketChannel.Control, PacketDelivery.ReliableOrdered, data);
        }

        public void BroadcastSystemChat(SystemChatMsg message)
        {
            if (State == SessionState.Closed || message?.HasKnownTemplate != true) return;
            Broadcast(PacketChannel.Control, PacketDelivery.ReliableOrdered, message.Encode());
        }

        public void BroadcastBossChallengeState(BossChallengeState state)
        {
            if (State == SessionState.InGame && IsBossChallenge && state.RoundId == RoundId)
                Broadcast(PacketChannel.Control, PacketDelivery.ReliableOrdered, state.Encode());
        }

        public void SendSystemChat(byte playerId, SystemChatMsg message)
        {
            if (State == SessionState.Closed || message?.HasKnownTemplate != true ||
                !_peers.TryGetValue(playerId, out var peer) || !peer.Joined) return;
            SendControl(playerId, message.Encode());
        }

        public void GetJoinedPlayerIds(List<byte> dst)
        {
            dst.Clear();
            foreach (var p in _peers.Values) if (p.Joined) dst.Add(p.PlayerId);
        }

        public void BroadcastEvent(GameEventMsg ev)
        {
            if (ev == null || State != SessionState.InGame) return;
            ev.RoundId = RoundId;
            if (ev.EventId == 0) ev.EventId = CombatPolicy.Next(ref _eventId);
            Broadcast(PacketChannel.Events, PacketDelivery.ReliableOrdered, ev.Encode());
        }

        public void BroadcastSpawn(EntitySpawnMsg msg)
        {
            if (msg == null || State != SessionState.InGame) return;
            msg.RoundId = RoundId;
            Broadcast(PacketChannel.Events, PacketDelivery.ReliableOrdered, msg.Encode());
        }

        public void BroadcastDespawn(EntityDespawnMsg msg)
        {
            if (msg == null || State != SessionState.InGame) return;
            msg.RoundId = RoundId;
            Broadcast(PacketChannel.Events, PacketDelivery.ReliableOrdered, msg.Encode());
        }

        /// <summary>语音转发：向除 skipPlayerId 外的所有已连接且已加入客人发送语音包。</summary>
        public void BroadcastVoiceExcept(byte skipPlayerId, byte[] data, int offset, int length)
        {
            if (State != SessionState.InGame && State != SessionState.Loading) return;
            if (data == null || offset < 0 || length < VoiceConstants.HeaderBytes ||
                length > VoiceConstants.MaxPacketBytes || length > data.Length - offset) return;
            var delivery = VoicePacket.DeliveryFor(data, offset);
            var copy = new byte[length];
            Buffer.BlockCopy(data, offset, copy, 0, length);
            foreach (var p in _peers.Values)
            {
                if (!p.Joined || !p.Connected || p.PlayerId == skipPlayerId) continue;
                try
                {
                    _transport.Send(p.PlayerId, PacketChannel.Voice, delivery, copy);
                    VoicePacketsSent++;
                }
                catch (Exception) { /* 实时语音发送失败直接丢弃 */ }
            }
        }

        public void Kick(byte playerId, string reason = "kicked")
        {
            if (!_peers.TryGetValue(playerId, out var peer) || !peer.Joined) return;
            KickInternal(peer, reason, JoinRejectReason.Kicked);
        }

        private void KickInternal(HostPeerState peer, string reason, JoinRejectReason code)
        {
            if (_hostTransport != null)
            {
                // Only an explicit kick blocks the guest from reconnecting through the lobby.
                var disconnect = code == JoinRejectReason.Kicked ? DisconnectReasonCode.Kicked : DisconnectReasonCode.Timeout;
                _transport.DisconnectPeer(peer.PlayerId, disconnect);
                return;
            }
            var kick = new KickMsg { PlayerId = peer.PlayerId, Reason = (byte)code, Message = reason ?? string.Empty };
            Send(peer.PlayerId, PacketChannel.Control, PacketDelivery.ReliableOrdered, kick.Encode());
            peer.Joined = false;
            peer.Connected = false;
            peer.KickedOrLeft = 1;
            InvalidateCombatScene(peer);
            // 不立即断开底层连接：让可靠有序的 Kick 消息先送达客人（否则客人可能先收到 RemoteClosed，误以为房主退出）；
            // Tick 中延迟 0.4 秒再断开连接。
            peer.KickedDisconnectAt = _clock + 0.4f;
            _game.OnPlayerLeft(peer.PlayerId, DisconnectReasonCode.Kicked);
            PlayerLeft?.Invoke(peer.PlayerId, DisconnectReasonCode.Kicked);
            TryFinishLoadingAfterRemoval();
        }

        private void TryFinishLoadingAfterRemoval()
        {
            if (State != SessionState.Loading) return;
            if (JoinedPlayerCount == 0) SuspendSessionToLobby("all guests left while loading", RoundEndReason.LoadFailed);
            else StartSession();
        }

        private void HandleLoadFailure(HostPeerState peer, LoadFailure failure)
        {
            peer.LoadedRoundId = 0;
            PlayerLoadFailed?.Invoke(peer.PlayerId, failure);
            string reason = "load failed: " + failure;
            if (JoinedPlayerCount == 1)
                SuspendSessionToLobby(reason, failure == LoadFailure.TimedOut ? RoundEndReason.LoadTimedOut : RoundEndReason.LoadFailed);
            else
                KickInternal(peer, reason, JoinRejectReason.InternalError);
        }

        private void ResetPeerRound(HostPeerState peer)
        {
            peer.LoadedRoundId = 0;
            peer.StoryAcknowledged = false;
            peer.NextStorySendAt = _clock;
            peer.StoryPayload = null;
            peer.Input.Reset();
            peer.LastConsumedInputSeq = 0;
            peer.LastBaselineId = 0;
            peer.ResetCombat();
            if (_rates.TryGetValue(peer.PlayerId, out var rate)) rate.StateSyncLast = float.NegativeInfinity;
        }

        /// <summary>
        /// 本轮游戏结束但房间保留（房主退出存档回到标题）：通知客人退出存档回标题，但不断开隧道、不移除玩家；
        /// 会话状态回到 Lobby，重置各客人的 Ready/Loaded，房主再次进入游戏时可重新 BeginLoad/StartSession。
        /// </summary>
        public bool SuspendSessionToLobby(string reason, RoundEndReason code = RoundEndReason.HostReturned)
        {
            if (State != SessionState.InGame && State != SessionState.Loading) return false;
            if (code == RoundEndReason.ChallengeReload && !IsBossChallenge) return false;
            var bytes = new ReturnToLobbyMsg { RoundId = RoundId, Code = code, Reason = reason ?? string.Empty }.Encode();
            List<byte> failed = null;
            foreach (var p in _peers.Values)
            {
                if (!p.Joined) continue;
                try { Send(p.PlayerId, PacketChannel.Control, PacketDelivery.ReliableOrdered, bytes); }
                catch (Exception) { (failed ??= new List<byte>()).Add(p.PlayerId); }
            }
            foreach (var p in _peers.Values)
            {
                p.Ready = false;
                ResetPeerRound(p);
            }
            ClearRound();
            LastRoundEndReason = code;
            SetState(SessionState.Lobby);
            if (failed != null)
                foreach (byte playerId in failed) _transport.DisconnectPeer(playerId, DisconnectReasonCode.TransportClosed);
            return true;
        }

        private void ClearRound()
        {
            RoundId = 0;
            IsBossChallenge = false;
            _currentSceneId = string.Empty;
            _loadingStory = null;
            _tickAccumulator = 0f;
            _snapshotSeq = 0;
            _combatRound = _combatScene = _combatVisit = _combatSequence = 0;
            _kunaiVisuals.Clear();
        }

        /// <summary>房主→所有客人：模式1 全体阵亡，通知所有客人统一在上一重生点复活。</summary>
        public void BroadcastTeamRespawn()
        {
            if (State != SessionState.InGame) return;
            var bytes = new TeamRespawnMsg { RoundId = RoundId, Generation = NextTeamRespawnGeneration() }.Encode();
            foreach (var p in _peers.Values)
            {
                if (!p.Joined) continue;
                Send(p.PlayerId, PacketChannel.Control, PacketDelivery.ReliableOrdered, bytes);
            }
        }

        public uint NextTeamRespawnGeneration() => ++_teamRespawnGeneration;

        /// <summary>房主离开房间但房间移交下一位客人时，向所有已加入客人发送 HostMigrating（可靠有序）；返回发送人数。</summary>
        public int NotifyHostMigrating(ulong nextHostSteamId, string reason)
        {
            if (State == SessionState.Closed) return 0;
            var bytes = new HostMigratingMsg { NextHostSteamId = nextHostSteamId, Reason = reason ?? string.Empty }.Encode();
            int sent = 0;
            foreach (var p in _peers.Values)
            {
                if (!p.Joined) continue;
                _transport.Send(p.PlayerId, PacketChannel.Control, PacketDelivery.ReliableOrdered, bytes);
                sent++;
            }
            return sent;
        }

        public void EndSession(string message = "host ended session")
        {
            if (State == SessionState.Closed) return;
            var end = new SessionEndMsg { Reason = (byte)DisconnectReasonCode.SessionEnded, Message = message ?? string.Empty };
            var bytes = end.Encode();
            var toClose = new List<byte>();
            foreach (var p in _peers.Values) if (p.Joined) toClose.Add(p.PlayerId);
            foreach (var id in toClose) _transport.Send(id, PacketChannel.Control, PacketDelivery.ReliableOrdered, bytes);
            ClearRound();
            SetState(SessionState.Closed);
            foreach (var id in toClose)
            {
                if (_peers.TryGetValue(id, out var p) && p.Joined)
                {
                    if (_hostTransport != null)
                    {
                        _transport.DisconnectPeer(id, DisconnectReasonCode.SessionEnded);
                        continue;
                    }
                    p.Joined = false;
                    _transport.DisconnectPeer(id, DisconnectReasonCode.SessionEnded);
                    _game.OnPlayerLeft(id, DisconnectReasonCode.SessionEnded);
                    PlayerLeft?.Invoke(id, DisconnectReasonCode.SessionEnded);
                }
            }
        }

        // ------------------------------------------------------------------ 主循环

        // dtSeconds is elapsed wall time. The fixed-rate network simulation can catch up with
        // a slow render frame, but a long stall never runs an unbounded number of simulation ticks.
        public void Tick(float dtSeconds)
        {
            if (_disposed || dtSeconds <= 0f || !ProtocolValidation.IsFinite(dtSeconds)) return;
            _clock += dtSeconds;
            List<byte> kicked = null;
            foreach (var kv in _peers)
            {
                var kp = kv.Value;
                if (kp.KickedDisconnectAt >= 0f && _clock >= kp.KickedDisconnectAt)
                {
                    kp.KickedDisconnectAt = -1f;
                    (kicked ??= new List<byte>()).Add(kp.PlayerId);
                }
            }
            if (kicked != null)
                foreach (byte id in kicked) _transport.DisconnectPeer(id, DisconnectReasonCode.Kicked);

            if (State == SessionState.Loading)
            {
                StartSession();
                if (State == SessionState.Loading && _clock - _loadStartedAt >= _options.LoadTimeoutSeconds)
                    HandleLoadTimeout();
            }
            if (State == SessionState.Loading || State == SessionState.InGame)
                foreach (var p in _peers.Values) TrySendStory(p);
            if (State != SessionState.InGame) return;
            _tickAccumulator += dtSeconds;
            double interval = 1.0 / _options.TickRate;
            const int maxTicksPerFrame = 8;
            int ticks = 0;
            bool snapshotDue = false;
            while (_tickAccumulator >= interval && ticks < maxTicksPerFrame)
            {
                _tickAccumulator -= interval;
                snapshotDue |= RunTick((float)interval);
                ticks++;
            }
            if (_tickAccumulator >= interval) _tickAccumulator %= interval;
            if (snapshotDue) SendSnapshots();
        }

        private void HandleLoadTimeout()
        {
            var pending = new List<HostPeerState>();
            foreach (var p in _peers.Values) if (p.Joined && !IsPeerLoaded(p)) pending.Add(p);
            if (!HostSceneReady || pending.Count == JoinedPlayerCount)
            {
                foreach (var p in pending) PlayerLoadFailed?.Invoke(p.PlayerId, LoadFailure.TimedOut);
                SuspendSessionToLobby("load timeout", RoundEndReason.LoadTimedOut);
                return;
            }
            foreach (var p in pending) HandleLoadFailure(p, LoadFailure.TimedOut);
        }

        private bool RunTick(float interval)
        {
            _hostTick++;
            int snapEvery = Math.Max(1, (int)Math.Round(_options.TickRate / (double)_options.SnapshotHz));

            foreach (var p in _peers.Values)
            {
                if (!p.Joined) continue;
                var sample = p.Input.Consume(_clock);
                p.LastConsumedInputSeq = p.Input.LastConsumedSeq;
                _game.ApplyInput(p.PlayerId, in sample);
                InputTicksApplied++;
            }

            _game.Tick(interval);

            return _hostTick % snapEvery == 0;
        }

        private void SendSnapshots()
        {
            var players = new List<PlayerSnapshot>(4);
            _game.CollectPlayers(players);

            int budget = Math.Max(200, _options.SnapshotByteBudget);
            int headroom = budget - players.Count * Snapshot.PlayerBytes - 40;
            var entities = new List<EntitySnapshot>(64);
            _game.CollectEntities(entities, 64);
            // 按预算裁剪实体
            var candidates = new List<EntitySelectionCandidate>(entities.Count);
            for (int i = 0; i < entities.Count; i++)
            {
                var entity = entities[i];
                candidates.Add(new EntitySelectionCandidate(
                    entity.EntityId, entity.Archetype, Snapshot.EstimateEntityBytes(entity), entity.Archetype == 20,
                    entity.Archetype == BossChallengeHazard.Warning));
            }
            var selected = CoopEntityBalancePolicy.SelectEntityIndices(candidates, entities.Count, headroom);
            SnapshotEntitiesDropped += entities.Count - selected.Length;
            var trimmed = new List<EntitySnapshot>(selected.Length);
            int selectedWarnings = 0;
            int totalWarnings = 0;
            for (int i = 0; i < entities.Count; i++)
                if (entities[i].Archetype == BossChallengeHazard.Warning) totalWarnings++;
            for (int i = 0; i < selected.Length; i++)
            {
                if (entities[selected[i]].Archetype == BossChallengeHazard.Warning) selectedWarnings++;
                trimmed.Add(entities[selected[i]]);
            }
            SnapshotHazardWarningsDropped += totalWarnings - selectedWarnings;
            entities = trimmed;

            _snapshotSeq++;
            foreach (var p in _peers.Values)
            {
                if (!p.Joined) continue;
                var snap = new Snapshot
                {
                    RoundId = RoundId,
                    Tick = _hostTick,
                    Seq = _snapshotSeq,
                    BaselineTick = 0,
                    LastProcessedInputSeq = p.LastConsumedInputSeq,
                    HostTimeMs = NowMs(),
                    SceneHash = (_game as IHostSceneHash) != null ? (_game as IHostSceneHash).GetSceneHash() : 0u,
                    Players = players.ToArray(),
                    Entities = entities.ToArray()
                };
                var bytes = snap.Encode();
                if (bytes.Length > ProtocolConstants.MaxSnapshotBytes)
                {
                    // 极端情况兜底：只发玩家
                    snap.Entities = Array.Empty<EntitySnapshot>();
                    bytes = snap.Encode();
                }
                Send(p.PlayerId, PacketChannel.Snapshots, PacketDelivery.UnreliableSequenced, bytes);
                SnapshotsSent++;
            }
        }

        public void SendBaseline(byte playerId)
        {
            if (_peers.TryGetValue(playerId, out var peer) && peer.Joined) SendBaseline(peer);
        }

        private void SendBaseline(HostPeerState peer)
        {
            if (State != SessionState.InGame) return;
            uint id = CombatPolicy.Next(ref _baselineCounter);
            try
            {
                var baseline = _game.BuildBaseline() ?? Array.Empty<byte>();
                var chunks = BaselineReassembler.Split(baseline, out var count);
                var begin = new BaselineBeginMsg
                {
                    RoundId = RoundId, BaselineId = id, HostTick = _hostTick, UncompressedSize = (uint)baseline.Length,
                    Crc32 = Crc32.Compute(baseline), ChunkCount = count
                };
                Send(peer.PlayerId, PacketChannel.Baseline, PacketDelivery.ReliableOrdered, begin.Encode());
                for (int i = 0; i < chunks.Length; i++)
                {
                    var chunk = new BaselineChunkMsg { RoundId = RoundId, BaselineId = id, Index = (ushort)i, Data = chunks[i] };
                    Send(peer.PlayerId, PacketChannel.Baseline, PacketDelivery.ReliableOrdered, chunk.Encode());
                }
                var end = new BaselineEndMsg { RoundId = RoundId, BaselineId = id, HostTick = _hostTick };
                Send(peer.PlayerId, PacketChannel.Baseline, PacketDelivery.ReliableOrdered, end.Encode());
            }
            catch (Exception ex)
            {
                BaselineSendFailed?.Invoke(peer.PlayerId, ex.Message);
                return;
            }
            peer.LastBaselineId = id;
            BaselineSent?.Invoke(peer.PlayerId, id.ToString());
        }

        private uint NowMs() => (uint)(_clock * 1000f);

        private void Send(byte peerId, PacketChannel channel, PacketDelivery delivery, byte[] data)
        {
            if (State == SessionState.Closed) return;
            _transport.Send(peerId, channel, delivery, data);
        }

        private void Broadcast(PacketChannel channel, PacketDelivery delivery, byte[] data)
        {
            foreach (var p in _peers.Values) if (p.Joined) Send(p.PlayerId, channel, delivery, data);
        }

        private void SetState(SessionState state)
        {
            if (State == state) return;
            State = state;
            StateChanged?.Invoke(state);
        }

        private static void FillRandom(byte[] buffer)
        {
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(buffer);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _rates.Clear();
            if (_hostTransport != null)
            {
                _hostTransport.ConnectionOpened -= OnConnectionOpened;
                _hostTransport.ConnectionClosed -= OnConnectionClosed;
                _hostTransport.ConnectionPacketReceived -= OnConnectionPacket;
            }
            else
            {
                _transport.PeerConnected -= OnPeerConnected;
                _transport.PeerDisconnected -= OnPeerDisconnected;
                _transport.PacketReceived -= OnPacketReceived;
            }
        }
    }
}
