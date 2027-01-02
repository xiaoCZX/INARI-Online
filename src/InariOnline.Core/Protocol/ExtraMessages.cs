using System;
using System.Text;
using InariOnline.Core.Rules;
namespace InariOnline.Core.Protocol
{
    /// <summary>召集（Gather）相关的控制消息，沿用 Control 通道可靠有序。</summary>
    public sealed class GatherInviteMsg
    {
        public uint RoundId;
        public uint InviteId;
        public byte Summoner;
        public ushort RemainingMs;
        public byte[] Encode()
        {
            var w = new PacketWriter(12);
            w.WriteByte((byte)MsgId.GatherInvite); w.WriteUInt(RoundId); w.WriteUInt(InviteId); w.WriteByte(Summoner); w.WriteUShort(RemainingMs);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out GatherInviteMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || round == 0 || !r.TryReadUInt(out var id) || id == 0 || !r.TryReadByte(out var s) ||
                !ProtocolValidation.IsPlayerId(s) || !r.TryReadUShort(out var ms) || ms == 0 ||
                ms > GatherRuleEngine.GatherDurationSeconds * 1000 || !r.IsAtEnd) return false;
            msg = new GatherInviteMsg { RoundId = round, InviteId = id, Summoner = s, RemainingMs = ms };
            return true;
        }
    }

    public sealed class GatherResponseMsg
    {
        public uint RoundId;
        public uint InviteId;
        public bool Accept; // 发起人发送 false 取消该邀请。
        public byte[] Encode()
        {
            var w = new PacketWriter(10); w.WriteByte((byte)MsgId.GatherResponse); w.WriteUInt(RoundId); w.WriteUInt(InviteId); w.WriteBool(Accept); return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out GatherResponseMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || round == 0 || !r.TryReadUInt(out var id) || id == 0 || !r.TryReadBool(out var acc) || !r.IsAtEnd) return false;
            msg = new GatherResponseMsg { RoundId = round, InviteId = id, Accept = acc };
            return true;
        }
    }

    public sealed class GatherStartedMsg
    {
        public uint RoundId;
        public uint InviteId;
        public byte Recipients;

        public byte[] Encode()
        {
            var w = new PacketWriter(10);
            w.WriteByte((byte)MsgId.GatherStarted); w.WriteUInt(RoundId); w.WriteUInt(InviteId); w.WriteByte(Recipients);
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out GatherStartedMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || round == 0 || !r.TryReadUInt(out var id) || id == 0 ||
                !r.TryReadByte(out var count) || count >= ProtocolConstants.MaxPlayers || !r.IsAtEnd) return false;
            msg = new GatherStartedMsg { RoundId = round, InviteId = id, Recipients = count };
            return true;
        }
    }

    /// <summary>重生点（存档点）被激活：房主/客人本地首次触发新重生点时广播，用于重置死亡惩罚计数并唤醒模式1观战中的死亡玩家。</summary>
    public sealed class RespawnActivatedMsg
    {
        public byte PlayerId;
        public ushort Index; // 上报为 0，房主确认后分配全局序号
        public uint RoundId;
        public ushort PoseSequence;
        public float X;
        public float Y;
        public string SceneName = string.Empty;
        public string CheckpointId = string.Empty;
        public byte[] Encode()
        {
            var w = new PacketWriter(100);
            w.WriteByte((byte)MsgId.RespawnPointActivated); w.WriteByte(PlayerId); w.WriteUShort(Index);
            w.WriteFloat(X); w.WriteFloat(Y); w.WriteString(SceneName ?? string.Empty, ProtocolConstants.MaxStringBytes);
            w.WriteUInt(RoundId); w.WriteUShort(PoseSequence); w.WriteString(CheckpointId, ProtocolConstants.MaxStringBytes);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out RespawnActivatedMsg msg)
        {
            msg = null;
            if (!r.TryReadByte(out var pid) || !r.TryReadUShort(out var idx) || !r.TryReadFloat(out var x) || !r.TryReadFloat(out var y) ||
                !r.TryReadString(ProtocolConstants.MaxStringBytes, out var scene) || !r.TryReadUInt(out var round) ||
                !r.TryReadUShort(out var pose) || !r.TryReadString(ProtocolConstants.MaxStringBytes, out var checkpoint) || !r.IsAtEnd ||
                !ProtocolValidation.IsSceneName(scene) || !ProtocolValidation.IsCheckpointPosition(x, y)) return false;
            msg = new RespawnActivatedMsg { PlayerId = pid, Index = idx, X = x, Y = y, SceneName = scene, RoundId = round, PoseSequence = pose, CheckpointId = checkpoint };
            return true;
        }
    }

    /// <summary>房主→客人：该客人当前的追赶传送状态（乐观/落后重生点数、剩余次数、强制传送倒计时、是否可主动使用）。</summary>
    public sealed class CatchUpStateMsg
    {
        public uint RoundId;
        public int SelfIndex;
        public int ActiveIndex;
        public int Gap;
        public int RemainingUses; // -1 = 不限次数
        public ushort ForceRemainingMs; // 0 = 未在倒计时
        public byte Flags; // bit0=可主动追赶传送（已开启、差距达标、有次数）
        public byte[] Encode()
        {
            var w = new PacketWriter(32);
            w.WriteByte((byte)MsgId.CatchUpState); w.WriteUShort((ushort)Math.Max(0, Math.Min(65535, SelfIndex)));
            w.WriteUShort((ushort)Math.Max(0, Math.Min(65535, ActiveIndex))); w.WriteUShort((ushort)Math.Max(0, Math.Min(65535, Gap)));
            w.WriteInt(RemainingUses); w.WriteUShort(ForceRemainingMs); w.WriteByte(Flags);
            w.WriteUInt(RoundId);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out CatchUpStateMsg msg)
        {
            msg = null;
            if (!r.TryReadUShort(out var self) || !r.TryReadUShort(out var active) || !r.TryReadUShort(out var gap) ||
                !r.TryReadInt(out var remaining) || !r.TryReadUShort(out var forceMs) || !r.TryReadByte(out var flags) ||
                !r.TryReadUInt(out var round) || !r.IsAtEnd || (flags & ~3) != 0 || remaining < -1 || remaining > byte.MaxValue) return false;
            msg = new CatchUpStateMsg { SelfIndex = self, ActiveIndex = active, Gap = gap, RemainingUses = remaining, ForceRemainingMs = forceMs, Flags = flags, RoundId = round };
            return true;
        }
    }

    /// <summary>房主→客人：执行追赶传送 / 强制传送（客人端按需切换场景，加载完成后传送到最新重生点）。</summary>
    public sealed class CatchUpTeleportMsg
    {
        public uint RoundId;
        public ulong ReservationId;
        public string CheckpointId = string.Empty;
        public float X;
        public float Y;
        public byte Forced;
        public string SceneName = string.Empty;
        public byte[] Encode()
        {
            var w = new PacketWriter(100);
            w.WriteByte((byte)MsgId.CatchUpTeleport); w.WriteFloat(X); w.WriteFloat(Y); w.WriteByte(Forced);
            w.WriteString(SceneName ?? string.Empty, ProtocolConstants.MaxStringBytes);
            w.WriteUInt(RoundId); w.WriteULong(ReservationId); w.WriteString(CheckpointId, ProtocolConstants.MaxStringBytes);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out CatchUpTeleportMsg msg)
        {
            msg = null;
            if (!r.TryReadFloat(out var x) || !r.TryReadFloat(out var y) || !r.TryReadByte(out var forced) ||
                forced > 1 || !r.TryReadString(ProtocolConstants.MaxStringBytes, out var scene) || !r.TryReadUInt(out var round) ||
                !r.TryReadULong(out var reservation) || reservation == 0 || !r.TryReadString(ProtocolConstants.MaxStringBytes, out var checkpoint) || !r.IsAtEnd ||
                !ProtocolValidation.IsSceneName(scene) || !ProtocolValidation.IsCheckpointPosition(x, y)) return false;
            msg = new CatchUpTeleportMsg { X = x, Y = y, Forced = forced, SceneName = scene, RoundId = round, ReservationId = reservation, CheckpointId = checkpoint };
            return true;
        }
    }

    public static class GatherResolveReason
    {
        public const byte Accepted = 0;
        public const byte Declined = 1;
        public const byte Expired = 2;
        public const byte GoToBoss = 3;
        public const byte Failed = 4;
        public const byte FallbackSpawn = 5;
        public const byte Cancelled = 6;
        public const byte Completed = 7;
        public const byte TimedOut = 8;
        public const byte Unavailable = 9;

        public static bool EndsInvite(byte reason) => reason == Expired || reason == Cancelled || reason == Completed;
    }

    public sealed class GatherResolvedMsg
    {
        public uint RoundId;
        public uint InviteId;
        public byte Responder;
        public bool Accepted;
        public bool Teleported;
        public float X;
        public float Y;
        public byte Reason;
        public string SceneName = string.Empty; // 实际落地的场景。

        public bool ClosesPrompt(uint invite, byte localPlayer) => invite != 0 && InviteId == invite &&
            (Responder == localPlayer || GatherResolveReason.EndsInvite(Reason));

        public byte[] Encode()
        {
            var w = new PacketWriter(100);
            w.WriteByte((byte)MsgId.GatherResolved); w.WriteUInt(RoundId); w.WriteUInt(InviteId); w.WriteByte(Responder); w.WriteBool(Accepted);
            w.WriteBool(Teleported); w.WriteFloat(X); w.WriteFloat(Y); w.WriteByte(Reason);
            w.WriteString(SceneName ?? string.Empty, ProtocolConstants.MaxStringBytes);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out GatherResolvedMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || round == 0 || !r.TryReadUInt(out var id) || !r.TryReadByte(out var resp) ||
                !r.TryReadBool(out var acc) || !r.TryReadBool(out var tp) || !r.TryReadFloat(out var x) || !r.TryReadFloat(out var y) ||
                !r.TryReadByte(out var reason) || !r.TryReadString(ProtocolConstants.MaxStringBytes, out var scene) || !r.IsAtEnd ||
                !ProtocolValidation.IsGatherResolution(id, resp, reason, acc, tp) ||
                !ProtocolValidation.IsGatherLandingPosition(tp, scene, x, y)) return false;
            msg = new GatherResolvedMsg { RoundId = round, InviteId = id, Responder = resp, Accepted = acc, Teleported = tp, X = x, Y = y, Reason = reason, SceneName = scene };
            return true;
        }
    }

    /// <summary>房主发给实际执行传送的客人。</summary>
    public sealed class GatherTeleportMsg
    {
        public uint RoundId, InviteId; // InviteId 为 0 表示主动前往 BOSS 战。
        public ulong TransferId;
        public string SceneName = string.Empty;
        public float X, Y;

        public byte[] Encode()
        {
            var w = new PacketWriter(100);
            w.WriteByte((byte)MsgId.GatherTeleport); w.WriteUInt(RoundId); w.WriteULong(TransferId); w.WriteUInt(InviteId);
            w.WriteString(SceneName, ProtocolConstants.MaxStringBytes); w.WriteFloat(X); w.WriteFloat(Y);
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out GatherTeleportMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || round == 0 || !r.TryReadULong(out var transfer) || transfer == 0 ||
                !r.TryReadUInt(out var invite) || !r.TryReadString(ProtocolConstants.MaxStringBytes, out var scene) ||
                !r.TryReadFloat(out var x) || !r.TryReadFloat(out var y) || !r.IsAtEnd ||
                !ProtocolValidation.IsGatherLandingPosition(true, scene, x, y)) return false;
            msg = new GatherTeleportMsg { RoundId = round, TransferId = transfer, InviteId = invite, SceneName = scene, X = x, Y = y };
            return true;
        }
    }

    public enum GatherLanding : byte { Failed, ArrivedTarget, FallbackSpawn }

    /// <summary>客人回报实际落地结果和相应姿态序号，由房主按连接及传送编号核对。</summary>
    public sealed class GatherArrivalMsg
    {
        public uint RoundId;
        public ulong TransferId;
        public GatherLanding Landing;
        public ushort AvatarSequence;
        public string SceneName = string.Empty;
        public float X, Y;

        public byte[] Encode()
        {
            var w = new PacketWriter(100);
            w.WriteByte((byte)MsgId.GatherArrival); w.WriteUInt(RoundId); w.WriteULong(TransferId); w.WriteByte((byte)Landing);
            w.WriteUShort(AvatarSequence); w.WriteString(SceneName, ProtocolConstants.MaxStringBytes); w.WriteFloat(X); w.WriteFloat(Y);
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out GatherArrivalMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || round == 0 || !r.TryReadULong(out var transfer) || transfer == 0 ||
                !r.TryReadByte(out var landing) || !r.TryReadUShort(out var seq) ||
                !r.TryReadString(ProtocolConstants.MaxStringBytes, out var scene) || !r.TryReadFloat(out var x) || !r.TryReadFloat(out var y) || !r.IsAtEnd ||
                !ProtocolValidation.IsGatherArrival((GatherLanding)landing, seq, scene, x, y)) return false;
            msg = new GatherArrivalMsg { RoundId = round, TransferId = transfer, Landing = (GatherLanding)landing, AvatarSequence = seq, SceneName = scene, X = x, Y = y };
            return true;
        }
    }

    /// <summary>房主→单个客人：该客人当前是否处于 BOSS 战、是否有进行中的 BOSS 战、可前往的目标（255=无）。</summary>
    public sealed class GatherStateMsg
    {
        public uint RoundId;
        public bool SelfInBossFight;
        public bool BossActive;
        public byte GoTarget; // 0..3 或 255
        public byte[] Encode()
        {
            var w = new PacketWriter(8);
            w.WriteByte((byte)MsgId.GatherState); w.WriteUInt(RoundId); w.WriteBool(SelfInBossFight); w.WriteBool(BossActive); w.WriteByte(GoTarget);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out GatherStateMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || round == 0 || !r.TryReadBool(out var self) || !r.TryReadBool(out var active) ||
                !r.TryReadByte(out var target) || (target != byte.MaxValue && !ProtocolValidation.IsPlayerId(target)) || !r.IsAtEnd) return false;
            msg = new GatherStateMsg { RoundId = round, SelfInBossFight = self, BossActive = active, GoTarget = target };
            return true;
        }
    }

    /// <summary>房主→所有客人：房间规则实时更新（平衡/死亡模式/惩罚/追赶/全员共同剧情）。</summary>
    public sealed class RulesUpdateMsg
    {
        public uint RoundId;
        public SessionRules Rules;
        public byte[] Encode()
        {
            var w = new PacketWriter(128);
            w.WriteByte((byte)MsgId.RulesUpdate);
            w.WriteUInt(RoundId);
            (Rules ?? new SessionRules()).Write(w);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out RulesUpdateMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || !SessionRules.TryRead(ref r, out var rules) || !r.IsAtEnd) return false;
            msg = new RulesUpdateMsg { RoundId = round, Rules = rules };
            return true;
        }
    }

    /// <summary>客人→房主：客人本地主角发起攻击（位置/朝向/伤害），由房主在权威世界对附近敌人结算伤害。</summary>
    /// <summary>
    /// 客人→房主：客人本地主角的攻击命中框快照。
    /// Shape: 0=按状态估算范围（投掷等兜底），1=BoxOverlap（P1..P5=offsetX,offsetY,sizeX,sizeY,angle），
    /// 2=CircleOverlap（P1..P3=offsetX,offsetY,radius），3=Raycast（P1..P5=offsetX,offsetY,dirX,dirY,distance），
    /// 4=BoxCast（P1..P8=offsetX,offsetY,sizeX,sizeY,angle,dirX,dirY,distance），5=苦无传送（P1..P4=落点和苦无命中点）。
    /// Facing 为 1/0 表示右/左，房主端按 facing 镜像 offset.x 与 dir.x（与游戏 HitInstance 判定一致）。
    /// </summary>
    public sealed class CombatAttackMsg
    {
        public const byte KunaiTeleportShape = 5;
        public CombatStamp Stamp;
        public uint Frame, HostVisit;
        public byte Shape;
        public float X, Y, Damage;
        public byte Facing, AttackType;
        public float P1, P2, P3, P4, P5, P6, P7, P8;
        public byte[] Encode()
        {
            var w = new PacketWriter(80);
            w.WriteByte((byte)MsgId.CombatAttack);
            Stamp.Write(w); w.WriteUInt(Frame); w.WriteUInt(HostVisit);
            w.WriteByte(Shape); w.WriteFloat(X); w.WriteFloat(Y); w.WriteFloat(Damage);
            w.WriteByte(Facing); w.WriteByte(AttackType);
            w.WriteFloat(P1); w.WriteFloat(P2); w.WriteFloat(P3); w.WriteFloat(P4);
            w.WriteFloat(P5); w.WriteFloat(P6); w.WriteFloat(P7); w.WriteFloat(P8);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out CombatAttackMsg m)
        {
            m = null;
            if (!CombatStamp.TryRead(ref r, out var stamp) || !r.TryReadUInt(out var frame) || !r.TryReadUInt(out var hostVisit) ||
                !r.TryReadByte(out var shape) || shape > KunaiTeleportShape || !r.TryReadFloat(out var x) || !r.TryReadFloat(out var y) ||
                !r.TryReadFloat(out var dmg) || !r.TryReadByte(out var facing) || facing > 1 || !r.TryReadByte(out var at) || !CombatPolicy.IsGuestAttackType(at) ||
                !r.TryReadFloat(out var p1) || !r.TryReadFloat(out var p2) || !r.TryReadFloat(out var p3) || !r.TryReadFloat(out var p4) ||
                !r.TryReadFloat(out var p5) || !r.TryReadFloat(out var p6) || !r.TryReadFloat(out var p7) || !r.TryReadFloat(out var p8) ||
                !r.IsAtEnd) return false;
            m = new CombatAttackMsg
            {
                Stamp = stamp, Frame = frame, HostVisit = hostVisit, Shape = shape, X = x, Y = y, Damage = dmg, Facing = facing, AttackType = at,
                P1 = p1, P2 = p2, P3 = p3, P4 = p4, P5 = p5, P6 = p6, P7 = p7, P8 = p8
            };
            return true;
        }
    }

    /// <summary>房主→单个客人：房主权威世界中的怪物/BOSS 攻击命中该客人，客人本地对主角施加受击/扣血/击退/死亡。</summary>
    public sealed class PlayerHurtMsg
    {
        public CombatStamp Stamp;
        public uint HostVisit;
        public byte Target;
        public float Damage, KnockbackPower, KnockbackDuration, DirectionX, SourceX, SourceY;
        public byte AttackType;
        public byte[] Encode()
        {
            var w = new PacketWriter(56);
            w.WriteByte((byte)MsgId.PlayerHurt);
            Stamp.Write(w); w.WriteUInt(HostVisit); w.WriteByte(Target);
            w.WriteFloat(Damage); w.WriteFloat(KnockbackPower); w.WriteFloat(KnockbackDuration);
            w.WriteFloat(DirectionX); w.WriteFloat(SourceX); w.WriteFloat(SourceY); w.WriteByte(AttackType);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out PlayerHurtMsg m)
        {
            m = null;
            if (!CombatStamp.TryRead(ref r, out var stamp) || !r.TryReadUInt(out var hostVisit) || !r.TryReadByte(out var target) || target == 0 ||
                !ProtocolValidation.IsPlayerId(target) ||
                !r.TryReadFloat(out var dmg) || !r.TryReadFloat(out var kp) || !r.TryReadFloat(out var kd) ||
                !r.TryReadFloat(out var dir) || !r.TryReadFloat(out var sx) || !r.TryReadFloat(out var sy) ||
                !r.TryReadByte(out var at) || at > 17 || !r.IsAtEnd) return false;
            m = new PlayerHurtMsg { Stamp = stamp, HostVisit = hostVisit, Target = target, Damage = dmg, KnockbackPower = kp, KnockbackDuration = kd, DirectionX = dir, SourceX = sx, SourceY = sy, AttackType = at };
            return true;
        }
    }

    /// <summary>房主→所有客人：房主离开房间且仍有 2 位及以上客人时，顺延新房主（NextHostSteamId 为新房主 SteamID；0 表示不迁移、房间关闭）。</summary>
    public sealed class HostMigratingMsg
    {
        public ulong NextHostSteamId;
        public string Reason = string.Empty;
        public byte[] Encode()
        {
            var w = new PacketWriter(64);
            w.WriteByte((byte)MsgId.HostMigrating); w.WriteULong(NextHostSteamId); w.WriteString(Reason ?? string.Empty, ProtocolConstants.MaxStringBytes);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out HostMigratingMsg msg)
        {
            msg = null;
            if (!r.TryReadULong(out var next) || !r.TryReadString(ProtocolConstants.MaxStringBytes, out var reason) || !r.IsAtEnd) return false;
            msg = new HostMigratingMsg { NextHostSteamId = next, Reason = reason ?? string.Empty };
            return true;
        }
    }

    /// <summary>苦无纯视觉事件。VisualId 按投掷者区分，EntityId 使用房主快照编号。</summary>
    public sealed class ShurikenFxMsg
    {
        public const byte Throw = 0, Dash = 1, Stick = 2, Remove = 3;

        public CombatStamp Stamp;
        public byte Owner, Kind;
        public float X, Y, Angle, Speed, Range, EndX, EndY;
        public ulong VisualId;
        public uint EntityId;
        public float Z, AnchorX, AnchorY, AnchorAngle;

        public byte[] Encode()
        {
            var w = new PacketWriter(83);
            w.WriteByte((byte)MsgId.ShurikenFx); w.WriteByte(Owner); w.WriteByte(Kind);
            Stamp.Write(w);
            w.WriteFloat(X); w.WriteFloat(Y); w.WriteFloat(Angle); w.WriteFloat(Speed); w.WriteFloat(Range); w.WriteFloat(EndX); w.WriteFloat(EndY);
            w.WriteULong(VisualId); w.WriteUInt(EntityId);
            w.WriteFloat(Z); w.WriteFloat(AnchorX); w.WriteFloat(AnchorY); w.WriteFloat(AnchorAngle);
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out ShurikenFxMsg m)
        {
            m = null;
            if (!r.TryReadByte(out var owner) || !ProtocolValidation.IsPlayerId(owner) || !r.TryReadByte(out var kind) || kind > Remove ||
                !CombatStamp.TryRead(ref r, out var stamp) ||
                !r.TryReadFloat(out var x) || !r.TryReadFloat(out var y) ||
                !r.TryReadFloat(out var angle) || !r.TryReadFloat(out var speed) || !r.TryReadFloat(out var range) ||
                !r.TryReadFloat(out var ex) || !r.TryReadFloat(out var ey) ||
                !r.TryReadULong(out var id) || !r.TryReadUInt(out var entityId) ||
                !r.TryReadFloat(out var z) || !r.TryReadFloat(out var ax) || !r.TryReadFloat(out var ay) ||
                !r.TryReadFloat(out var aa) || !r.IsAtEnd) return false;
            m = new ShurikenFxMsg
            {
                Stamp = stamp, Owner = owner, Kind = kind, X = x, Y = y, Angle = angle, Speed = speed, Range = range,
                EndX = ex, EndY = ey, VisualId = id, EntityId = entityId, Z = z, AnchorX = ax, AnchorY = ay, AnchorAngle = aa
            };
            return true;
        }
    }

    public static class SimpleExtraMessages
    {
        public static byte[] GatherRequest(uint roundId) => EncodeRound(MsgId.GatherRequest, roundId);
        public static byte[] BossGoRequest(uint roundId) => EncodeRound(MsgId.BossGoRequest, roundId);
        public static byte[] CatchUpRequest(uint roundId) => EncodeRound(MsgId.CatchUpRequest, roundId);
        public static byte[] StateSyncRequest(uint roundId) => EncodeRound(MsgId.StateSyncRequest, roundId);
        public static byte[] StorySyncAck(uint roundId) => EncodeRound(MsgId.StorySyncAck, roundId);

        private static byte[] EncodeRound(MsgId id, uint roundId)
        {
            var w = new PacketWriter(5);
            w.WriteByte((byte)id);
            w.WriteUInt(roundId);
            return w.ToArray();
        }

        public static bool TryDecodeRound(PacketReader r, out uint roundId) => r.TryReadUInt(out roundId) && roundId != 0 && r.IsAtEnd;
    }

    /// <summary>模式 1 的全灭通知绑定本轮、同一次全灭及接收者的死亡编号。</summary>
    public sealed class TeamRespawnMsg
    {
        public uint RoundId;
        public uint Generation;
        public uint DeathId;

        public byte[] Encode()
        {
            var w = new PacketWriter(13);
            w.WriteByte((byte)MsgId.TeamRespawn);
            w.WriteUInt(RoundId); w.WriteUInt(Generation); w.WriteUInt(DeathId);
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out TeamRespawnMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || !r.TryReadUInt(out var generation) || generation == 0 || !r.TryReadUInt(out var death) || !r.IsAtEnd) return false;
            msg = new TeamRespawnMsg { RoundId = round, Generation = generation, DeathId = death };
            return true;
        }
    }

    /// <summary>客人可靠上报死亡动画状态与原版死亡回调是否就绪。</summary>
    public sealed class DeathStateMsg
    {
        public uint RoundId;
        public uint DeathId;
        public TeamPlayerObservation State;

        public byte[] Encode()
        {
            var w = new PacketWriter(10);
            w.WriteByte((byte)MsgId.DeathState);
            w.WriteUInt(RoundId); w.WriteUInt(DeathId); w.WriteByte((byte)State);
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out DeathStateMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || !r.TryReadUInt(out var death) || !r.TryReadByte(out var state) || !r.IsAtEnd ||
                state < (byte)TeamPlayerObservation.Alive || state > (byte)TeamPlayerObservation.PenaltyWaiting ||
                (state >= (byte)TeamPlayerObservation.WaitingRespawn && death == 0)) return false;
            msg = new DeathStateMsg { RoundId = round, DeathId = death, State = (TeamPlayerObservation)state };
            return true;
        }
    }

    public sealed class CatchUpArrivalMsg
    {
        public uint RoundId;
        public ulong ReservationId;
        public bool Landed;
        public ushort AvatarSequence;

        public byte[] Encode()
        {
            var w = new PacketWriter(16);
            w.WriteByte((byte)MsgId.CatchUpArrival);
            w.WriteUInt(RoundId); w.WriteULong(ReservationId); w.WriteBool(Landed); w.WriteUShort(AvatarSequence);
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out CatchUpArrivalMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || !r.TryReadULong(out var reservation) || reservation == 0 ||
                !r.TryReadBool(out var landed) || !r.TryReadUShort(out var seq) || (!landed && seq != 0) || !r.IsAtEnd) return false;
            msg = new CatchUpArrivalMsg { RoundId = round, ReservationId = reservation, Landed = landed, AvatarSequence = seq };
            return true;
        }
    }

    public sealed class CutsceneSyncMsg
    {
        public const byte Play = 0;
        public const byte Waiting = 1;
        public const byte Ready = 2;
        public const byte Release = 3;
        public const byte TriggerTimedOut = 4;
        public const int MaxKeyBytes = 256;
        public byte Action;
        public uint RoundId;
        public uint SyncId;
        public string Key = string.Empty;
        public byte TriggeredCount;
        public byte ExpectedCount;
        public ushort RemainingMs;

        private bool HasProgress => Action == Waiting || Action == Ready;

        private bool IsValid() => SyncId != 0 && Action <= TriggerTimedOut &&
            ProtocolValidation.IsCutsceneKey(Key) && (!HasProgress ||
                (TriggeredCount > 0 && TriggeredCount <= ExpectedCount && ExpectedCount <= ProtocolConstants.MaxPlayers &&
                (Action != Ready || TriggeredCount == ExpectedCount) && RemainingMs > 0 &&
                RemainingMs <= 1000 * (Action == Waiting ? CutscenePlaybackQueue<object>.TriggerTimeout : CutscenePlaybackQueue<object>.PlaybackTimeout)));

        public byte[] Encode()
        {
            if (!IsValid()) throw new ArgumentException("invalid cutscene sync");
            var w = new PacketWriter(64);
            w.WriteByte((byte)MsgId.CutsceneSync); w.WriteByte(Action); w.WriteUInt(RoundId); w.WriteUInt(SyncId); w.WriteString(Key, MaxKeyBytes);
            if (HasProgress)
            {
                w.WriteByte(TriggeredCount); w.WriteByte(ExpectedCount); w.WriteUShort(RemainingMs);
            }
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out CutsceneSyncMsg msg)
        {
            msg = null;
            if (!r.TryReadByte(out var action) || !r.TryReadUInt(out var round) || !r.TryReadUInt(out var sync) ||
                !r.TryReadString(MaxKeyBytes, out var key)) return false;
            var candidate = new CutsceneSyncMsg { Action = action, RoundId = round, SyncId = sync, Key = key };
            if (candidate.HasProgress && (!r.TryReadByte(out candidate.TriggeredCount) ||
                !r.TryReadByte(out candidate.ExpectedCount) || !r.TryReadUShort(out candidate.RemainingMs))) return false;
            if (!r.IsAtEnd || !candidate.IsValid()) return false;
            msg = candidate;
            return true;
        }
    }
}

