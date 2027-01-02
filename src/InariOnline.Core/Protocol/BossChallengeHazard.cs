using System;

namespace InariOnline.Core.Protocol
{
    // These optional snapshot archetypes contain presentation data only. Damage still uses PlayerHurt.
    public static class BossChallengeHazard
    {
        public const ushort Projectile = 21;
        public const ushort Warning = 22;
        public const ushort Impact = 23;
        public const byte Rectangle = 1;
        public const byte FlipX = 2;
        public const byte FlipY = 4;

        public static bool IsArchetype(ushort archetype) => archetype is Projectile or Warning or Impact;

        public static byte[] EncodeVisual(uint spriteKey, float width, float height, float angle)
        {
            var writer = new PacketWriter(16);
            writer.WriteUInt(spriteKey);
            writer.WriteFloat(width);
            writer.WriteFloat(height);
            writer.WriteFloat(angle);
            return writer.ToArray();
        }

        public static bool TryRead(in EntitySnapshot entity, out uint spriteKey, out float width, out float height, out float angle)
        {
            spriteKey = 0;
            width = height = angle = 0f;
            if (entity.EntityId == 0 || !IsArchetype(entity.Archetype) || (entity.Flags & ~7) != 0 || entity.Extra == null) return false;
            var reader = new PacketReader(entity.Extra);
            return reader.TryReadUInt(out spriteKey) && (entity.Archetype == Projectile || spriteKey == 0) &&
                reader.TryReadFloat(out width) && width > 0f && width <= 128f &&
                reader.TryReadFloat(out height) && height > 0f && height <= 128f &&
                reader.TryReadFloat(out angle) && Math.Abs(angle) <= 360f && reader.IsAtEnd;
        }
    }
}
