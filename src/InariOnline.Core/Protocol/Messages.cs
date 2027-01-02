using System;
using System.Collections.Generic;
using InariOnline.Core.GameBuild;
using InariOnline.Core.Rules;

namespace InariOnline.Core.Protocol
{
    public static class ProtocolConstants
    {
        public const byte Version = GameBuildCatalog.ProtocolVersion;
        public const int MinPlayers = 2;
        public const int MaxPlayers = 4;
        public const int MaxStringBytes = 64;
        public const int MaxEntityCount = 128;
        public const int MaxPlayersInSnapshot = 4;
        public const int MaxInputSamples = 8;
        public const int MaxBaselineChunkBytes = 1000;
        public const int MaxBaselineChunks = 256;
        public const int MaxBaselineBytes = MaxBaselineChunks * MaxBaselineChunkBytes;
        public const int MaxEventPayload = 512;
        public const int MaxSpawnStateBytes = 256;
        public const int MaxEntityExtraBytes = 128;
        public const int MaxSnapshotBytes = 1000;
        public static int BaselineChunkCount(int size) => Math.Max(1, (size + MaxBaselineChunkBytes - 1) / MaxBaselineChunkBytes);
    }

    public enum MsgId : byte
    {
        JoinRequest = 0x10,
        JoinAccepted = 0x11,
        JoinRejected = 0x13,
        PlayerReady = 0x14,
        LoadingState = 0x15,
        BeginLoad = 0x16,
        LoadComplete = 0x17,
        StartSession = 0x18,
        Kick = 0x19,
        SessionEnd = 0x1A,
        StateSyncRequest = 0x1B,
        InputFrame = 0x20,
        Snapshot = 0x30,
        BaselineBegin = 0x31,
        BaselineChunk = 0x32,
        BaselineEnd = 0x33,
        EntitySpawn = 0x34,
        EntityDespawn = 0x35,
        GameEvent = 0x36,
        Ping = 0x40,
        Pong = 0x41,
        GatherRequest = 0x60,
        GatherInvite = 0x61,
        GatherResponse = 0x62,
        GatherResolved = 0x63,
        GatherState = 0x64,
        BossGoRequest = 0x65,
        CutsceneSync = 0x66,
        ChatSend = 0x67,
        ChatBroadcast = 0x68,
        StorySyncData = 0x69,
        CutsceneTrigger = 0x6A,
        ReturnToLobby = 0x6B,
        PlayerPresence = 0x6C,
        AvatarState = 0x6D,
        RespawnPointActivated = 0x6E,
        CatchUpState = 0x6F,
        CatchUpRequest = 0x70,
        CatchUpTeleport = 0x71,
        RulesUpdate = 0x72,
        CombatAttack = 0x73,
        PlayerHurt = 0x74,
        HostMigrating = 0x75,
        TeamRespawn = 0x76,
        ShurikenFx = 0x77,
        VoiceRoster = 0x78,
        CombatScene = 0x79,
        CatchUpArrival = 0x7A,
        DeathState = 0x7B,
        StorySyncAck = 0x7C,
        SystemChat = 0x7D,
        GatherTeleport = 0x7E,
        GatherArrival = 0x7F,
        GatherStarted = 0x80,
        BossChallengeSupport = 0x81,
        BossChallengeState = 0x82,
        RejoinRequest = 0x50,
        RejoinAccepted = 0x51,
        RejoinRejected = 0x52
    }

    public enum PacketChannel : byte
    {
        Control = 0,
        Events = 1,
        Snapshots = 2,
        Input = 3,
        Baseline = 4,
        Avatar = 5,
        Voice = 6
    }

    public enum PacketDelivery : byte
    {
        /// <summary>不可靠、按通道去重保序、旧包丢弃（LNL Sequenced / SNS UnreliableNoDelay + 应用层序号）。</summary>
        UnreliableSequenced = 0,
        ReliableOrdered = 1,
        ReliableUnordered = 2
    }

    public enum JoinRejectReason : byte
    {
        VersionMismatch = 1,
        GameBuildMismatch = 2,
        LobbyFull = 3,
        GameInProgress = 4,
        NotReady = 5,
        RejoinExpired = 6,
        Kicked = 7,
        InternalError = 8,
        InvalidPassword = 9
    }

    public enum DisconnectReasonCode : byte
    {
        Unknown = 0,
        LocalClosed = 1,
        RemoteClosed = 2,
        Timeout = 3,
        Kicked = 4,
        SessionEnded = 5,
        TransportClosed = 6
    }

    public enum RejoinRejectReason : byte
    {
        InvalidToken = 1,
        Expired = 2,
        SceneChanged = 3,
        SessionEnded = 4
    }

    /// <summary>房间规则快照（随 JoinAccepted / StartSession 下发，保证两端一致）。</summary>
    public sealed class SessionRules
    {
        public DeathMode DeathMode = CoopRuleDefaults.DefaultDeathMode;
        public bool DeathPenaltyEnabled = true;
        public float DeathPenaltyBaseSeconds = 3f;
        public float DeathPenaltyIncrementSeconds = 2f;
        public float DeathPenaltyMaxSeconds = 30f;
        public bool CatchUpEnabled = true;
        public int CatchUpGapThreshold = 2;
        public CatchUpLimitMode CatchUpLimitMode = CatchUpLimitMode.PerHour;
        public int CatchUpPerHourLimit = 3;
        public int CatchUpPerSaveLimit = 3;
        public bool ForceTeleportEnabled = false;
        public int ForceTeleportGapThreshold = 3;
        public float ForceTeleportCountdownSeconds = 10f;
        public bool BalanceEnabled = false;
        public CoopBalanceMode BalanceMode = CoopBalanceMode.PerAdditionalPlayer;
        public CoopBonusUnit BalanceHealthUnit = CoopBonusUnit.Percent;
        public CoopBonusUnit BalancePoiseUnit = CoopBonusUnit.Percent;
        public float BalanceFixedHealth = 0f;
        public float BalanceFixedPoise = 0f;
        public float BalanceHealthPerAdditionalPlayer = 50f;
        public float BalancePoisePerAdditionalPlayer = 25f;
        public byte MaxPlayers = ProtocolConstants.MaxPlayers;
        /// <summary>全员共同剧情（只取房主设置，默认关闭）：任一人触发新剧情时所有玩家同时展示。</summary>
        public bool CoopCutsceneAllPlayers = false;

