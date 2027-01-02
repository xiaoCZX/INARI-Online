using System;
using System.Collections.Generic;
using InariOnline.Core.GameBuild;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;

namespace InariOnline.Core.Net
{
    public sealed class ClientOptions
    {
        public byte ProtocolVersion = GameBuildCatalog.ProtocolVersion;
        public string ModVersion = GameBuildCatalog.WireCompatibleVersion;
        public uint GameBuildHash;
        public ulong ClientNonce;
        public byte PreferredSlot;
        public byte ExpectedMaxPlayers;
        public byte[] PasswordProof = Array.Empty<byte>();
        public ushort InputHz = 60;
        public int InputRedundancy = 4;
        public float SnapshotTimeoutSeconds = 0.5f;
        public float StateSyncCooldownSeconds = 5f;
        public float LoadTimeoutSeconds = 60f;
        public float BaselineTransferTimeoutSeconds = 3f;
        public float StateSyncRequestTimeoutSeconds = 4f;
        public int StateSyncMaxAttempts = 4;
        public Func<uint> CombatClockMs;
        public bool SupportsBossChallenge;
    }

    /// <summary>
    /// 客人侧会话状态机（M4）：Join → Lobby → Loading（BeginLoad/LoadComplete）→ InGame（输入/快照/事件/基线）。
    /// 对端固定为 peer 0（房主）。
    /// </summary>
    public sealed class ClientSession
    {
        public const byte HostPeerId = 0;
        private const int SystemChatPerSecond = 10;

        private readonly IPacketTransport _transport;
        private readonly IClientGame _game;
        private readonly ClientOptions _options;
        private readonly BaselineReassembler _reassembler = new BaselineReassembler();
        private readonly List<InputSample> _history = new List<InputSample>(); // 最新在前
        private float _clock;
        private double _systemChatTokens = SystemChatPerSecond;
        private float _lastSystemChatAt;
        private double _inputAccumulator;
        private float _pingAccumulator;
        private ushort _inputSeq;
        private ushort _clientTick;
        private ushort _lastSnapshotSeq;
        private bool _hasSnapshot;
        private float _lastSnapshotAt;
        private float _syncRequestDeadline = float.PositiveInfinity;
        private float _baselineDeadline = float.PositiveInfinity;
        private float _nextSyncRequestAt;
        private int _syncAttempts;
        private bool _baselineNeeded;
        private uint _latestBaselineId;
        private uint _lastRoundId;
        private BeginLoadMsg _load;
        private float _loadStartedAt;
        private bool _loadReportedReady;
        private bool _storyAccepted;
        private uint _lastPingTimeMs;
        private bool _pingPending;
        private bool _disposed;
        private uint _combatRound, _combatConnection, _combatScene, _combatVisit, _combatSequence;
        private uint _hostCombatScene, _hostCombatVisit, _lastHurt, _lastFx;
        private uint _combatClockSyncedAt, _combatClockOffset;
        private bool _hasCombatClock;

        public SessionState State { get; private set; } = SessionState.Idle;
        public uint RoundId { get; private set; }
        public bool IsBossChallenge { get; private set; }
        public byte LocalPlayerId { get; private set; }
        public SessionRules Rules { get; private set; } = new SessionRules();
        public byte[] RejoinToken { get; private set; } = new byte[16];
        public ushort TickRate { get; private set; } = 60;
        public byte SnapshotHz { get; private set; } = 20;
        public float Clock => _clock;
        public ushort LastSnapshotSeq => _lastSnapshotSeq;
        public uint LastSnapshotTick { get; private set; }
        public float LastSnapshotAckTime => _lastSnapshotAt;
        public int LastProcessedInputSeq { get; private set; }
        public int RttMs { get; private set; }
        public long SnapshotsReceived { get; private set; }
        public long SnapshotsDroppedStale { get; private set; }
        public long BaselinesApplied { get; private set; }
        public long BaselineBeginsReceived { get; private set; }
        public long BaselineChunksReceived { get; private set; }
        public long BaselineEndsReceived { get; private set; }
        public string LastBaselineError { get; private set; } = string.Empty;
        public bool BaselineSyncFailed { get; private set; }
        public LoadFailure LastLoadFailure { get; private set; }
        public long StateSyncRequests { get; private set; }
        public long InvalidPackets { get; private set; }
        public long UnknownPackets { get; private set; }
        public long SystemChatRateLimitedPackets { get; private set; }
        public long InputFramesSent { get; private set; }
        public long AvatarStatesSent { get; private set; }
        public bool InGame => State == SessionState.InGame;
        public JoinRejectReason? LastJoinRejection { get; private set; }

