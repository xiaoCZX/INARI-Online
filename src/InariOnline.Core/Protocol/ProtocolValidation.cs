using System;

namespace InariOnline.Core.Protocol
{
    /// <summary>网络输入有限性校验与钳制：拒绝 NaN/Infinity 与超大坐标，防止恶意/异常包污染游戏世界。</summary>
    public static class ProtocolValidation
    {
        public const float MaxCoord = 100000f;
        public const float MaxVelocity = 10000f;
        public const float MaxDamage = 1000000f;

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
            msg.PosX = Clamp(msg.PosX, -MaxCoord, MaxCoord);
            msg.PosY = Clamp(msg.PosY, -MaxCoord, MaxCoord);
            msg.VelX = Clamp(msg.VelX, -MaxVelocity, MaxVelocity);
            msg.VelY = Clamp(msg.VelY, -MaxVelocity, MaxVelocity);
            if (msg.SceneName == null) msg.SceneName = string.Empty;
            return true;
        }

        public static bool ValidateAndClampCombatAttack(ref CombatAttackMsg msg)
        {
            if (msg == null) return false;
            if (!AllFinite(msg.X, msg.Y, msg.Damage, msg.P1, msg.P2, msg.P3, msg.P4, msg.P5, msg.P6, msg.P7, msg.P8)) return false;
            msg.X = Clamp(msg.X, -MaxCoord, MaxCoord);
            msg.Y = Clamp(msg.Y, -MaxCoord, MaxCoord);
            msg.Damage = Clamp(msg.Damage, 0f, MaxDamage);
            msg.P1 = Clamp(msg.P1, -MaxCoord, MaxCoord);
            msg.P2 = Clamp(msg.P2, -MaxCoord, MaxCoord);
            msg.P3 = Clamp(msg.P3, -MaxCoord, MaxCoord);
            msg.P4 = Clamp(msg.P4, -MaxCoord, MaxCoord);
            msg.P5 = Clamp(msg.P5, -MaxCoord, MaxCoord);
            msg.P6 = Clamp(msg.P6, -MaxCoord, MaxCoord);
            msg.P7 = Clamp(msg.P7, -MaxCoord, MaxCoord);
            msg.P8 = Clamp(msg.P8, -MaxCoord, MaxCoord);
            return true;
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
            if (msg == null) return false;
            if (!AllFinite(msg.Damage, msg.KnockbackPower, msg.KnockbackDuration, msg.DirectionX, msg.SourceX, msg.SourceY)) return false;
            msg.Damage = Clamp(msg.Damage, 0f, MaxDamage);
            msg.KnockbackPower = Clamp(msg.KnockbackPower, 0f, 1000f);
            msg.KnockbackDuration = Clamp(msg.KnockbackDuration, 0f, 10f);
            msg.DirectionX = Clamp(msg.DirectionX, -1f, 1f);
            msg.SourceX = Clamp(msg.SourceX, -MaxCoord, MaxCoord);
            msg.SourceY = Clamp(msg.SourceY, -MaxCoord, MaxCoord);
            return true;
        }
    }
}
