using System;
using System.Collections.Generic;
using InariOnline.Core.GameBuild;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;

namespace InariOnline.Core.Net
{
    public sealed class ClientOptions
    {
        public byte ProtocolVersion = ProtocolConstants.Version;
        public string ModVersion = GameBuildCatalog.ModVersion;
        public uint GameBuildHash;
        public ulong ClientNonce;
        public byte PreferredSlot;
        public byte ExpectedMaxPlayers;
        public byte[] PasswordProof = Array.Empty<byte>();
        public ushort InputHz = 60;
        public int InputRedundancy = 4;
        public float SnapshotTimeoutSeconds = 0.5f;
        public float StateSyncCooldownSeconds = 5f;
        public Func<uint> CombatClockMs;
    }

    /// <summary>
    /// 客人侧会话状态机（M4）：Join → Lobby → Loading（BeginLoad/LoadComplete）→ InGame（输入/快照/事件/基线）。
    /// 对端固定为 peer 0（房主）。
    /// </summary>
    public sealed class ClientSession
    {
        public const byte HostPeerId = 0;

        private readonly IPacketTransport _transport;
        private readonly IClientGame _game;
        private readonly ClientOptions _options;
        private readonly BaselineReassembler _reassembler = new BaselineReassembler();
        private readonly List<InputSample> _history = new List<InputSample>(); // 最新在前
        private float _clock;
        private float _inputAccumulator;
        private float _pingAccumulator;
        private ushort _inputSeq;
        private ushort _clientTick;
        private ushort _lastSnapshotSeq;
        private bool _hasSnapshot;
        private float _lastSnapshotAt;
        private float _lastSyncRequestAt = float.NegativeInfinity;
        private bool _syncRequestOutstanding;
        private uint _lastPingTimeMs;
        private bool _pingPending;
        private bool _disposed;
        private uint _combatRound, _combatConnection, _combatScene, _combatVisit, _combatSequence;
        private uint _hostCombatScene, _hostCombatVisit, _lastHurt, _lastFx;
        private uint _combatClockSyncedAt, _combatClockOffset;
        private bool _hasCombatClock;

        public SessionState State { get; private set; } = SessionState.Idle;
        public uint RoundId { get; private set; }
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
        public long StateSyncRequests { get; private set; }
        public long InvalidPackets { get; private set; }
        public long UnknownPackets { get; private set; }
        public long InputFramesSent { get; private set; }
        public long AvatarStatesSent { get; private set; }
        public bool InGame => State == SessionState.InGame;
        public JoinRejectReason? LastJoinRejection { get; private set; }

        public event Action<SessionState> StateChanged;
        public event Action Joined;
        public event Action<string> JoinRejected;
        public event Action<byte[]> BaselineApplied;
        public event Action<GatherInviteMsg> GatherInviteReceived;
        public event Action<GatherResolvedMsg> GatherResolvedReceived;
        public event Action<GatherStateMsg> GatherStateReceived;
        public event Action<CutsceneSyncMsg> CutsceneSyncReceived;
        public event Action<ChatBroadcastMsg> ChatBroadcastReceived;
        public event Action<StorySyncMsg> StorySyncReceived;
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
                RejoinToken = Array.Empty<byte>(),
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
            if (!ProtocolValidation.ValidateShurikenFx(fx) || !TryMakeCombatStamp(scene, out var stamp)) return;
            fx.Stamp = stamp;
            fx.Owner = LocalPlayerId;
            SendControl(fx.Encode());
        }

        private bool TryMakeCombatStamp(uint scene, out CombatStamp stamp)
        {
            stamp = default;
            if (State != SessionState.InGame || _combatRound == 0 || scene == 0 || scene != _combatScene ||
                !TryGetHostTime(out var now)) return false;
            stamp = new CombatStamp(_combatRound, _combatConnection, scene, _combatVisit, CombatPolicy.Next(ref _combatSequence), now);
            return true;
        }