namespace InariOnline.Core.Protocol
{
    public static class ChatLimits
    {
        public const int MaxTextBytes = 180;
    }

    /// <summary>客人→房主：发送一条留言。</summary>
    public sealed class ChatSendMsg
    {
        public string Text = string.Empty;
        public byte[] Encode()
        {
            var w = new PacketWriter(200); w.WriteByte((byte)MsgId.ChatSend); w.WriteString(Text, ChatLimits.MaxTextBytes); return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out ChatSendMsg msg)
        {
            msg = null;
            if (!r.TryReadString(ChatLimits.MaxTextBytes, out var text) || !r.IsAtEnd) return false;
            msg = new ChatSendMsg { Text = text };
            return true;
        }
    }

    /// <summary>房主→所有客人：广播留言（sender=255 为系统消息）。</summary>
    public sealed class ChatBroadcastMsg
    {
        public byte Sender;
        public string Text = string.Empty;
        public byte[] Encode()
        {
            if (!ProtocolValidation.IsPlayerId(Sender)) throw new ArgumentOutOfRangeException(nameof(Sender));
            var w = new PacketWriter(200); w.WriteByte((byte)MsgId.ChatBroadcast); w.WriteByte(Sender); w.WriteString(Text, ChatLimits.MaxTextBytes); return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out ChatBroadcastMsg msg)
        {
            msg = null;
            if (!r.TryReadByte(out var sender) || !ProtocolValidation.IsPlayerId(sender) ||
                !r.TryReadString(ChatLimits.MaxTextBytes, out var text) || !r.IsAtEnd) return false;
            msg = new ChatBroadcastMsg { Sender = sender, Text = text };
            return true;
        }
    }
}