        public event Action<SessionState> StateChanged;
        public event Action Joined;
        public event Action<string> JoinRejected;
        public event Action<byte[]> BaselineApplied;
        public event Action<string> BaselineRecoveryFailed;
        public event Action<GatherInviteMsg> GatherInviteReceived;
        public event Action<GatherResolvedMsg> GatherResolvedReceived;
        public event Action<GatherStartedMsg> GatherStartedReceived;
        public event Action<GatherTeleportMsg> GatherTeleportReceived;
        public event Action<GatherStateMsg> GatherStateReceived;
        public event Action<CutsceneSyncMsg> CutsceneSyncReceived;
        public event Action<ChatBroadcastMsg> ChatBroadcastReceived;
        public event Action<SystemChatMsg> SystemChatReceived;
        public event Action<StorySyncMsg> StorySyncReceived;
        public event Action<BossChallengeState> BossChallengeStateReceived;
        public event Action<ReturnToLobbyMsg> ReturnedToLobbyReceived;
        public event Action<byte> RespawnPointActivatedReceived;
        public event Action<RespawnActivatedMsg> CheckpointConfirmed;
        public event Action<CatchUpStateMsg> CatchUpStateReceived;
        public event Action<CatchUpTeleportMsg> CatchUpTeleportReceived;
        public event Action<SessionRules> RulesUpdated;
        public event Action<PlayerHurtMsg> PlayerHurtReceived;
        public event Action<HostMigratingMsg> HostMigratingReceived;
        public event Action TeamRespawnReceived;
        public event Action<TeamRespawnMsg> TeamRespawnReceivedWithGeneration;
        public event Action<ShurikenFxMsg> ShurikenFxReceived;
        public event Action<byte[]> VoiceReceived;
        public event Action<VoiceRoster> VoiceRosterReceived;
        public long VoicePacketsSent { get; private set; }

        public ClientSession(IPacketTransport transport, IClientGame game, ClientOptions options)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _game = game ?? throw new ArgumentNullException(nameof(game));
            _options = options ?? new ClientOptions();
            if (_options.InputHz < 10 || _options.InputHz > 120) _options.InputHz = 60;
            if (_options.InputRedundancy < 1 || _options.InputRedundancy > ProtocolConstants.MaxInputSamples) _options.InputRedundancy = 4;
            _options.StateSyncMaxAttempts = Math.Max(1, Math.Min(8, _options.StateSyncMaxAttempts));
            _transport.PeerConnected += OnPeerConnected;
            _transport.PeerDisconnected += OnPeerDisconnected;
            _transport.PacketReceived += OnPacketReceived;
        }

        private void OnPeerConnected(byte peerId)
        {
            if (peerId != HostPeerId) return;
            if (State == SessionState.Idle) SendJoin();
        }

        private void OnPeerDisconnected(byte peerId, DisconnectReasonCode reason)
        {
            if (peerId != HostPeerId) return;
            if (State == SessionState.Closed) return;
            CloseWith(reason, "connection closed: " + reason);
        }

        private void SendJoin()
        {
            var req = new JoinRequestMsg
            {
                ProtoVersion = _options.ProtocolVersion,
                ModVersion = _options.ModVersion,
                GameBuildHash = _options.GameBuildHash,
                ClientNonce = _options.ClientNonce,
                PreferredSlot = _options.PreferredSlot,
                RejoinToken = Array.Empty<byte>(), // v27 reserves this field; reconnect uses Steam membership and normal admission.
                PasswordProof = _options.PasswordProof ?? Array.Empty<byte>()
            };
            SetState(SessionState.Joining);
            _transport.Send(HostPeerId, PacketChannel.Control, PacketDelivery.ReliableOrdered, req.Encode());
        }

        /// <summary>手动发起加入（若 PeerConnected(0) 尚未触发时可主动调用；重复调用无害）。</summary>
        public void Join()
        {
            if (State == SessionState.Idle || State == SessionState.Joining) SendJoin();
        }

        /// <summary>发送客人自身角色的权威姿态/动画状态（Avatar 通道，不可靠保序，约 30Hz）。</summary>
        public void SendAvatarState(byte[] data)
        {
            if (data == null || State != SessionState.InGame) return;
            _transport.Send(HostPeerId, PacketChannel.Avatar, PacketDelivery.UnreliableSequenced, data);
            AvatarStatesSent++;
        }

        /// <summary>向房主发送一条可靠有序的控制消息（召集响应/请求、前往 BOSS 战等）。</summary>
        public void SendControl(byte[] data)
        {
            if (data != null && State != SessionState.Closed) _transport.Send(HostPeerId, PacketChannel.Control, PacketDelivery.ReliableOrdered, data);
        }

        public void SetCombatScene(uint sceneHash)
        {
            if (State != SessionState.InGame || _combatRound == 0 || _combatScene == sceneHash) return;
            _combatScene = sceneHash;
            uint visit = CombatPolicy.Next(ref _combatVisit);
            SendControl(new CombatSceneMsg { Round = _combatRound, Connection = _combatConnection, SceneHash = sceneHash, Visit = visit }.Encode());
        }

        public void SendCombatAvatar(AvatarStateMsg pose)
        {
            if (pose == null) return;
            pose.RoundId = RoundId;
            if (pose.SceneHash == _combatScene && _combatVisit != 0 && TryGetHostTime(out uint now))
            {
                pose.CombatRound = _combatRound;
                pose.CombatConnection = _combatConnection;
                pose.CombatVisit = _combatVisit;
                pose.CombatTimeMs = now;
            }
            SendAvatarState(pose.Encode());
        }

