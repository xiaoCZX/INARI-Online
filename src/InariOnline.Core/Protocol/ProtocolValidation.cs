using System;
using System.Buffers.Binary;
using InariOnline.Core.Rules;

namespace InariOnline.Core.Protocol
{
    /// <summary>网络输入有限性校验与钳制：拒绝 NaN/Infinity 与超大坐标，防止恶意/异常包污染游戏世界。</summary>
    public static class ProtocolValidation
    {
        public const float MaxCoord = 100000f;
        public const float MaxVelocity = 10000f;
        public const float MaxDamage = 1000000f;
        public const float MaxEntityHealth = 1000000f;

        public static bool IsPlayerId(byte id) => id < ProtocolConstants.MaxPlayers;

        internal static bool IsGatherLandingPosition(bool landed, string scene, float x, float y) =>
            landed ? IsSceneName(scene) && IsCheckpointPosition(x, y) : scene == string.Empty && x == 0f && y == 0f;

        internal static bool IsGatherArrival(GatherLanding landing, ushort sequence, string scene, float x, float y) =>
            landing <= GatherLanding.FallbackSpawn && (landing != GatherLanding.Failed || sequence == 0) &&
            IsGatherLandingPosition(landing != GatherLanding.Failed, scene, x, y);

        internal static bool IsGatherResolution(uint invite, byte player, byte reason, bool accepted, bool teleported)
        {
            if (GatherResolveReason.EndsInvite(reason))
                return invite != 0 && player == byte.MaxValue && !accepted && !teleported;
            if (!IsPlayerId(player)) return false;
            switch (reason)
            {
                case GatherResolveReason.Accepted: return invite != 0 && accepted && teleported;
                case GatherResolveReason.GoToBoss: return invite == 0 && accepted && teleported;
                case GatherResolveReason.FallbackSpawn: return accepted && teleported;
                case GatherResolveReason.Declined:
                case GatherResolveReason.Unavailable: return invite != 0 && !accepted && !teleported;
                case GatherResolveReason.Failed:
                case GatherResolveReason.TimedOut: return accepted && !teleported;
                default: return false;
            }
        }

        public static bool IsCutsceneKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            int separator = key.IndexOf('|');
            if (separator <= 0) return false;
            foreach (char c in key)
                if (char.IsControl(c)) return false;
            return (key.Length > separator + 4 && string.CompareOrdinal(key, separator, "|id:", 0, 4) == 0) ||
                   (key.Length > separator + 6 && string.CompareOrdinal(key, separator, "|path:", 0, 6) == 0);
        }

        public static bool IsCutsceneInScene(string key, string scene) =>
            !string.IsNullOrEmpty(scene) && key != null && key.Length > scene.Length && key[scene.Length] == '|' &&
            key.StartsWith(scene, StringComparison.Ordinal);

        public static bool IsJoinRejectReason(byte reason) =>
            reason >= (byte)JoinRejectReason.VersionMismatch && reason <= (byte)JoinRejectReason.InvalidPassword;

        public static bool IsSystemChatKey(string key)
        {
            if (string.IsNullOrEmpty(key) || key.Length > SystemChatMsg.MaxKeyBytes) return false;
            foreach (char c in key)
                if (!(c >= 'A' && c <= 'Z') && !(c >= 'a' && c <= 'z') && !(c >= '0' && c <= '9') &&
                    c != '_' && c != '-' && c != '.') return false;
            return true;
        }