namespace InariOnline.Core.Protocol
{
    /// <summary>
    /// 房主→客人（仅在客人加入房间/开局时发送一次）：剧情同步 + 游戏功能（解锁）同步数据。
    /// 包含房主当前场景、重生点坐标、已播放时间线记录（*_IsPlayed），以及 OutGameData 中的能力解锁状态：
    /// 已解锁技能（PlayerSkills，含投掷苦无/特殊苦无等）、已装备技能、已解锁商店物品、已收集道具/隐藏要素、
    /// 已看教程步骤、已解锁重生点、已进入区域与难度。
    /// 客人“剧情与房主同步”开启时把这些写入本地存档，从而跳过房主已过的剧情并拥有与房主相同的能力。
    /// </summary>
    public sealed class StorySyncMsg
    {
        public const int MaxPacketBytes = 64 * 1024;
        public const int MaxPlayedKeys = 4096;
        public const int MaxKeyBytes = 160;
        public const int MaxSetItems = 2048;
        public const int MaxEquippedSkills = 32;
        public const byte MaxSkill = 11;
        public const byte MaxDifficulty = 2;
        public uint RoundId;
        public float SpawnX, SpawnY, SpawnZ;
        public string Scene = string.Empty;
        public string[] PlayedKeys = new string[0];
        /// <summary>bit i = PlayerSkillType(i) 已解锁。</summary>
        public ushort SkillMask;
        public byte[] EquippedSkills = new byte[0];
        public byte Difficulty = 1;
        public string[] UnlockedShopItems = new string[0];
        public string[] CollectedItems = new string[0];
        public string[] CollectedHidden = new string[0];
        public string[] SeenTutorialSteps = new string[0];
        public string[] UnlockedHubs = new string[0];
        public string[] EnteredZones = new string[0];