        public bool SendCombatAttack(uint scene, CombatAttackMsg attack)
        {
            if (scene != _hostCombatScene || _hostCombatVisit == 0 || !ProtocolValidation.ValidateAndClampCombatAttack(ref attack) ||
                !TryMakeCombatStamp(scene, out var stamp)) return false;
            attack.Stamp = stamp;
            attack.HostVisit = _hostCombatVisit;
            SendControl(attack.Encode());
            return true;
        }

        public void SendShurikenFx(uint scene, ShurikenFxMsg fx)
        {
            if (!ProtocolValidation.ValidateShurikenFx(fx) ||
                !TryMakeCombatStamp(scene, out var stamp, cleanup: fx.Kind == ShurikenFxMsg.Remove)) return;
            fx.Stamp = stamp;
            fx.Owner = LocalPlayerId;
            SendControl(fx.Encode());
        }

        private bool TryMakeCombatStamp(uint scene, out CombatStamp stamp, bool cleanup = false)
        {
            stamp = default;
            if (State != SessionState.InGame || _combatRound == 0 || scene == 0 || scene != _combatScene ||
                (!TryGetHostTime(out var now) && !cleanup)) return false;
            stamp = new CombatStamp(_combatRound, _combatConnection, scene, _combatVisit, CombatPolicy.Next(ref _combatSequence), now);
            return true;
        }

        private bool TryReceiveCombat(CombatStamp stamp, int lifetimeMs, ref uint lastSequence, bool cleanup = false)
        {
            if (State != SessionState.InGame || !stamp.IsFor(_combatRound, _combatConnection, _combatScene, _combatVisit) ||
                (!cleanup && (!TryGetHostTime(out var now) || !CombatPolicy.IsFresh(now, stamp.TimeMs, lifetimeMs))) ||
                (lastSequence != 0 && !CombatPolicy.IsNewer(stamp.Sequence, lastSequence))) return false;
            lastSequence = stamp.Sequence;
            return true;
        }

        private uint CombatNowMs => _options.CombatClockMs?.Invoke() ?? (uint)(_clock * 1000f);

        private bool TryGetHostTime(out uint time)
        {
            uint now = CombatNowMs;
            time = unchecked(now + _combatClockOffset);
            return _hasCombatClock && CombatPolicy.Age(now, _combatClockSyncedAt) <= 5000;
        }

        private void SendPing()
        {
            _lastPingTimeMs = CombatNowMs;
            _pingPending = true;
            SendControl(PingMsg.EncodePing(_lastPingTimeMs));
        }

        /// <summary>发送一条语音包（不可靠保序独立通道；仅在 InGame/Loading 时发送）。</summary>
        public void SendVoice(byte[] data)
        {
            if (data == null || data.Length < VoiceConstants.HeaderBytes || data.Length > VoiceConstants.MaxPacketBytes) return;
            if (State != SessionState.InGame && State != SessionState.Loading) return;
            _transport.Send(HostPeerId, PacketChannel.Voice, VoicePacket.DeliveryFor(data, 0), data);
            VoicePacketsSent++;
        }

        public void SetReady(bool ready)
        {
            if (State != SessionState.Lobby) return;
            _transport.Send(HostPeerId, PacketChannel.Control, PacketDelivery.ReliableOrdered, new PlayerReadyMsg { Ready = ready }.Encode());
        }

        private void OnPacketReceived(byte peerId, PacketChannel channel, byte[] payload)
        {
            if (_disposed || peerId != HostPeerId || payload == null || payload.Length == 0) { InvalidPackets++; return; }
            var id = (MsgId)payload[0];
            var r = new PacketReader(payload, 1, payload.Length - 1);
            switch (channel)
            {
                case PacketChannel.Control:
                    HandleControl(id, ref r);
                    break;
                case PacketChannel.Snapshots:
                    HandleSnapshot(id, ref r);
                    break;
                case PacketChannel.Events:
                    HandleEvent(id, ref r);
                    break;
                case PacketChannel.Baseline:
                    HandleBaseline(id, ref r);
                    break;
                case PacketChannel.Voice:
                    HandleVoice(payload);
                    break;
                default:
                    UnknownPackets++;
                    break;
            }
        }

        private void HandleVoice(byte[] payload)
        {
            if (payload == null || payload.Length < VoiceConstants.HeaderBytes || payload.Length > VoiceConstants.MaxPacketBytes) { InvalidPackets++; return; }
            if (State != SessionState.InGame && State != SessionState.Loading) return;
            VoiceReceived?.Invoke(payload);
        }