        public static SessionRules FromOptions(int maxPlayers, DeathMode deathMode, DeathPenaltyOptions penalty, CatchUpTeleportOptions catchUp, CoopBalanceOptions balance, bool coopCutsceneAllPlayers = false)
        {
            return new SessionRules
            {
                MaxPlayers = (byte)Math.Clamp(maxPlayers, ProtocolConstants.MinPlayers, ProtocolConstants.MaxPlayers),
                DeathMode = deathMode,
                DeathPenaltyEnabled = penalty.Enabled,
                DeathPenaltyBaseSeconds = penalty.BaseDelaySeconds,
                DeathPenaltyIncrementSeconds = penalty.IncrementPerDeathSeconds,
                DeathPenaltyMaxSeconds = penalty.MaxDelaySeconds,
                CatchUpEnabled = catchUp.Enabled,
                CatchUpGapThreshold = catchUp.GapThreshold,
                CatchUpLimitMode = catchUp.LimitMode,
                CatchUpPerHourLimit = catchUp.PerHourLimit,
                CatchUpPerSaveLimit = catchUp.PerSaveLimit,
                ForceTeleportEnabled = catchUp.ForceTeleportEnabled,
                ForceTeleportGapThreshold = catchUp.ForceGapThreshold,
                ForceTeleportCountdownSeconds = catchUp.ForceCountdownSeconds,
                BalanceEnabled = balance.Enabled,
                BalanceMode = balance.Mode,
                BalanceHealthUnit = balance.HealthUnit,
                BalancePoiseUnit = balance.PoiseUnit,
                BalanceFixedHealth = balance.FixedHealthBonus,
                BalanceFixedPoise = balance.FixedPoiseBonus,
                BalanceHealthPerAdditionalPlayer = balance.HealthBonusPerAdditionalPlayer,
                BalancePoisePerAdditionalPlayer = balance.PoiseBonusPerAdditionalPlayer,
                CoopCutsceneAllPlayers = coopCutsceneAllPlayers
            };
        }

        public DeathPenaltyOptions ToPenalty() => new DeathPenaltyOptions
        {
            Enabled = DeathPenaltyEnabled, BaseDelaySeconds = DeathPenaltyBaseSeconds,
            IncrementPerDeathSeconds = DeathPenaltyIncrementSeconds, MaxDelaySeconds = DeathPenaltyMaxSeconds
        };

        public CatchUpTeleportOptions ToCatchUp() => new CatchUpTeleportOptions
        {
            Enabled = CatchUpEnabled, GapThreshold = CatchUpGapThreshold, LimitMode = CatchUpLimitMode,
            PerHourLimit = CatchUpPerHourLimit, PerSaveLimit = CatchUpPerSaveLimit,
            ForceTeleportEnabled = ForceTeleportEnabled, ForceGapThreshold = ForceTeleportGapThreshold,
            ForceCountdownSeconds = ForceTeleportCountdownSeconds
        };

        public CoopBalanceOptions ToBalance() => new CoopBalanceOptions
        {
            Enabled = BalanceEnabled, Mode = BalanceMode, HealthUnit = BalanceHealthUnit, PoiseUnit = BalancePoiseUnit,
            FixedHealthBonus = BalanceFixedHealth, FixedPoiseBonus = BalanceFixedPoise,
            HealthBonusPerAdditionalPlayer = BalanceHealthPerAdditionalPlayer, PoiseBonusPerAdditionalPlayer = BalancePoisePerAdditionalPlayer
        };

        public void Write(PacketWriter w)
        {
            w.WriteByte((byte)DeathMode);
            w.WriteBool(DeathPenaltyEnabled);
            w.WriteFloat(DeathPenaltyBaseSeconds);
            w.WriteFloat(DeathPenaltyIncrementSeconds);
            w.WriteFloat(DeathPenaltyMaxSeconds);
            w.WriteBool(CatchUpEnabled);
            w.WriteByte((byte)Math.Max(0, Math.Min(255, CatchUpGapThreshold)));
            w.WriteByte((byte)CatchUpLimitMode);
            w.WriteByte((byte)Math.Max(0, Math.Min(255, CatchUpPerHourLimit)));
            w.WriteByte((byte)Math.Max(0, Math.Min(255, CatchUpPerSaveLimit)));
            w.WriteBool(ForceTeleportEnabled);
            w.WriteByte((byte)Math.Max(0, Math.Min(255, ForceTeleportGapThreshold)));
            w.WriteFloat(ForceTeleportCountdownSeconds);
            w.WriteBool(BalanceEnabled);
            w.WriteByte((byte)BalanceMode);
            w.WriteByte((byte)BalanceHealthUnit);
            w.WriteByte((byte)BalancePoiseUnit);
            w.WriteFloat(BalanceFixedHealth);
            w.WriteFloat(BalanceFixedPoise);
            w.WriteFloat(BalanceHealthPerAdditionalPlayer);
            w.WriteFloat(BalancePoisePerAdditionalPlayer);
            w.WriteByte(MaxPlayers);
            w.WriteBool(CoopCutsceneAllPlayers);
        }