        private static void WriteKeys(PacketWriter w, string[] keys)
        {
            keys = keys ?? Array.Empty<string>();
            w.WriteUShort((ushort)keys.Length);
            foreach (string key in keys) w.WriteString(key, MaxKeyBytes);
        }

        private static bool TryReadKeys(ref PacketReader r, int maxCount, out string[] keys)
        {
            keys = null;
            if (!r.TryReadUShort(out var count) || count > maxCount || count > r.Remaining / 3) return false;
            keys = new string[count];
            for (int i = 0; i < count; i++)
            {
                if (!r.TryReadString(MaxKeyBytes, out var k)) return false;
                keys[i] = k;
            }
            return true;
        }

        public byte[] Encode()
        {
            if (!TryGetEncodedSize(out int size, out string error)) throw new InvalidOperationException(error);
            var equip = EquippedSkills ?? Array.Empty<byte>();
            var w = new PacketWriter(size);
            w.WriteByte((byte)MsgId.StorySyncData);
            w.WriteUInt(RoundId);
            w.WriteFloat(SpawnX); w.WriteFloat(SpawnY); w.WriteFloat(SpawnZ);
            w.WriteString(Scene, ProtocolConstants.MaxStringBytes);
            WriteKeys(w, PlayedKeys);
            w.WriteUShort(SkillMask);
            w.WriteByte((byte)equip.Length);
            w.WriteBytesRaw(equip);
            w.WriteByte(Difficulty);
            WriteKeys(w, UnlockedShopItems);
            WriteKeys(w, CollectedItems);
            WriteKeys(w, CollectedHidden);
            WriteKeys(w, SeenTutorialSteps);
            WriteKeys(w, UnlockedHubs);
            WriteKeys(w, EnteredZones);
            return w.ToArray();
        }