        private void HandleControl(MsgId id, ref PacketReader r)
        {
            switch (id)
            {
                case MsgId.JoinAccepted:
                    if (State != SessionState.Joining) break;
                    var header = r;
                    if (header.TryReadByte(out var protocol) && (protocol != GameBuildCatalog.ProtocolVersion || protocol != _options.ProtocolVersion))
                    {
                        LastJoinRejection = JoinRejectReason.VersionMismatch;
                        CloseWith(DisconnectReasonCode.RemoteClosed, $"protocol {protocol} != {GameBuildCatalog.ProtocolVersion}");
                        break;
                    }
                    if (!JoinAcceptedMsg.TryDecode(r, out var acc)) { InvalidPackets++; break; }
                    if (_options.ExpectedMaxPlayers != 0 && acc.Rules.MaxPlayers != _options.ExpectedMaxPlayers)
                    {
                        CloseWith(DisconnectReasonCode.TransportClosed, "lobby capacity or slot mismatch");
                        break;
                    }
                    LocalPlayerId = acc.PlayerId;
                    TickRate = acc.TickRate;
                    SnapshotHz = acc.SnapshotHz;
                    Rules = acc.Rules ?? new SessionRules();
                    RejoinToken = acc.RejoinToken ?? new byte[16];
                    SetState(SessionState.Lobby);
                    if (_options.SupportsBossChallenge) SendControl(BossChallengeRound.EncodeSupport());
                    Joined?.Invoke();
                    break;
                case MsgId.JoinRejected:
                    if (!JoinRejectedMsg.TryDecode(r, out var rej)) { InvalidPackets++; break; }
                    var reason = rej.Reason;
                    var msg = rej.Message;
                    if (State == SessionState.Joining || State == SessionState.Lobby)
                    {
                        LastJoinRejection = reason;
                        CloseWith(reason == JoinRejectReason.Kicked ? DisconnectReasonCode.Kicked : DisconnectReasonCode.RemoteClosed, $"{reason}: {msg}");
                        JoinRejected?.Invoke($"{reason}: {msg}");
                    }
                    break;
                case MsgId.BeginLoad:
                    if (!BeginLoadMsg.TryDecode(r, out var begin)) { InvalidPackets++; break; }
                    if (State == SessionState.Lobby && (_lastRoundId == 0 || Sequence.IsNewer(begin.RoundId, _lastRoundId))) BeginLoad(begin);
                    break;
                case MsgId.StartSession:
                    if (!StartSessionMsg.TryDecode(r, out var start) || start.CombatRound != start.RoundId ||
                        start.Rules.MaxPlayers != Rules.MaxPlayers) { InvalidPackets++; break; }
                    bool regularStart = State == SessionState.Loading && start.RoundId == RoundId && _loadReportedReady;
                    bool lateJoin = State == SessionState.Lobby && _lastRoundId == 0;
                    if (!regularStart && !lateJoin) break;
                    _combatRound = start.CombatRound;
                    _combatConnection = start.CombatConnection;
                    Rules = start.Rules;
                    RoundId = _lastRoundId = start.RoundId;
                    _lastSnapshotAt = _clock;
                    _load = null;
                    _baselineNeeded = true;
                    _nextSyncRequestAt = _clock + _options.SnapshotTimeoutSeconds;
                    SetState(SessionState.InGame);
                    SendPing();
                    _game.OnSessionStarted(LocalPlayerId, start);
                    break;
                case MsgId.Kick:
                    if (!KickMsg.TryDecode(r, out var kick)) { InvalidPackets++; break; }
                    if (kick.PlayerId == 0 || kick.PlayerId == LocalPlayerId)
                    {
                        CloseWith(DisconnectReasonCode.Kicked, kick.Message ?? "kicked");
                    }
                    break;
                case MsgId.SessionEnd:
                    if (!SessionEndMsg.TryDecode(r, out var end)) { InvalidPackets++; break; }
                    CloseWith((DisconnectReasonCode)end.Reason, end.Message ?? "session ended");
                    break;
                case MsgId.HostMigrating:
                    if (HostMigratingMsg.TryDecode(r, out var hm)) HostMigratingReceived?.Invoke(hm); else InvalidPackets++;
                    break;
                case MsgId.TeamRespawn:
                    if (TeamRespawnMsg.TryDecode(r, out var teamRespawn))
                    {
                        if (IsCurrentRound(teamRespawn.RoundId) && teamRespawn.Generation != 0)
                        {
                            TeamRespawnReceivedWithGeneration?.Invoke(teamRespawn);
                            TeamRespawnReceived?.Invoke();
                        }
                    }
                    else InvalidPackets++;
                    break;
                case MsgId.ShurikenFx:
                    if (ShurikenFxMsg.TryDecode(r, out var sfx))
                    {
                        if (!ProtocolValidation.ValidateShurikenFx(sfx)) { InvalidPackets++; break; }
                        // Ordered removals should still clear their ID after a clock stall or a stale pose.
                        if (sfx.Owner != LocalPlayerId && TryReceiveCombat(sfx.Stamp, CombatPolicy.FxLifetimeMs, ref _lastFx,
                            cleanup: sfx.Kind == ShurikenFxMsg.Remove))
                            ShurikenFxReceived?.Invoke(sfx);
                    }
                    else InvalidPackets++;
                    break;
                case MsgId.Pong:
                    if (!PingMsg.TryDecodePong(r, out var clientTime, out var hostTime)) { InvalidPackets++; break; }
                    if (!_pingPending || clientTime != _lastPingTimeMs) break;
                    _pingPending = false;
                    uint nowMs = CombatNowMs;
                    int rtt = CombatPolicy.Age(nowMs, clientTime);
                    if (rtt >= 0 && rtt < 60000) RttMs = rtt;
                    if (rtt >= 0 && rtt <= 750)
                    {
                        _combatClockOffset = unchecked(hostTime + (uint)(rtt / 2) - nowMs);
                        _combatClockSyncedAt = nowMs;
                        _hasCombatClock = true;
                    }
                    break;
                case MsgId.CombatScene:
                    if (!CombatSceneMsg.TryDecode(r, out var visit)) { InvalidPackets++; break; }
                    if (State == SessionState.InGame && visit.Round == _combatRound && visit.Connection == _combatConnection &&
                        CombatPolicy.IsNewer(visit.Visit, _hostCombatVisit))
                    {
                        _hostCombatScene = visit.SceneHash;
                        _hostCombatVisit = visit.Visit;
                    }
                    break;
                case MsgId.GatherInvite:
                    if (!GatherInviteMsg.TryDecode(r, out var gi)) InvalidPackets++;
                    else if (IsCurrentRound(gi.RoundId)) GatherInviteReceived?.Invoke(gi);
                    break;
                case MsgId.GatherResolved:
                    if (!GatherResolvedMsg.TryDecode(r, out var gr)) InvalidPackets++;
                    else if (IsCurrentRound(gr.RoundId)) GatherResolvedReceived?.Invoke(gr);
                    break;
                case MsgId.GatherStarted:
                    if (!GatherStartedMsg.TryDecode(r, out var gatherStarted)) InvalidPackets++;
                    else if (IsCurrentRound(gatherStarted.RoundId)) GatherStartedReceived?.Invoke(gatherStarted);
                    break;
                case MsgId.GatherTeleport:
                    if (!GatherTeleportMsg.TryDecode(r, out var gatherTeleport)) InvalidPackets++;
                    else if (IsCurrentRound(gatherTeleport.RoundId)) GatherTeleportReceived?.Invoke(gatherTeleport);
                    break;
                case MsgId.GatherState:
                    if (!GatherStateMsg.TryDecode(r, out var gs)) InvalidPackets++;
                    else if (IsCurrentRound(gs.RoundId)) GatherStateReceived?.Invoke(gs);
                    break;
                case MsgId.CutsceneSync:
                    if (!CutsceneSyncMsg.TryDecode(r, out var cs)) InvalidPackets++;
                    else if (cs.ExpectedCount > Rules.MaxPlayers) InvalidPackets++;
                    else if (IsCurrentRound(cs.RoundId)) CutsceneSyncReceived?.Invoke(cs);
                    break;
                case MsgId.RespawnPointActivated:
                    if (!RespawnActivatedMsg.TryDecode(r, out var rp) || !ProtocolValidation.IsPlayerId(rp.PlayerId) || rp.Index == 0) InvalidPackets++;
                    else if (IsCurrentRound(rp.RoundId))
                    {
                        CheckpointConfirmed?.Invoke(rp);
                        RespawnPointActivatedReceived?.Invoke(rp.PlayerId);
                    }
                    break;
                case MsgId.CatchUpState:
                    if (!CatchUpStateMsg.TryDecode(r, out var cus)) InvalidPackets++;
                    else if (IsCurrentRound(cus.RoundId)) CatchUpStateReceived?.Invoke(cus);
                    break;
                case MsgId.CatchUpTeleport:
                    if (!CatchUpTeleportMsg.TryDecode(r, out var cut)) InvalidPackets++;
                    else if (IsCurrentRound(cut.RoundId)) CatchUpTeleportReceived?.Invoke(cut);
                    break;
                case MsgId.RulesUpdate:
                    if (!RulesUpdateMsg.TryDecode(r, out var ru) || ru.Rules.MaxPlayers != Rules.MaxPlayers) InvalidPackets++;
                    else if (IsCurrentRound(ru.RoundId) || (State == SessionState.Loading && RoundId == ru.RoundId) ||
                        (State == SessionState.Lobby && ru.RoundId == 0))
                    {
                        Rules = ru.Rules;
                        RulesUpdated?.Invoke(Rules);
                    }
                    break;
                case MsgId.PlayerHurt:
                    if (PlayerHurtMsg.TryDecode(r, out var ph))
                    {
                        if (!ProtocolValidation.ValidateAndClampPlayerHurt(ref ph)) { InvalidPackets++; break; }
                        if (ph.Target == LocalPlayerId && ph.HostVisit == _hostCombatVisit && ph.Stamp.SceneHash == _hostCombatScene &&
                            TryReceiveCombat(ph.Stamp, CombatPolicy.HurtLifetimeMs, ref _lastHurt))
                            PlayerHurtReceived?.Invoke(ph);
                    }
                    else InvalidPackets++;
                    break;
                case MsgId.ChatBroadcast:
                    if (ChatBroadcastMsg.TryDecode(r, out var cb)) ChatBroadcastReceived?.Invoke(cb); else InvalidPackets++;
                    break;
                case MsgId.SystemChat:
                    HandleSystemChat(r);
                    break;
                case MsgId.StorySyncData:
                    if (StorySyncMsg.TryDecode(r, out var ss)) ReceiveStory(ss); else InvalidPackets++;
                    break;
                case MsgId.BossChallengeState:
                    if (!BossChallengeState.TryDecode(r, out var challenge)) InvalidPackets++;
                    else if (IsBossChallenge && IsCurrentRound(challenge.RoundId)) BossChallengeStateReceived?.Invoke(challenge);
                    break;
                case MsgId.ReturnToLobby:
                    if (!ReturnToLobbyMsg.TryDecode(r, out var rl)) InvalidPackets++;
                    else if (rl.RoundId == RoundId && (State == SessionState.InGame || State == SessionState.Loading) &&
                        (rl.Code != RoundEndReason.ChallengeReload || IsBossChallenge))
                    {
                        if (State == SessionState.InGame || LastLoadFailure == LoadFailure.None) _game.OnRoundEnded();
                        ClearRound();
                        SetState(SessionState.Lobby);
                        if (_options.SupportsBossChallenge) SendControl(BossChallengeRound.EncodeSupport());
                        ReturnedToLobbyReceived?.Invoke(rl);
                    }
                    break;
                case MsgId.VoiceRoster:
                    if (!VoiceRoster.TryDecode(r, out var roster)) InvalidPackets++;
                    else if (State == SessionState.Lobby || State == SessionState.Loading || State == SessionState.InGame)
                        VoiceRosterReceived?.Invoke(roster);
                    break;
                default:
                    UnknownPackets++;
                    break;
            }
        }