        public static bool TryRead(ref PacketReader r, out SessionRules rules, byte protocolVersion = GameBuildCatalog.ProtocolVersion)
        {
            rules = null;
            if (protocolVersion != GameBuildCatalog.ProtocolVersion) return false;
            if (!r.TryReadByte(out var deathMode) || !r.TryReadBool(out var penEnabled) || !r.TryReadFloat(out var baseS) ||
                !r.TryReadFloat(out var incS) || !r.TryReadFloat(out var maxS) || !r.TryReadBool(out var cuEnabled) ||
                !r.TryReadByte(out var cuGap) || !r.TryReadByte(out var cuLimit) || !r.TryReadByte(out var perHour) ||
                !r.TryReadByte(out var perSave) || !r.TryReadBool(out var fEnabled) || !r.TryReadByte(out var fGap) ||
                !r.TryReadFloat(out var fCountdown) || !r.TryReadBool(out var balEnabled) || !r.TryReadByte(out var balMode) ||
                !r.TryReadByte(out var hUnit) || !r.TryReadByte(out var pUnit) || !r.TryReadFloat(out var fixedHp) ||
                !r.TryReadFloat(out var fixedPoise) || !r.TryReadFloat(out var hpPer) || !r.TryReadFloat(out var poisePer) ||
                !r.TryReadByte(out var maxPlayers) || !r.TryReadBool(out var coopCutscene))
            {
                return false;
            }
            var candidate = new SessionRules
            {
                DeathMode = (DeathMode)deathMode,
                DeathPenaltyEnabled = penEnabled,
                DeathPenaltyBaseSeconds = baseS,
                DeathPenaltyIncrementSeconds = incS,
                DeathPenaltyMaxSeconds = maxS,
                CatchUpEnabled = cuEnabled,
                CatchUpGapThreshold = cuGap,
                CatchUpLimitMode = (CatchUpLimitMode)cuLimit,
                CatchUpPerHourLimit = perHour,
                CatchUpPerSaveLimit = perSave,
                ForceTeleportEnabled = fEnabled,
                ForceTeleportGapThreshold = fGap,
                ForceTeleportCountdownSeconds = fCountdown,
                BalanceEnabled = balEnabled,
                BalanceMode = (CoopBalanceMode)balMode,
                BalanceHealthUnit = (CoopBonusUnit)hUnit,
                BalancePoiseUnit = (CoopBonusUnit)pUnit,
                BalanceFixedHealth = fixedHp,
                BalanceFixedPoise = fixedPoise,
                BalanceHealthPerAdditionalPlayer = hpPer,
                BalancePoisePerAdditionalPlayer = poisePer,
                MaxPlayers = maxPlayers,
                CoopCutsceneAllPlayers = coopCutscene
            };
            if (!ProtocolValidation.IsValidRules(candidate)) return false;
            rules = candidate;
            return true;
        }
    }

    public enum LoadFailure : byte
    {
        None,
        InvalidScene,
        EntryFailed,
        Cancelled,
        TimedOut
    }

    public enum RoundEndReason : byte
    {
        HostReturned,
        LoadFailed,
        LoadTimedOut,
        ChallengeReload
    }

    // ------------------------------------------------------------------ 控制消息

    public sealed class JoinRequestMsg
    {
        public byte ProtoVersion = GameBuildCatalog.ProtocolVersion;
        public string ModVersion = string.Empty;
        public uint GameBuildHash;
        public ulong ClientNonce;
        public byte PreferredSlot;
        public byte[] RejoinToken = Array.Empty<byte>();
        /// <summary>房间密码校验值（8 字节）；无密码房间为空。</summary>
        public byte[] PasswordProof = Array.Empty<byte>();

        public byte[] Encode()
        {
            var w = new PacketWriter(96);
            w.WriteByte((byte)MsgId.JoinRequest);
            w.WriteByte(ProtoVersion);
            w.WriteString(ModVersion, 32);
            w.WriteUInt(GameBuildHash);
            w.WriteULong(ClientNonce);
            w.WriteByte(PreferredSlot);
            w.WriteBytes(RejoinToken ?? Array.Empty<byte>());
            w.WriteBytes(PasswordProof ?? Array.Empty<byte>());
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out JoinRequestMsg msg)
        {
            msg = null;
            if (!r.TryReadByte(out var proto) || !r.TryReadString(32, out var mod) || !r.TryReadUInt(out var hash) ||
                !r.TryReadULong(out var nonce) || !r.TryReadByte(out var slot) || !r.TryReadBytesPrefixed(32, out var token) ||
                !r.TryReadBytesPrefixed(RoomPassword.ProofBytes, out var proof) ||
                (proof.Length != 0 && proof.Length != RoomPassword.ProofBytes) || (token.Length != 0 && token.Length != 16) ||
                slot >= ProtocolConstants.MaxPlayers)
                return false;
            if (!r.IsAtEnd) return false;
            msg = new JoinRequestMsg { ProtoVersion = proto, ModVersion = mod, GameBuildHash = hash, ClientNonce = nonce, PreferredSlot = slot, RejoinToken = token, PasswordProof = proof };
            return true;
        }
    }

    public sealed class JoinAcceptedMsg
    {
        public byte ProtoVersion = GameBuildCatalog.ProtocolVersion;
        public byte PlayerId;
        public byte Slot;
        public ushort TickRate = 60;
        public byte SnapshotHz = 20;
        public uint HostTick;
        public byte[] RejoinToken = new byte[16];
        public SessionRules Rules;

        public byte[] Encode()
        {
            var w = new PacketWriter(160);
            w.WriteByte((byte)MsgId.JoinAccepted);
            w.WriteByte(ProtoVersion);
            w.WriteByte(PlayerId);
            w.WriteByte(Slot);
            w.WriteUShort(TickRate);
            w.WriteByte(SnapshotHz);
            w.WriteUInt(HostTick);
            var t = RejoinToken ?? Array.Empty<byte>();
            if (t.Length != 16) throw new ArgumentException("RejoinToken must be 16 bytes");
            w.WriteBytesRaw(t);
            (Rules ?? new SessionRules()).Write(w);
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out JoinAcceptedMsg msg)
        {
            msg = null;
            if (!r.TryReadByte(out var version) || !r.TryReadByte(out var pid) || !r.TryReadByte(out var slot) ||
                !r.TryReadUShort(out var tickRate) || tickRate < 10 || tickRate > 120 ||
                !r.TryReadByte(out var snapshotHz) || snapshotHz == 0 || snapshotHz > tickRate ||
                !r.TryReadUInt(out var hostTick) || !r.TryReadBytes(16, out var token) ||
                !SessionRules.TryRead(ref r, out var rules, version) || pid == 0 || pid >= rules.MaxPlayers || pid != slot || !r.IsAtEnd)
                return false;
            msg = new JoinAcceptedMsg { ProtoVersion = version, PlayerId = pid, Slot = slot, TickRate = tickRate, SnapshotHz = snapshotHz, HostTick = hostTick, RejoinToken = token, Rules = rules };
            return true;
        }
    }

    public sealed class JoinRejectedMsg
    {
        public JoinRejectReason Reason;
        public string Message = string.Empty;