        public bool TryGetEncodedSize(out int size, out string error)
        {
            size = 0;
            error = "invalid story scene, spawn, difficulty, or skills";
            if (RoundId == 0 || !ProtocolValidation.IsSceneName(Scene) ||
                !ProtocolValidation.IsCheckpointPosition(SpawnX, SpawnY) || !ProtocolValidation.IsCheckpointPosition(SpawnZ, 0f) ||
                Difficulty > MaxDifficulty || (SkillMask >> (MaxSkill + 1)) != 0) return false;
            var equip = EquippedSkills ?? Array.Empty<byte>();
            if (equip.Length > MaxEquippedSkills || Array.Exists(equip, skill => skill > MaxSkill)) return false;

            // Header, scene length, seven collection lengths, skill mask, equip count, and difficulty.
            size = 37 + Scene.Length + equip.Length;
            error = "story identifier or collection exceeds its limit";
            if (!CountKeys(PlayedKeys, MaxPlayedKeys, ref size, played: true) ||
                !CountKeys(UnlockedShopItems, MaxSetItems, ref size) || !CountKeys(CollectedItems, MaxSetItems, ref size) ||
                !CountKeys(CollectedHidden, MaxSetItems, ref size) || !CountKeys(SeenTutorialSteps, MaxSetItems, ref size) ||
                !CountKeys(UnlockedHubs, MaxSetItems, ref size) || !CountKeys(EnteredZones, MaxSetItems, ref size)) return false;
            error = size > MaxPacketBytes ? $"story packet exceeds {MaxPacketBytes} bytes" : null;
            return error == null;
        }