        private void HandleSystemChat(PacketReader reader)
        {
            if (State != SessionState.Lobby && State != SessionState.Loading && State != SessionState.InGame) return;

            _systemChatTokens = Math.Min(SystemChatPerSecond, _systemChatTokens + (_clock - _lastSystemChatAt) * SystemChatPerSecond);
            _lastSystemChatAt = _clock;
            if (_systemChatTokens < 1)
            {
                SystemChatRateLimitedPackets++;
                return;
            }

            _systemChatTokens--;
            if (SystemChatMsg.TryDecode(reader, out var message)) SystemChatReceived?.Invoke(message);
            else InvalidPackets++;
        }

        private void BeginLoad(BeginLoadMsg begin)
        {
            RoundId = _lastRoundId = begin.RoundId;
            _load = begin;
            _loadStartedAt = _clock;
            LastLoadFailure = LoadFailure.None;
            IsBossChallenge = begin.Mode == BossChallengeRound.ChallengeMode;
            SetState(SessionState.Loading);
            if (!BossChallengeRound.MatchesScene(begin.Mode, begin.SceneId) ||
                (IsBossChallenge && (!_options.SupportsBossChallenge || begin.IncludesStory)))
            {
                ReportLoad(LoadFailure.InvalidScene);
                return;
            }
            try { _game.OnBeginLoad(begin); }
            catch (Exception)
            {
                ReportLoad(LoadFailure.EntryFailed);
                return;
            }
            PollLoad();
        }