        public byte[] Encode()
        {
            var w = new PacketWriter(64);
            w.WriteByte((byte)MsgId.JoinRejected);
            w.WriteByte((byte)Reason);
            w.WriteString(Message, ProtocolConstants.MaxStringBytes);
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out JoinRejectedMsg msg)
        {
            msg = null;
            if (!r.TryReadByte(out var reason) || !ProtocolValidation.IsJoinRejectReason(reason) ||
                !r.TryReadString(ProtocolConstants.MaxStringBytes, out var message) || !r.IsAtEnd) return false;
            msg = new JoinRejectedMsg { Reason = (JoinRejectReason)reason, Message = message };
            return true;
        }
    }

    public sealed class PlayerReadyMsg
    {
        public bool Ready;
        public byte[] Encode() { var w = new PacketWriter(4); w.WriteByte((byte)MsgId.PlayerReady); w.WriteBool(Ready); return w.ToArray(); }
        public static bool TryDecode(PacketReader r, out PlayerReadyMsg msg)
        {
            msg = null;
            if (!r.TryReadBool(out var ready) || !r.IsAtEnd) return false;
            msg = new PlayerReadyMsg { Ready = ready };
            return true;
        }
    }

    public sealed class LoadingStateMsg
    {
        public string SceneId = string.Empty;
        public byte Progress;
        public bool Loaded;
        public byte[] Encode() { var w = new PacketWriter(48); w.WriteByte((byte)MsgId.LoadingState); w.WriteString(SceneId); w.WriteByte(Progress); w.WriteBool(Loaded); return w.ToArray(); }
        public static bool TryDecode(PacketReader r, out LoadingStateMsg msg)
        {
            msg = null;
            if (!r.TryReadString(ProtocolConstants.MaxStringBytes, out var scene) || !ProtocolValidation.IsSceneName(scene) ||
                !r.TryReadByte(out var progress) || progress > 100 || !r.TryReadBool(out var loaded) || !r.IsAtEnd) return false;
            msg = new LoadingStateMsg { SceneId = scene, Progress = progress, Loaded = loaded };
            return true;
        }
    }