        private static bool CountKeys(string[] keys, int maxCount, ref int size, bool played = false)
        {
            if (keys == null) return true;
            if (keys.Length > maxCount) return false;
            foreach (string key in keys)
            {
                if (string.IsNullOrEmpty(key) || key.Length > MaxKeyBytes ||
                    (played && !key.EndsWith("_IsPlayed", StringComparison.Ordinal))) return false;
                foreach (char c in key) if (char.IsControl(c)) return false;
                int bytes;
                try { bytes = PacketText.Utf8.GetByteCount(key); }
                catch (EncoderFallbackException) { return false; }
                if (bytes > MaxKeyBytes) return false;
                size += sizeof(ushort) + bytes;
            }
            return true;
        }

        public static bool TryDecode(PacketReader r, out StorySyncMsg msg)
        {
            msg = null;
            if (r.Remaining >= MaxPacketBytes || !r.TryReadUInt(out var round) ||
                !r.TryReadFloat(out var sx) || !r.TryReadFloat(out var sy) || !r.TryReadFloat(out var sz) ||
                !r.TryReadString(ProtocolConstants.MaxStringBytes, out var scene) || !TryReadKeys(ref r, MaxPlayedKeys, out var keys) ||
                !r.TryReadUShort(out var skillMask) || !r.TryReadByte(out var equipCount) || equipCount > MaxEquippedSkills ||
                !r.TryReadBytes(equipCount, out var equip)) return false;
            if (!r.TryReadByte(out var difficulty) ||
                !TryReadKeys(ref r, MaxSetItems, out var shop) || !TryReadKeys(ref r, MaxSetItems, out var collected) ||
                !TryReadKeys(ref r, MaxSetItems, out var hidden) || !TryReadKeys(ref r, MaxSetItems, out var tutorial) ||
                !TryReadKeys(ref r, MaxSetItems, out var hubs) || !TryReadKeys(ref r, MaxSetItems, out var zones) || !r.IsAtEnd) return false;
            var candidate = new StorySyncMsg
            {
                RoundId = round, SpawnX = sx, SpawnY = sy, SpawnZ = sz, Scene = scene, PlayedKeys = keys,
                SkillMask = skillMask, EquippedSkills = equip, Difficulty = difficulty,
                UnlockedShopItems = shop, CollectedItems = collected, CollectedHidden = hidden,
                SeenTutorialSteps = tutorial, UnlockedHubs = hubs, EnteredZones = zones
            };
            if (!candidate.TryGetEncodedSize(out _, out _)) return false;
            msg = candidate;
            return true;
        }
    }
}