        private void ReceiveStory(StorySyncMsg story)
        {
            if (IsBossChallenge || story.RoundId != RoundId || (State != SessionState.Loading && State != SessionState.InGame)) return;
            if (State == SessionState.Loading && (LastLoadFailure != LoadFailure.None || story.Scene != _load.SceneId)) return;
            if (!_storyAccepted)
            {
                if (!_game.AcceptStorySync(story)) { InvalidPackets++; return; }
                _storyAccepted = true;
                StorySyncReceived?.Invoke(story);
            }
            SendControl(SimpleExtraMessages.StorySyncAck(RoundId));
        }

        private void PollLoad()
        {
            if (_load == null || LastLoadFailure != LoadFailure.None) return;
            ClientLoadState loadState;
            try { loadState = _game.PollLoad(); }
            catch (Exception) { loadState = ClientLoadState.EntryFailed; }
            switch (loadState)
            {
                case ClientLoadState.Pending:
                    if (!_loadReportedReady && _clock - _loadStartedAt >= _options.LoadTimeoutSeconds) ReportLoad(LoadFailure.TimedOut);
                    break;
                case ClientLoadState.Ready:
                    if (_load.IncludesStory && !_storyAccepted)
                    {
                        if (_clock - _loadStartedAt >= _options.LoadTimeoutSeconds) ReportLoad(LoadFailure.TimedOut);
                    }
                    else if (!_loadReportedReady) ReportLoad(LoadFailure.None);
                    break;
                case ClientLoadState.InvalidScene:
                    ReportLoad(LoadFailure.InvalidScene);
                    break;
                case ClientLoadState.Cancelled:
                    ReportLoad(LoadFailure.Cancelled);
                    break;
                default:
                    ReportLoad(LoadFailure.EntryFailed);
                    break;
            }
        }

        private void ReportLoad(LoadFailure failure)
        {
            LastLoadFailure = failure;
            bool success = failure == LoadFailure.None;
            if (success) _loadReportedReady = true;
            else _game.OnRoundEnded();
            SendControl(new LoadCompleteMsg { RoundId = RoundId, SceneId = _load.SceneId, Ok = success, Failure = failure }.Encode());
        }