        public static bool IsSceneName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > ProtocolConstants.MaxStringBytes ||
                string.Equals(name, "PersistableGameScene", StringComparison.OrdinalIgnoreCase) ||
                name[0] == ' ' || name[name.Length - 1] == ' ') return false;
            foreach (char c in name)
                if (!(c >= 'A' && c <= 'Z') && !(c >= 'a' && c <= 'z') && !(c >= '0' && c <= '9') &&
                    c != '_' && c != '-' && c != ' ') return false;
            return true;
        }

        public static bool IsValidRules(SessionRules rules) => rules != null &&
            rules.MaxPlayers >= ProtocolConstants.MinPlayers && rules.MaxPlayers <= ProtocolConstants.MaxPlayers &&
            (rules.DeathMode == DeathMode.SpectateUntilNextRespawnPoint || rules.DeathMode == DeathMode.RespawnAtLastRespawnPoint) &&
            (uint)rules.CatchUpLimitMode <= (uint)CatchUpLimitMode.PerSave &&
            (rules.BalanceMode == CoopBalanceMode.Fixed || rules.BalanceMode == CoopBalanceMode.PerAdditionalPlayer) &&
            IsBonusUnit(rules.BalanceHealthUnit) && IsBonusUnit(rules.BalancePoiseUnit) &&
            InRange(rules.DeathPenaltyBaseSeconds, 3600) && InRange(rules.DeathPenaltyIncrementSeconds, 3600) &&
            InRange(rules.DeathPenaltyMaxSeconds, 3600) && InRange(rules.ForceTeleportCountdownSeconds, 3600) &&
            InRange(rules.BalanceFixedHealth, MaxEntityHealth) && InRange(rules.BalanceFixedPoise, MaxEntityHealth) &&
            InRange(rules.BalanceHealthPerAdditionalPlayer, MaxEntityHealth) && InRange(rules.BalancePoisePerAdditionalPlayer, MaxEntityHealth) &&
            (uint)rules.CatchUpGapThreshold <= byte.MaxValue && (uint)rules.ForceTeleportGapThreshold <= byte.MaxValue &&
            (uint)rules.CatchUpPerHourLimit <= byte.MaxValue && (uint)rules.CatchUpPerSaveLimit <= byte.MaxValue;

        private static bool IsBonusUnit(CoopBonusUnit unit) => unit == CoopBonusUnit.Percent || unit == CoopBonusUnit.Flat;

        private static bool InRange(float value, float max) => value >= 0f && value <= max;

        public static bool IsAvatarVisualState(byte flags, byte facing, byte state, byte climb) =>
            (flags & ~7) == 0 && facing <= 1 && (state <= 26 || state == 100) && climb <= 6;

        public static bool IsValidEntityExtra(byte[] extra)
        {
            if (extra == null || extra.Length < 9) return true;
            float hp = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(extra.AsSpan(1, 4)));
            float maxHp = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(extra.AsSpan(5, 4)));
            return extra[0] <= 1 && InRange(maxHp, MaxEntityHealth) && InRange(hp, maxHp);
        }

        public static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        public static bool AllFinite(params float[] values)
        {
            if (values == null) return true;
            for (int i = 0; i < values.Length; i++) if (!IsFinite(values[i])) return false;
            return true;
        }

        public static float Clamp(float v, float min, float max) => v < min ? min : (v > max ? max : v);

        public static bool ValidateAndClampAvatar(ref AvatarStateMsg msg)
        {
            if (msg == null) return false;
            if (!AllFinite(msg.PosX, msg.PosY, msg.VelX, msg.VelY)) return false;
            msg.PositionClamped |= !IsCheckpointPosition(msg.PosX, msg.PosY);
            msg.PosX = Clamp(msg.PosX, -MaxCoord, MaxCoord);
            msg.PosY = Clamp(msg.PosY, -MaxCoord, MaxCoord);
            msg.VelX = Clamp(msg.VelX, -MaxVelocity, MaxVelocity);
            msg.VelY = Clamp(msg.VelY, -MaxVelocity, MaxVelocity);
            if (msg.SceneName == null) msg.SceneName = string.Empty;
            return true;
        }

        public static bool ValidateAndClampCombatAttack(ref CombatAttackMsg msg)
        {
            if (!ValidateCombatAttack(msg)) return false;
            if (msg.Shape == 1 || msg.Shape == 4) msg.P5 %= 360f;
            msg.Damage = Clamp(msg.Damage, 0f, MaxDamage);
            return true;
        }

        public static bool ValidateCombatAttack(CombatAttackMsg msg)
        {
            if (msg == null || msg.Shape > CombatAttackMsg.KunaiTeleportShape || msg.Facing > 1 || !CombatPolicy.IsGuestAttackType(msg.AttackType) ||
                !AllFinite(msg.X, msg.Y, msg.Damage, msg.P1, msg.P2, msg.P3, msg.P4, msg.P5, msg.P6, msg.P7, msg.P8) ||
                !InWorld(msg.X, msg.Y) || msg.Damage <= 0f) return false;
            switch (msg.Shape)
            {
                case 1:
                    if (msg.P3 <= 0f || msg.P4 <= 0f) return false;
                    break;
                case 2:
                    if (msg.P3 <= 0f) return false;
                    break;
                case 3:
                    if (!ValidDirection(msg.P3, msg.P4) || msg.P5 <= 0f) return false;
                    break;
                case 4:
                    if (msg.P3 <= 0f || msg.P4 <= 0f || !ValidDirection(msg.P6, msg.P7) || msg.P8 <= 0f) return false;
                    break;
                case CombatAttackMsg.KunaiTeleportShape:
                    if ((GuestAttackType)msg.AttackType != GuestAttackType.ShurikenDash || !InWorld(msg.P1, msg.P2) || !InWorld(msg.P3, msg.P4) ||
                        !CombatPolicy.Within(msg.P1, msg.P2, msg.X, msg.Y, CombatPolicy.FxMaxRange) ||
                        !CombatPolicy.Within(msg.P3, msg.P4, msg.P1, msg.P2, 4f)) return false;
                    break;
            }
            return true;
        }

        private static bool ValidDirection(float x, float y) => Math.Abs(x) <= 2f && Math.Abs(y) <= 2f && x * x + y * y > 0.0001f;

        private static bool InWorld(float x, float y) => Math.Abs(x) <= MaxCoord && Math.Abs(y) <= MaxCoord;

        public static bool ValidateShurikenFx(ShurikenFxMsg msg)
        {
            if (msg == null || msg.Kind > ShurikenFxMsg.Remove ||
                !AllFinite(msg.X, msg.Y, msg.Z, msg.Angle, msg.Speed, msg.Range, msg.EndX, msg.EndY, msg.AnchorX, msg.AnchorY, msg.AnchorAngle) ||
                !InWorld(msg.X, msg.Y) || Math.Abs(msg.Z) > MaxCoord || Math.Abs(msg.Angle) > 360f) return false;
            if (msg.EntityId == 0)
            {
                if (msg.AnchorX != 0f || msg.AnchorY != 0f || msg.AnchorAngle != 0f) return false;
            }
            else if (msg.Kind != ShurikenFxMsg.Stick || Math.Abs(msg.AnchorAngle) > 360f ||
                !CombatPolicy.Within(msg.AnchorX, msg.AnchorY, 0f, 0f, CombatPolicy.FxMaxAnchorOffset)) return false;

            switch (msg.Kind)
            {
                case ShurikenFxMsg.Throw:
                    return msg.VisualId != 0 && msg.Speed >= 1f && msg.Speed <= CombatPolicy.FxMaxSpeed &&
                        msg.Range > 0f && msg.Range <= CombatPolicy.FxMaxRange;
                case ShurikenFxMsg.Dash:
                    return msg.VisualId == 0 && InWorld(msg.EndX, msg.EndY) &&
                        CombatPolicy.Within(msg.X, msg.Y, msg.EndX, msg.EndY, CombatPolicy.FxMaxRange);
                default:
                    return msg.VisualId != 0;
            }
        }

        public static bool ValidateAndClampRespawn(ref RespawnActivatedMsg msg)
        {
            if (msg == null) return false;
            if (!AllFinite(msg.X, msg.Y)) return false;
            msg.X = Clamp(msg.X, -MaxCoord, MaxCoord);
            msg.Y = Clamp(msg.Y, -MaxCoord, MaxCoord);
            if (msg.SceneName == null) msg.SceneName = string.Empty;
            return true;
        }

        public static bool IsCheckpointPosition(float x, float y) =>
            IsFinite(x) && IsFinite(y) && Math.Abs(x) <= MaxCoord && Math.Abs(y) <= MaxCoord;

        public static bool ValidateAndClampPlayerHurt(ref PlayerHurtMsg msg)
        {
            if (msg == null || msg.Target == 0 || !IsPlayerId(msg.Target) || msg.AttackType > 17 || msg.Damage <= 0f ||
                !AllFinite(msg.Damage, msg.KnockbackPower, msg.KnockbackDuration, msg.DirectionX, msg.SourceX, msg.SourceY) ||
                !InWorld(msg.SourceX, msg.SourceY)) return false;
            msg.Damage = Clamp(msg.Damage, 0f, MaxDamage);
            msg.KnockbackPower = Clamp(msg.KnockbackPower, 0f, 1000f);
            msg.KnockbackDuration = Clamp(msg.KnockbackDuration, 0f, 10f);
            msg.DirectionX = Clamp(msg.DirectionX, -1f, 1f);
            return true;
        }
    }
}