    public sealed class BeginLoadMsg
    {
        public uint RoundId;
        public string SceneId = string.Empty;
        public byte Mode;
        public uint HostTick;
        public bool IncludesStory;
        public byte[] Encode()
        {
            var w = new PacketWriter(48);
            w.WriteByte((byte)MsgId.BeginLoad); w.WriteUInt(RoundId); w.WriteString(SceneId);
            w.WriteByte(Mode); w.WriteUInt(HostTick); w.WriteBool(IncludesStory);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out BeginLoadMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || round == 0 || !r.TryReadString(ProtocolConstants.MaxStringBytes, out var scene) ||
                !ProtocolValidation.IsSceneName(scene) || !r.TryReadByte(out var mode) || mode > 1 || !r.TryReadUInt(out var tick) ||
                !r.TryReadBool(out var story) || !r.IsAtEnd) return false;
            msg = new BeginLoadMsg { RoundId = round, SceneId = scene, Mode = mode, HostTick = tick, IncludesStory = story };
            return true;
        }
    }

    public sealed class LoadCompleteMsg
    {
        public uint RoundId;
        public string SceneId = string.Empty;
        public bool Ok = true;
        public LoadFailure Failure;
        public byte[] Encode()
        {
            var w = new PacketWriter(48);
            w.WriteByte((byte)MsgId.LoadComplete); w.WriteUInt(RoundId); w.WriteString(SceneId);
            w.WriteBool(Ok); w.WriteByte((byte)Failure);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out LoadCompleteMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || round == 0 || !r.TryReadString(ProtocolConstants.MaxStringBytes, out var scene) ||
                !ProtocolValidation.IsSceneName(scene) || !r.TryReadBool(out var ok) || !r.TryReadByte(out var failure) ||
                failure > (byte)LoadFailure.TimedOut || ok != (failure == (byte)LoadFailure.None) || !r.IsAtEnd) return false;
            msg = new LoadCompleteMsg { RoundId = round, SceneId = scene, Ok = ok, Failure = (LoadFailure)failure };
            return true;
        }
    }

    public sealed class StartSessionMsg
    {
        public uint StartHostTick;
        public uint RoundId;
        public uint CombatRound, CombatConnection;
        public SessionRules Rules;
        public byte[] Encode()
        {
            var w = new PacketWriter(140);
            w.WriteByte((byte)MsgId.StartSession);
            w.WriteUInt(StartHostTick);
            w.WriteUInt(RoundId);
            w.WriteUInt(CombatRound);
            w.WriteUInt(CombatConnection);
            (Rules ?? new SessionRules()).Write(w);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out StartSessionMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var tick) || !r.TryReadUInt(out var round) || round == 0 ||
                !r.TryReadUInt(out var combatRound) || combatRound == 0 || !r.TryReadUInt(out var connection) || connection == 0 ||
                !SessionRules.TryRead(ref r, out var rules) || !r.IsAtEnd) return false;
            msg = new StartSessionMsg
            {
                StartHostTick = tick, RoundId = round, CombatRound = combatRound, CombatConnection = connection, Rules = rules
            };
            return true;
        }
    }

    public sealed class KickMsg
    {
        public byte PlayerId;
        public byte Reason;
        public string Message = string.Empty;
        public byte[] Encode() { var w = new PacketWriter(48); w.WriteByte((byte)MsgId.Kick); w.WriteByte(PlayerId); w.WriteByte(Reason); w.WriteString(Message, ProtocolConstants.MaxStringBytes); return w.ToArray(); }
        public static bool TryDecode(PacketReader r, out KickMsg msg)
        {
            msg = null;
            if (!r.TryReadByte(out var pid) || !ProtocolValidation.IsPlayerId(pid) ||
                !r.TryReadByte(out var reason) || !ProtocolValidation.IsJoinRejectReason(reason) ||
                !r.TryReadString(ProtocolConstants.MaxStringBytes, out var message) || !r.IsAtEnd) return false;
            msg = new KickMsg { PlayerId = pid, Reason = reason, Message = message };
            return true;
        }
    }

    public sealed class SessionEndMsg
    {
        public byte Reason;
        public string Message = string.Empty;
        public byte[] Encode() { var w = new PacketWriter(48); w.WriteByte((byte)MsgId.SessionEnd); w.WriteByte(Reason); w.WriteString(Message, ProtocolConstants.MaxStringBytes); return w.ToArray(); }
        public static bool TryDecode(PacketReader r, out SessionEndMsg msg)
        {
            msg = null;
            if (!r.TryReadByte(out var reason) || reason > (byte)DisconnectReasonCode.TransportClosed ||
                !r.TryReadString(ProtocolConstants.MaxStringBytes, out var message) || !r.IsAtEnd) return false;
            msg = new SessionEndMsg { Reason = reason, Message = message };
            return true;
        }
    }

    public sealed class PingMsg
    {
        public uint ClientTimeMs;
        public static byte[] EncodePing(uint clientTimeMs)
        {
            var w = new PacketWriter(8); w.WriteByte((byte)MsgId.Ping); w.WriteUInt(clientTimeMs); return w.ToArray();
        }
        public static byte[] EncodePong(uint clientTimeMs, uint hostTimeMs)
        {
            var w = new PacketWriter(12); w.WriteByte((byte)MsgId.Pong); w.WriteUInt(clientTimeMs); w.WriteUInt(hostTimeMs); return w.ToArray();
        }
        public static bool TryDecodePing(PacketReader r, out uint clientTimeMs)
        {
            clientTimeMs = 0;
            return r.TryReadUInt(out clientTimeMs) && r.IsAtEnd;
        }
        public static bool TryDecodePong(PacketReader r, out uint clientTimeMs, out uint hostTimeMs)
        {
            hostTimeMs = 0;
            return r.TryReadUInt(out clientTimeMs) && r.TryReadUInt(out hostTimeMs) && r.IsAtEnd;
        }
    }

    public sealed class RejoinRequestMsg
    {
        public byte[] RejoinToken = new byte[16];
        public ushort LastSnapshotSeq;
        public byte[] Encode()
        {
            if (RejoinToken == null || RejoinToken.Length != 16) throw new ArgumentException("RejoinToken must be 16 bytes");
            var w = new PacketWriter(32); w.WriteByte((byte)MsgId.RejoinRequest); w.WriteBytesRaw(RejoinToken); w.WriteUShort(LastSnapshotSeq); return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out RejoinRequestMsg msg)
        {
            msg = null;
            if (!r.TryReadBytes(16, out var token) || !r.TryReadUShort(out var seq) || !r.IsAtEnd) return false;
            msg = new RejoinRequestMsg { RejoinToken = token, LastSnapshotSeq = seq };
            return true;
        }
    }

    // ------------------------------------------------------------------ 输入

    public struct InputSample
    {
        public ushort Seq;
        public short MoveX;   // -32767..32767
        public short MoveY;
        public ushort Buttons;
    }

    public static class InputButtons
    {
        public const ushort Jump = 1 << 0;
        public const ushort Attack = 1 << 1;
        public const ushort Throw = 1 << 2;
        public const ushort Dash = 1 << 3;
        public const ushort Slide = 1 << 4;
        public const ushort Teleport = 1 << 5;
        public const ushort Special = 1 << 6;
        public const ushort Interact = 1 << 7;
        public const ushort Skill1 = 1 << 8;
        public const ushort Skill2 = 1 << 9;
        public const ushort Stealth = 1 << 10;
        public const ushort StaminaDrain = 1 << 11;
        public const ushort DashAttack = 1 << 12;
        public const ushort All = (DashAttack << 1) - 1;
    }

    public sealed class InputFrame
    {
        public uint RoundId;
        public ushort Seq;
        public ushort ClientTick;
        public InputSample[] Samples = Array.Empty<InputSample>(); // 最新在前

        public byte[] Encode()
        {
            var samples = Samples ?? Array.Empty<InputSample>();
            if (samples.Length < 1 || samples.Length > ProtocolConstants.MaxInputSamples)
                throw new ArgumentException($"sample count must be 1..{ProtocolConstants.MaxInputSamples}");
            var w = new PacketWriter(16 + samples.Length * 8);
            w.WriteByte((byte)MsgId.InputFrame);
            w.WriteUInt(RoundId);
            w.WriteUShort(Seq);
            w.WriteUShort(ClientTick);
            w.WriteByte((byte)samples.Length);
            for (int i = 0; i < samples.Length; i++)
            {
                var s = samples[i];
                w.WriteUShort(s.Seq);
                w.WriteShort(s.MoveX);
                w.WriteShort(s.MoveY);
                w.WriteUShort(s.Buttons);
            }
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out InputFrame frame)
        {
            frame = null;
            if (!r.TryReadUInt(out var round) || !r.TryReadUShort(out var seq) || !r.TryReadUShort(out var tick) || !r.TryReadByte(out var count)) return false;
            if (count < 1 || count > ProtocolConstants.MaxInputSamples) return false;
            var samples = new InputSample[count];
            for (int i = 0; i < count; i++)
            {
                if (!r.TryReadUShort(out var sseq) || !r.TryReadShort(out var mx) || mx == short.MinValue ||
                    !r.TryReadShort(out var my) || my == short.MinValue || !r.TryReadUShort(out var buttons) || (buttons & ~InputButtons.All) != 0) return false;
                samples[i] = new InputSample { Seq = sseq, MoveX = mx, MoveY = my, Buttons = buttons };
            }
            if (!r.IsAtEnd) return false;
            frame = new InputFrame { RoundId = round, Seq = seq, ClientTick = tick, Samples = samples };
            return true;
        }
    }

    /// <summary>
    /// 客人 → 房主：客人自己角色的权威姿态/动画状态（30Hz，不可靠保序，Avatar 通道）。
    /// 每个玩家本地完整模拟自己的角色（动作手感零延迟、苦无瞬移等本地技能完整生效），
    /// 房主侧客人形象（代理克隆）与客人端房主镜像都按对方上报的权威姿态做平滑插值显示。
    /// </summary>
    public sealed class AvatarStateMsg
    {
        public const byte FlagVisible = 1;
        public const byte FlagInBossFight = 2;
        public const byte FlagDead = 4;

        public byte PlayerId;
        public ushort Seq;
        public byte Flags;       // bit0 = 在游戏中且可见（存活/在场）；bit1 = 在 BOSS 战中；0 表示在标题/加载中
        public uint SceneHash;   // 当前关卡场景名 CRC32；场景不同的双方互相隐藏对方模型
        public string SceneName = string.Empty; // 当前关卡场景名（跨场景召集传送时用于切换到对方面前加载场景）
        public float PosX;
        public float PosY;
        public float VelX;
        public float VelY;
        public byte Facing;      // 0 左 1 右
        public byte State;       // PlayerStateType
        public byte ClimbMode;   // 爬墙/天花板子状态（与 PlayerSnapshot.ClimbMode 相同编码）
        public byte Hp;
        public byte Stamina;
        public ushort ActionSeq;
        public uint RoundId;

        public uint CombatRound, CombatConnection, CombatVisit, CombatTimeMs;

        internal bool PositionClamped; // 仅接收端使用。

        public const int EncodedBytes = 52 + 2 + ProtocolConstants.MaxStringBytes; // 最大编码长度

        public byte[] Encode()
        {
            var w = new PacketWriter(EncodedBytes);
            w.WriteByte((byte)MsgId.AvatarState);
            w.WriteByte(PlayerId);
            w.WriteUShort(Seq);
            w.WriteByte(Flags);
            w.WriteUInt(SceneHash);
            w.WriteString(SceneName ?? string.Empty, ProtocolConstants.MaxStringBytes);
            w.WriteFloat(PosX);
            w.WriteFloat(PosY);
            w.WriteFloat(VelX);
            w.WriteFloat(VelY);
            w.WriteByte(Facing);
            w.WriteByte(State);
            w.WriteByte(ClimbMode);
            w.WriteByte(Hp);
            w.WriteByte(Stamina);
            w.WriteUShort(ActionSeq);
            w.WriteUInt(RoundId);
            w.WriteUInt(CombatRound); w.WriteUInt(CombatConnection); w.WriteUInt(CombatVisit); w.WriteUInt(CombatTimeMs);
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out AvatarStateMsg msg)
        {
            msg = null;
            if (!r.TryReadByte(out var pid) || !r.TryReadUShort(out var seq) || !r.TryReadByte(out var flags) ||
                !r.TryReadUInt(out var sceneHash) || !r.TryReadString(ProtocolConstants.MaxStringBytes, out var sceneName) ||
                !r.TryReadFloat(out var px) || !r.TryReadFloat(out var py) ||
                !r.TryReadFloat(out var vx) || !r.TryReadFloat(out var vy) || !r.TryReadByte(out var facing) ||
                !r.TryReadByte(out var state) || !r.TryReadByte(out var climb) || !r.TryReadByte(out var hp) ||
                !r.TryReadByte(out var stamina) || !r.TryReadUShort(out var actionSeq) || !r.TryReadUInt(out var round) ||
                !r.TryReadUInt(out var combatRound) || !r.TryReadUInt(out var connection) || !r.TryReadUInt(out var visit) ||
                !r.TryReadUInt(out var time) || !r.IsAtEnd || !ProtocolValidation.IsAvatarVisualState(flags, facing, state, climb) ||
                (sceneName.Length != 0 && !ProtocolValidation.IsSceneName(sceneName))) return false;
            msg = new AvatarStateMsg
            {
                PlayerId = pid, Seq = seq, Flags = flags, SceneHash = sceneHash, SceneName = sceneName ?? string.Empty,
                PosX = px, PosY = py, VelX = vx, VelY = vy, Facing = facing, State = state,
                ClimbMode = climb, Hp = hp, Stamina = stamina, ActionSeq = actionSeq, RoundId = round,
                CombatRound = combatRound, CombatConnection = connection, CombatVisit = visit, CombatTimeMs = time
            };
            return true;
        }
    }

    // ------------------------------------------------------------------ 快照

    public struct PlayerSnapshot
    {
        public byte PlayerId;
        public byte Flags;        // bit0 存活, bit1 受击无敌, bit2 爬墙, bit3 冲刺, bit4 蓄力…
        public float PosX;
        public float PosY;
        public float VelX;
        public float VelY;
        public byte Facing;       // 0 左 1 右
        public byte State;        // 移动状态枚举（游戏适配层映射）
        public byte ClimbMode;    // 爬墙子状态：0 无 1 上爬 2 下滑 3 墙角 4 挂墙静止 5 天花板静止 6 天花板移动 7 墙上→天花板过渡 8 天花板→墙过渡
        public ushort AnimStateHash;
        public byte AnimPhase;
        public byte Hp;
        public byte Stamina;
        public ushort ActionSeq;
    }

    public struct EntitySnapshot
    {
        public uint EntityId;
        public ushort Archetype;
        public byte Flags;
        public byte Hp;
        public float PosX;
        public float PosY;
        public float VelX;
        public float VelY;
        public byte[] Extra;      // archetype 专属字段（可为空）
    }

    public sealed class Snapshot
    {
        public uint RoundId;
        public uint Tick;
        public ushort Seq;
        public ushort BaselineTick;
        public ushort LastProcessedInputSeq; // 针对接收该快照的玩家
        public ulong HostTimeMs;
        public uint SceneHash;    // 房主当前关卡场景名 CRC32，适用于快照中可见的玩家姿态与实体
        public PlayerSnapshot[] Players = Array.Empty<PlayerSnapshot>();
        public EntitySnapshot[] Entities = Array.Empty<EntitySnapshot>();

        public const int PlayerBytes = 31;

        public static int EstimateEntityBytes(in EntitySnapshot e) => 24 + (e.Extra != null ? e.Extra.Length : 0);

        public byte[] Encode()
        {
            var players = Players ?? Array.Empty<PlayerSnapshot>();
            var entities = Entities ?? Array.Empty<EntitySnapshot>();
            if (players.Length > ProtocolConstants.MaxPlayersInSnapshot) throw new ArgumentException("too many players in snapshot");
            if (entities.Length > ProtocolConstants.MaxEntityCount) throw new ArgumentException("too many entities in snapshot");
            var w = new PacketWriter(64 + players.Length * PlayerBytes + entities.Length * 24);
            w.WriteByte((byte)MsgId.Snapshot);
            w.WriteUInt(RoundId);
            w.WriteUInt(Tick);
            w.WriteUShort(Seq);
            w.WriteUShort(BaselineTick);
            w.WriteUShort(LastProcessedInputSeq);
            w.WriteULong(HostTimeMs);
            w.WriteUInt(SceneHash);
            w.WriteByte((byte)players.Length);
            for (int i = 0; i < players.Length; i++)
            {
                var p = players[i];
                w.WriteByte(p.PlayerId);
                w.WriteByte(p.Flags);
                w.WriteFloat(p.PosX);
                w.WriteFloat(p.PosY);
                w.WriteFloat(p.VelX);
                w.WriteFloat(p.VelY);
                w.WriteByte(p.Facing);
                w.WriteByte(p.State);
                w.WriteByte(p.ClimbMode);
                w.WriteUShort(p.AnimStateHash);
                w.WriteByte(p.AnimPhase);
                w.WriteByte(p.Hp);
                w.WriteByte(p.Stamina);
                w.WriteUShort(p.ActionSeq);
            }
            w.WriteByte((byte)entities.Length);
            for (int i = 0; i < entities.Length; i++)
            {
                var e = entities[i];
                w.WriteUInt(e.EntityId);
                w.WriteUShort(e.Archetype);
                w.WriteByte(e.Flags);
                w.WriteByte(e.Hp);
                w.WriteFloat(e.PosX);
                w.WriteFloat(e.PosY);
                w.WriteFloat(e.VelX);
                w.WriteFloat(e.VelY);
                w.WriteBytes(e.Extra ?? Array.Empty<byte>());
            }
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out Snapshot snap)
        {
            snap = null;
            if (r.Remaining >= ProtocolConstants.MaxSnapshotBytes || !r.TryReadUInt(out var round) || !r.TryReadUInt(out var tick) ||
                !r.TryReadUShort(out var seq) || !r.TryReadUShort(out var baselineTick) ||
                !r.TryReadUShort(out var ack) || !r.TryReadULong(out var time) || !r.TryReadUInt(out var sceneHash) || !r.TryReadByte(out var playerCount)) return false;
            if (playerCount > ProtocolConstants.MaxPlayersInSnapshot) return false;
            var players = new PlayerSnapshot[playerCount];
            int seenPlayers = 0;
            for (int i = 0; i < playerCount; i++)
            {
                var p = new PlayerSnapshot();
                if (!r.TryReadByte(out p.PlayerId) || !r.TryReadByte(out p.Flags) || !r.TryReadFloat(out p.PosX) || !r.TryReadFloat(out p.PosY) ||
                    !r.TryReadFloat(out p.VelX) || !r.TryReadFloat(out p.VelY) || !r.TryReadByte(out p.Facing) || !r.TryReadByte(out p.State) || !r.TryReadByte(out p.ClimbMode) ||
                    !r.TryReadUShort(out p.AnimStateHash) || !r.TryReadByte(out p.AnimPhase) || !r.TryReadByte(out p.Hp) ||
                    !r.TryReadByte(out p.Stamina) || !r.TryReadUShort(out p.ActionSeq)) return false;
                if (!ProtocolValidation.IsPlayerId(p.PlayerId) || (seenPlayers & (1 << p.PlayerId)) != 0 ||
                    !ProtocolValidation.IsAvatarVisualState(p.Flags, p.Facing, p.State, p.ClimbMode) ||
                    !ProtocolValidation.IsCheckpointPosition(p.PosX, p.PosY) ||
                    !ProtocolValidation.AllFinite(p.VelX, p.VelY) || Math.Abs(p.VelX) > ProtocolValidation.MaxVelocity || Math.Abs(p.VelY) > ProtocolValidation.MaxVelocity)
                    return false;
                seenPlayers |= 1 << p.PlayerId;
                players[i] = p;
            }
            if (!r.TryReadByte(out var entityCount) || entityCount > ProtocolConstants.MaxEntityCount) return false;
            var entities = new EntitySnapshot[entityCount];
            for (int i = 0; i < entityCount; i++)
            {
                var e = new EntitySnapshot();
                if (!r.TryReadUInt(out e.EntityId) || !r.TryReadUShort(out e.Archetype) || !r.TryReadByte(out e.Flags) || !r.TryReadByte(out e.Hp) ||
                    !r.TryReadFloat(out e.PosX) || !r.TryReadFloat(out e.PosY) || !r.TryReadFloat(out e.VelX) || !r.TryReadFloat(out e.VelY) ||
                    !r.TryReadBytesPrefixed(ProtocolConstants.MaxEntityExtraBytes, out e.Extra)) return false;
                bool validExtra = BossChallengeHazard.IsArchetype(e.Archetype)
                    ? BossChallengeHazard.TryRead(in e, out _, out _, out _, out _)
                    : ProtocolValidation.IsValidEntityExtra(e.Extra);
                if (!validExtra || !ProtocolValidation.IsCheckpointPosition(e.PosX, e.PosY) ||
                    !ProtocolValidation.AllFinite(e.VelX, e.VelY) || Math.Abs(e.VelX) > ProtocolValidation.MaxVelocity || Math.Abs(e.VelY) > ProtocolValidation.MaxVelocity)
                    return false;
                entities[i] = e;
            }
            if (!r.IsAtEnd) return false;
            snap = new Snapshot { RoundId = round, Tick = tick, Seq = seq, BaselineTick = baselineTick, LastProcessedInputSeq = ack, HostTimeMs = time, SceneHash = sceneHash, Players = players, Entities = entities };
            return true;
        }
    }

    // ------------------------------------------------------------------ 基线

    public sealed class BaselineBeginMsg
    {
        public uint RoundId;
        public uint BaselineId;
        public uint HostTick;
        public uint UncompressedSize;
        public uint Crc32;
        public ushort ChunkCount;
        public bool Compressed;

        public byte[] Encode()
        {
            var w = new PacketWriter(24);
            w.WriteByte((byte)MsgId.BaselineBegin);
            w.WriteUInt(RoundId);
            w.WriteUInt(BaselineId);
            w.WriteUInt(HostTick);
            w.WriteUInt(UncompressedSize);
            w.WriteUInt(Crc32);
            w.WriteUShort(ChunkCount);
            w.WriteBool(Compressed);
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out BaselineBeginMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || !r.TryReadUInt(out var id) || !r.TryReadUInt(out var tick) || !r.TryReadUInt(out var size) || !r.TryReadUInt(out var crc) ||
                !r.TryReadUShort(out var count) || !r.TryReadBool(out var compressed) || !r.IsAtEnd) return false;
            if (id == 0 || compressed || size > ProtocolConstants.MaxBaselineBytes || count != ProtocolConstants.BaselineChunkCount((int)size)) return false;
            msg = new BaselineBeginMsg { RoundId = round, BaselineId = id, HostTick = tick, UncompressedSize = size, Crc32 = crc, ChunkCount = count };
            return true;
        }
    }

    public sealed class BaselineChunkMsg
    {
        public uint RoundId;
        public uint BaselineId;
        public ushort Index;
        public byte[] Data = Array.Empty<byte>();

        public byte[] Encode()
        {
            var w = new PacketWriter(12 + (Data != null ? Data.Length : 0));
            w.WriteByte((byte)MsgId.BaselineChunk);
            w.WriteUInt(RoundId);
            w.WriteUInt(BaselineId);
            w.WriteUShort(Index);
            w.WriteBytes(Data ?? Array.Empty<byte>());
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out BaselineChunkMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || !r.TryReadUInt(out var id) || id == 0 || !r.TryReadUShort(out var index) ||
                index >= ProtocolConstants.MaxBaselineChunks || !r.TryReadBytesPrefixed(ProtocolConstants.MaxBaselineChunkBytes, out var data) || !r.IsAtEnd) return false;
            msg = new BaselineChunkMsg { RoundId = round, BaselineId = id, Index = index, Data = data };
            return true;
        }
    }

    public sealed class BaselineEndMsg
    {
        public uint RoundId;
        public uint BaselineId;
        public uint HostTick;
        public byte[] Encode() { var w = new PacketWriter(13); w.WriteByte((byte)MsgId.BaselineEnd); w.WriteUInt(RoundId); w.WriteUInt(BaselineId); w.WriteUInt(HostTick); return w.ToArray(); }
        public static bool TryDecode(PacketReader r, out BaselineEndMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || !r.TryReadUInt(out var id) || id == 0 || !r.TryReadUInt(out var tick) || !r.IsAtEnd) return false;
            msg = new BaselineEndMsg { RoundId = round, BaselineId = id, HostTick = tick };
            return true;
        }
    }

    // ------------------------------------------------------------------ 实体事件

    public sealed class EntitySpawnMsg
    {
        public uint RoundId;
        public uint EntityId;
        public ushort Archetype;
        public string PrefabKey = string.Empty;
        public byte OwnerPlayerId;
        public string SceneId = string.Empty;
        public uint SpawnTick;
        public byte[] InitialState = Array.Empty<byte>();

        public byte[] Encode()
        {
            var w = new PacketWriter(80);
            w.WriteByte((byte)MsgId.EntitySpawn);
            w.WriteUInt(RoundId);
            w.WriteUInt(EntityId);
            w.WriteUShort(Archetype);
            w.WriteString(PrefabKey, ProtocolConstants.MaxStringBytes);
            w.WriteByte(OwnerPlayerId);
            w.WriteString(SceneId, ProtocolConstants.MaxStringBytes);
            w.WriteUInt(SpawnTick);
            w.WriteBytes(InitialState ?? Array.Empty<byte>());
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out EntitySpawnMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || !r.TryReadUInt(out var id) || id == 0 || !r.TryReadUShort(out var arch) ||
                !r.TryReadString(ProtocolConstants.MaxStringBytes, out var prefab) || !r.TryReadByte(out var owner) || !ProtocolValidation.IsPlayerId(owner) ||
                !r.TryReadString(ProtocolConstants.MaxStringBytes, out var scene) || !ProtocolValidation.IsSceneName(scene) || !r.TryReadUInt(out var tick) ||
                !r.TryReadBytesPrefixed(ProtocolConstants.MaxSpawnStateBytes, out var state) || !ProtocolValidation.IsValidEntityExtra(state) || !r.IsAtEnd) return false;
            msg = new EntitySpawnMsg { RoundId = round, EntityId = id, Archetype = arch, PrefabKey = prefab, OwnerPlayerId = owner, SceneId = scene, SpawnTick = tick, InitialState = state };
            return true;
        }
    }

    public sealed class EntityDespawnMsg
    {
        public uint RoundId;
        public uint EntityId;
        public byte Reason;
        public byte[] Encode() { var w = new PacketWriter(10); w.WriteByte((byte)MsgId.EntityDespawn); w.WriteUInt(RoundId); w.WriteUInt(EntityId); w.WriteByte(Reason); return w.ToArray(); }
        public static bool TryDecode(PacketReader r, out EntityDespawnMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || !r.TryReadUInt(out var id) || id == 0 || !r.TryReadByte(out var reason) || reason > 1 || !r.IsAtEnd) return false;
            msg = new EntityDespawnMsg { RoundId = round, EntityId = id, Reason = reason };
            return true;
        }
    }

    public sealed class GameEventMsg
    {
        public uint RoundId;
        public uint EventId;
        public ushort Type;
        public uint EntityId;
        public byte SourcePlayerId;
        public uint Tick;
        public byte[] Payload = Array.Empty<byte>();

        public byte[] Encode()
        {
            var w = new PacketWriter(24 + (Payload != null ? Payload.Length : 0));
            w.WriteByte((byte)MsgId.GameEvent);
            w.WriteUInt(RoundId);
            w.WriteUInt(EventId);
            w.WriteUShort(Type);
            w.WriteUInt(EntityId);
            w.WriteByte(SourcePlayerId);
            w.WriteUInt(Tick);
            w.WriteBytes(Payload ?? Array.Empty<byte>());
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out GameEventMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || !r.TryReadUInt(out var eid) || eid == 0 || !r.TryReadUShort(out var type) ||
                !r.TryReadUInt(out var entity) || !r.TryReadByte(out var src) || !ProtocolValidation.IsPlayerId(src) ||
                !r.TryReadUInt(out var tick) || !r.TryReadBytesPrefixed(ProtocolConstants.MaxEventPayload, out var payload) || !r.IsAtEnd) return false;
            msg = new GameEventMsg { RoundId = round, EventId = eid, Type = type, EntityId = entity, SourcePlayerId = src, Tick = tick, Payload = payload };
            return true;
        }
    }
}