        private void HandleSnapshot(MsgId id, ref PacketReader r)
        {
            if (id != MsgId.Snapshot) { UnknownPackets++; return; }
            if (!Snapshot.TryDecode(r, out var snap)) { InvalidPackets++; return; }
            if (!IsCurrentRound(snap.RoundId)) return;
            if (_hasSnapshot && !Sequence.IsNewer(snap.Seq, _lastSnapshotSeq))
            {
                SnapshotsDroppedStale++;
                return;
            }
            _hasSnapshot = true;
            _lastSnapshotSeq = snap.Seq;
            LastSnapshotTick = snap.Tick;
            _lastSnapshotAt = _clock;
            LastProcessedInputSeq = snap.LastProcessedInputSeq;
            SnapshotsReceived++;
            _game.ApplySnapshot(snap);
        }

        private void HandleEvent(MsgId id, ref PacketReader r)
        {
            if (State != SessionState.InGame) return;
            switch (id)
            {
                case MsgId.GameEvent:
                    if (!GameEventMsg.TryDecode(r, out var ev)) { InvalidPackets++; return; }
                    if (IsCurrentRound(ev.RoundId)) _game.OnEvent(ev);
                    break;
                case MsgId.EntitySpawn:
                    if (!EntitySpawnMsg.TryDecode(r, out var spawn)) { InvalidPackets++; return; }
                    if (IsCurrentRound(spawn.RoundId)) _game.OnEntitySpawn(spawn);
                    break;
                case MsgId.EntityDespawn:
                    if (!EntityDespawnMsg.TryDecode(r, out var despawn)) { InvalidPackets++; return; }
                    if (IsCurrentRound(despawn.RoundId)) _game.OnEntityDespawn(despawn);
                    break;
                default:
                    UnknownPackets++;
                    break;
            }
        }

        private void HandleBaseline(MsgId id, ref PacketReader r)
        {
            if (State != SessionState.InGame) return;
            switch (id)
            {
                case MsgId.BaselineBegin:
                    if (!BaselineBeginMsg.TryDecode(r, out var begin)) { InvalidPackets++; return; }
                    if (!IsCurrentRound(begin.RoundId) || _reassembler.IsActive ||
                        (_latestBaselineId != 0 && !Sequence.IsNewer(begin.BaselineId, _latestBaselineId))) return;
                    _latestBaselineId = begin.BaselineId;
                    BaselineBeginsReceived++;
                    if (!_reassembler.Begin(begin)) { RecordBaselineFailure("baseline header rejected"); return; }
                    _syncRequestDeadline = float.PositiveInfinity;
                    _baselineDeadline = _clock + _options.BaselineTransferTimeoutSeconds;
                    break;
                case MsgId.BaselineChunk:
                    if (!BaselineChunkMsg.TryDecode(r, out var chunk)) { InvalidPackets++; return; }
                    if (!IsCurrentRound(chunk.RoundId)) return;
                    BaselineChunksReceived++;
                    if (!_reassembler.IsActive || chunk.BaselineId != _reassembler.CurrentBaselineId) return;
                    if (!_reassembler.AddChunk(chunk)) { RecordBaselineFailure("invalid baseline chunk size or index"); return; }
                    // 分片走可靠无序通道：End 可能先于最后一片到达，因此每次收到分片都要检查是否已收齐
                    TryFinishBaseline();
                    break;
                case MsgId.BaselineEnd:
                    if (!BaselineEndMsg.TryDecode(r, out var end)) { InvalidPackets++; return; }
                    if (!IsCurrentRound(end.RoundId)) return;
                    BaselineEndsReceived++;
                    if (!_reassembler.IsActive || end.BaselineId != _reassembler.CurrentBaselineId) return;
                    if (!_reassembler.MarkEnd(end)) { RecordBaselineFailure("baseline end does not match begin"); return; }
                    TryFinishBaseline();
                    break;
                default:
                    UnknownPackets++;
                    break;
            }
        }

        private void TryFinishBaseline()
        {
            if (!_reassembler.IsComplete) return;
            var bytes = _reassembler.TryAssemble(out var error);
            if (bytes == null)
            {
                RecordBaselineFailure(error ?? "baseline assembly failed");
                return;
            }
            try
            {
                if (!_game.ApplyBaseline(bytes)) { RecordBaselineFailure("game rejected baseline"); return; }
            }
            catch (Exception ex)
            {
                RecordBaselineFailure("baseline application failed: " + ex.Message);
                return;
            }
            LastBaselineError = string.Empty;
            BaselinesApplied++;
            _baselineNeeded = BaselineSyncFailed = false;
            _syncAttempts = 0;
            _baselineDeadline = _syncRequestDeadline = float.PositiveInfinity;
            BaselineApplied?.Invoke(bytes);
        }

        private void RecordBaselineFailure(string error)
        {
            _reassembler.Reset();
            _baselineDeadline = _syncRequestDeadline = float.PositiveInfinity;
            _baselineNeeded = true;
            LastBaselineError = error;
            if (BaselineSyncFailed || _syncAttempts < _options.StateSyncMaxAttempts) return;
            BaselineSyncFailed = true;
            BaselineRecoveryFailed?.Invoke(error);
        }