        private bool TryReceiveCombat(CombatStamp stamp, int lifetimeMs, ref uint lastSequence)
        {
            if (State != SessionState.InGame || !stamp.IsFor(_combatRound, _combatConnection, _combatScene, _combatVisit) ||
                !TryGetHostTime(out var now) || !CombatPolicy.IsFresh(now, stamp.TimeMs, lifetimeMs) ||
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
                    if (!JoinAcceptedMsg.TryDecode(r, out var acc)) { InvalidPackets++; break; }
                    if (State != SessionState.Joining) break;
                    if (_options.ExpectedMaxPlayers != 0 && (acc.Rules.MaxPlayers != _options.ExpectedMaxPlayers ||
                        acc.PlayerId == 0 || acc.PlayerId >= _options.ExpectedMaxPlayers || acc.Slot != acc.PlayerId))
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
                    if (State != SessionState.Lobby) break;
                    SetState(SessionState.Loading);
                    bool ok = true;
                    try { _game.OnBeginLoad(begin); }
                    catch (Exception) { ok = false; }
                    _transport.Send(HostPeerId, PacketChannel.Control, PacketDelivery.ReliableOrdered,
                        new LoadCompleteMsg { SceneId = begin.SceneId, Ok = ok }.Encode());
                    break;
                case MsgId.StartSession:
                    if (!StartSessionMsg.TryDecode(r, out var start) || start.RoundId == 0 ||
                        start.CombatRound == 0 || start.CombatConnection == 0) { InvalidPackets++; break; }
                    // 正常流程是 Loading 后收到；迟到加入（房主已在游戏中）时在 Lobby 状态直接收到
                    if (State != SessionState.Loading && State != SessionState.Lobby) break;
                    _combatRound = start.CombatRound;
                    _combatConnection = start.CombatConnection;
                    _combatScene = _combatVisit = _combatSequence = _hostCombatScene = _hostCombatVisit = _lastHurt = _lastFx = 0;
                    _hasCombatClock = false;
                    _pingAccumulator = 0f;
                    Rules = start.Rules ?? Rules;
                    RoundId = start.RoundId;
                    _clientTick = 0;
                    _lastSnapshotAt = _clock;
                    _hasSnapshot = false;
                    _lastSnapshotSeq = 0;
                    SetState(SessionState.InGame);
                    SendPing();
                    _game.OnSessionStarted(LocalPlayerId, Rules);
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
                        if (!ProtocolValidation.ValidateShurikenFx(sfx) || sfx.Owner > 3) { InvalidPackets++; break; }
                        if (sfx.Owner != LocalPlayerId && TryReceiveCombat(sfx.Stamp, CombatPolicy.FxLifetimeMs, ref _lastFx))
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
                    if (GatherInviteMsg.TryDecode(r, out var gi)) GatherInviteReceived?.Invoke(gi); else InvalidPackets++;
                    break;
                case MsgId.GatherResolved:
                    if (GatherResolvedMsg.TryDecode(r, out var gr)) GatherResolvedReceived?.Invoke(gr); else InvalidPackets++;
                    break;
                case MsgId.GatherState:
                    if (GatherStateMsg.TryDecode(r, out var gs)) GatherStateReceived?.Invoke(gs); else InvalidPackets++;
                    break;
                case MsgId.CutsceneSync:
                    if (!CutsceneSyncMsg.TryDecode(r, out var cs)) InvalidPackets++;
                    else if (IsCurrentRound(cs.RoundId)) CutsceneSyncReceived?.Invoke(cs);
                    break;
                case MsgId.RespawnPointActivated:
                    if (!RespawnActivatedMsg.TryDecode(r, out var rp) || rp.PlayerId >= ProtocolConstants.MaxPlayers ||
                        rp.Index == 0 || !ProtocolValidation.IsCheckpointPosition(rp.X, rp.Y)) InvalidPackets++;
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
                    if (!CatchUpTeleportMsg.TryDecode(r, out var cut) || cut.ReservationId == 0 ||
                        !ProtocolValidation.IsCheckpointPosition(cut.X, cut.Y)) InvalidPackets++;
                    else if (IsCurrentRound(cut.RoundId)) CatchUpTeleportReceived?.Invoke(cut);
                    break;
                case MsgId.RulesUpdate:
                    if (RulesUpdateMsg.TryDecode(r, out var ru))
                    {
                        if (ru.Rules != null) Rules = ru.Rules;
                        RulesUpdated?.Invoke(Rules);
                    }
                    else InvalidPackets++;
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
                case MsgId.StorySyncData:
                    if (StorySyncMsg.TryDecode(r, out var ss)) StorySyncReceived?.Invoke(ss); else InvalidPackets++;
                    break;
                case MsgId.ReturnToLobby:
                    if (ReturnToLobbyMsg.TryDecode(r, out var rl))
                    {
                        if (State == SessionState.InGame || State == SessionState.Loading)
                        {
                            _syncRequestOutstanding = false;
                            _hasSnapshot = false;
                            _lastSnapshotSeq = 0;
                            SetState(SessionState.Lobby);
                        }
                        ReturnedToLobbyReceived?.Invoke(rl);
                    }
                    else InvalidPackets++;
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

        private void HandleSnapshot(MsgId id, ref PacketReader r)
        {
            if (id != MsgId.Snapshot) { UnknownPackets++; return; }
            if (!Snapshot.TryDecode(r, out var snap)) { InvalidPackets++; return; }
            if (State != SessionState.InGame) return;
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
            _syncRequestOutstanding = false;
            SnapshotsReceived++;
            _game.ApplySnapshot(snap);
        }

        private void HandleEvent(MsgId id, ref PacketReader r)
        {
            switch (id)
            {
                case MsgId.GameEvent:
                    if (!GameEventMsg.TryDecode(r, out var ev)) { InvalidPackets++; return; }
                    _game.OnEvent(ev);
                    break;
                case MsgId.EntitySpawn:
                    if (!EntitySpawnMsg.TryDecode(r, out var spawn)) { InvalidPackets++; return; }
                    _game.OnEntitySpawn(spawn);
                    break;
                case MsgId.EntityDespawn:
                    if (!EntityDespawnMsg.TryDecode(r, out var despawn)) { InvalidPackets++; return; }
                    _game.OnEntityDespawn(despawn);
                    break;
                default:
                    UnknownPackets++;
                    break;
            }
        }

        private void HandleBaseline(MsgId id, ref PacketReader r)
        {
            switch (id)
            {
                case MsgId.BaselineBegin:
                    if (!BaselineBeginMsg.TryDecode(r, out var begin)) { InvalidPackets++; return; }
                    BaselineBeginsReceived++;
                    if (!_reassembler.Begin(begin)) LastBaselineError = "begin rejected (size/count/compressed)";
                    break;
                case MsgId.BaselineChunk:
                    if (!BaselineChunkMsg.TryDecode(r, out var chunk)) { InvalidPackets++; return; }
                    BaselineChunksReceived++;
                    _reassembler.AddChunk(chunk);
                    // 分片走可靠无序通道：End 可能先于最后一片到达，因此每次收到分片都要检查是否已收齐
                    TryFinishBaseline();
                    break;
                case MsgId.BaselineEnd:
                    if (!BaselineEndMsg.TryDecode(r, out var end)) { InvalidPackets++; return; }
                    BaselineEndsReceived++;
                    if (!_reassembler.MarkEnd(end)) return;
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
                LastBaselineError = error ?? "assemble failed";
                return;
            }
            LastBaselineError = string.Empty;
            BaselinesApplied++;
            _syncRequestOutstanding = false;
            _game.ApplyBaseline(bytes);
            BaselineApplied?.Invoke(bytes);
        }

        public void Tick(float dtSeconds)
        {
            if (_disposed || dtSeconds <= 0f) return;
            _clock += dtSeconds;
            if (State != SessionState.InGame) return;

            _clientTick++;
            float interval = 1f / _options.InputHz;
            _inputAccumulator += dtSeconds;
            if (_inputAccumulator >= interval)
            {
                _inputAccumulator -= interval;
                if (_inputAccumulator > interval) _inputAccumulator = interval;
                SendInputFrame();
            }

            _pingAccumulator += dtSeconds;
            if (_pingAccumulator >= 1f)
            {
                _pingAccumulator -= 1f;
                SendPing();
            }

            if (_clock - _lastSnapshotAt > _options.SnapshotTimeoutSeconds &&
                _clock - _lastSyncRequestAt > _options.StateSyncCooldownSeconds &&
                !_syncRequestOutstanding)
            {
                _lastSyncRequestAt = _clock;
                _syncRequestOutstanding = true;
                StateSyncRequests++;
                _transport.Send(HostPeerId, PacketChannel.Control, PacketDelivery.ReliableOrdered, EmptyMessages.StateSyncRequest());
            }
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
            var frame = new InputFrame { Seq = _inputSeq, ClientTick = _clientTick, Samples = samples };
            _transport.Send(HostPeerId, PacketChannel.Input, PacketDelivery.UnreliableSequenced, frame.Encode());
            InputFramesSent++;
        }

        public void Leave()
        {
            if (State == SessionState.Closed) return;
            SetState(SessionState.Closed);
            try { _transport.DisconnectPeer(HostPeerId, DisconnectReasonCode.LocalClosed); } catch { /* ignore */ }
            _game.OnSessionEnded(DisconnectReasonCode.LocalClosed, "left session");
        }

        private void CloseWith(DisconnectReasonCode reason, string message)
        {
            if (State == SessionState.Closed) return;
            SetState(SessionState.Closed);
            _game.OnSessionEnded(reason, message ?? string.Empty);
        }

        private bool IsCurrentRound(uint roundId) => State == SessionState.InGame && RoundId == roundId;

        private void SetState(SessionState state)
        {
            if (State == state) return;
            if (state != SessionState.InGame) RoundId = 0;
            State = state;
            StateChanged?.Invoke(state);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _transport.PeerConnected -= OnPeerConnected;
            _transport.PeerDisconnected -= OnPeerDisconnected;
            _transport.PacketReceived -= OnPacketReceived;
        }
    }
}