namespace InariOnline.Core.Protocol
{
    /// <summary>客人→房主：本地触发了一段剧情（全员共同剧情开启时，由房主裁决并广播给所有人同时播放）。</summary>
    public sealed class CutsceneTriggerMsg
    {
        public uint RoundId;
        public uint SyncId;
        public bool PlaybackConfirmed;
        public string Key = string.Empty;
        public byte[] Encode()
        {
            if (RoundId == 0 || (PlaybackConfirmed != (SyncId != 0)) || !ProtocolValidation.IsCutsceneKey(Key))
                throw new ArgumentException("invalid cutscene trigger");
            var w = new PacketWriter(80);
            w.WriteByte((byte)MsgId.CutsceneTrigger); w.WriteUInt(RoundId); w.WriteUInt(SyncId); w.WriteBool(PlaybackConfirmed);
            w.WriteString(Key, CutsceneSyncMsg.MaxKeyBytes);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out CutsceneTriggerMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || round == 0 || !r.TryReadUInt(out var sync) || !r.TryReadBool(out var confirmed) || confirmed != (sync != 0) ||
                !r.TryReadString(CutsceneSyncMsg.MaxKeyBytes, out var key) || !ProtocolValidation.IsCutsceneKey(key) || !r.IsAtEnd) return false;
            msg = new CutsceneTriggerMsg { RoundId = round, SyncId = sync, PlaybackConfirmed = confirmed, Key = key };
            return true;
        }
    }
}