        private void TickBaselineRecovery()
        {
            if (_clock >= _baselineDeadline) RecordBaselineFailure("baseline reassembly timed out (missing chunk or end)");
            else if (_clock >= _syncRequestDeadline) RecordBaselineFailure("baseline request timed out");

            if (_clock - _lastSnapshotAt > _options.SnapshotTimeoutSeconds) _baselineNeeded = true;
            if (!_baselineNeeded || BaselineSyncFailed || _reassembler.IsActive ||
                _syncRequestDeadline != float.PositiveInfinity || _clock < _nextSyncRequestAt) return;

            _syncAttempts++;
            _syncRequestDeadline = _clock + _options.StateSyncRequestTimeoutSeconds;
            float cooldown = Math.Max(0.1f, _options.StateSyncCooldownSeconds);
            _nextSyncRequestAt = _clock + cooldown * (1 << Math.Min(3, _syncAttempts - 1));
            StateSyncRequests++;
            try { SendControl(SimpleExtraMessages.StateSyncRequest(RoundId)); }
            catch (Exception ex) { RecordBaselineFailure("baseline request send failed: " + ex.Message); }
        }

        public void Tick(float dtSeconds)
        {
            if (_disposed || dtSeconds <= 0f || !ProtocolValidation.IsFinite(dtSeconds)) return;
            _clock += dtSeconds;
            if (State == SessionState.Loading) PollLoad();
            if (State != SessionState.InGame) return;

            // Sample once per rendered frame. Drop whole missed samples while preserving the
            // fractional send interval, since Unity cannot supply input for past frames.
            double interval = 1.0 / _options.InputHz;
            _inputAccumulator += dtSeconds;
            if (_inputAccumulator >= interval)
            {
                _clientTick++;
                _inputAccumulator %= interval;
                SendInputFrame();
            }

            _pingAccumulator += dtSeconds;
            if (_pingAccumulator >= 1f)
            {
                _pingAccumulator %= 1f;
                SendPing();
            }

            TickBaselineRecovery();
        }

        private void SendInputFrame()
        {
            _inputSeq++;
            var current = _game.SampleInput(_inputSeq, _clientTick);
            current.Seq = _inputSeq;
            _history.Insert(0, current);
            if (_history.Count > ProtocolConstants.MaxInputSamples) _history.RemoveAt(_history.Count - 1);

            int count = Math.Min(_options.InputRedundancy, _history.Count);
            var samples = new InputSample[count];
            for (int i = 0; i < count; i++) samples[i] = _history[i];
            var frame = new InputFrame { RoundId = RoundId, Seq = _inputSeq, ClientTick = _clientTick, Samples = samples };
            _transport.Send(HostPeerId, PacketChannel.Input, PacketDelivery.UnreliableSequenced, frame.Encode());
            InputFramesSent++;
        }

        public void Leave()
        {
            if (State == SessionState.Closed) return;
            CloseWith(DisconnectReasonCode.LocalClosed, "left session");
            try { _transport.DisconnectPeer(HostPeerId, DisconnectReasonCode.LocalClosed); } catch { /* ignore */ }
        }

        private void CloseWith(DisconnectReasonCode reason, string message)
        {
            if (State == SessionState.Closed) return;
            if (State == SessionState.Loading && LastLoadFailure == LoadFailure.None) _game.OnRoundEnded();
            ClearRound();
            SetState(SessionState.Closed);
            _game.OnSessionEnded(reason, message ?? string.Empty);
        }

        private bool IsCurrentRound(uint roundId) => State == SessionState.InGame && RoundId == roundId;

        private void ClearRound()
        {
            RoundId = 0;
            IsBossChallenge = false;
            _load = null;
            _loadReportedReady = _storyAccepted = false;
            _history.Clear();
            _inputAccumulator = _pingAccumulator = 0;
            _inputSeq = _clientTick = _lastSnapshotSeq = 0;
            LastSnapshotTick = 0;
            LastProcessedInputSeq = 0;
            _hasSnapshot = false;
            _lastSnapshotAt = 0;
            _reassembler.Reset();
            _latestBaselineId = 0;
            _syncAttempts = 0;
            _baselineNeeded = BaselineSyncFailed = false;
            _baselineDeadline = _syncRequestDeadline = float.PositiveInfinity;
            _nextSyncRequestAt = 0;
            LastBaselineError = string.Empty;
            _combatRound = _combatConnection = _combatScene = _combatVisit = _combatSequence = 0;
            _hostCombatScene = _hostCombatVisit = _lastHurt = _lastFx = 0;
            _hasCombatClock = _pingPending = false;
        }

        private void SetState(SessionState state)
        {
            if (State == state) return;
            State = state;
            StateChanged?.Invoke(state);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (State == SessionState.Loading && LastLoadFailure == LoadFailure.None) _game.OnRoundEnded();
            ClearRound();
            _transport.PeerConnected -= OnPeerConnected;
            _transport.PeerDisconnected -= OnPeerDisconnected;
            _transport.PacketReceived -= OnPacketReceived;
        }
    }
}