namespace InariOnline.Core.Protocol
{
    /// <summary>房主→客人：本轮游戏结束（房主退出存档回到标题），请客人退出存档回到标题但保持在房间里，等房主再次开始。</summary>
    public sealed class ReturnToLobbyMsg
    {
        public uint RoundId;
        public RoundEndReason Code;
        public string Reason = string.Empty;
        public byte[] Encode()
        {
            var w = new PacketWriter(64);
            w.WriteByte((byte)MsgId.ReturnToLobby); w.WriteUInt(RoundId); w.WriteByte((byte)Code);
            w.WriteString(Reason ?? string.Empty, ProtocolConstants.MaxStringBytes); return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out ReturnToLobbyMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || round == 0 || !r.TryReadByte(out var code) || code > (byte)RoundEndReason.ChallengeReload ||
                !r.TryReadString(ProtocolConstants.MaxStringBytes, out var reason) || !r.IsAtEnd) return false;
            msg = new ReturnToLobbyMsg { RoundId = round, Code = (RoundEndReason)code, Reason = reason };
            return true;
        }
    }
}

namespace InariOnline.Core.Protocol
{
    /// <summary>客人→房主：InGame 用于代理显示，InSave 在切场景、过场及暂停期间仍表示参与本轮。</summary>
    public sealed class PlayerPresenceMsg
    {
        public uint RoundId;
        public bool InGame;
        public bool InSave;
        public byte[] Encode()
        {
            var w = new PacketWriter(7);
            w.WriteByte((byte)MsgId.PlayerPresence); w.WriteUInt(RoundId); w.WriteBool(InGame); w.WriteBool(InSave);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out PlayerPresenceMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || !r.TryReadBool(out var inGame) || !r.TryReadBool(out var inSave) ||
                (inGame && !inSave) || !r.IsAtEnd) return false;
            msg = new PlayerPresenceMsg { RoundId = round, InGame = inGame, InSave = inSave };
            return true;
        }
    }
}
