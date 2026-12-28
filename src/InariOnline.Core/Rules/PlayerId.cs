using System;

namespace InariOnline.Core.Rules
{
    /// <summary>房间内玩家编号：0 = 房主，1..3 = 客人。最多 4 人，v1 先验收 2 人合作。</summary>
    public readonly struct PlayerId : IEquatable<PlayerId>
    {
        public byte Value { get; }
        public PlayerId(byte value) => Value = value;
        public static PlayerId Host => new PlayerId(0);
        public bool IsHost => Value == 0;

        public bool Equals(PlayerId other) => Value == other.Value;
        public override bool Equals(object obj) => obj is PlayerId other && Equals(other);
        public override int GetHashCode() => Value;
        public override string ToString() => "P" + Value;
        public static bool operator ==(PlayerId a, PlayerId b) => a.Value == b.Value;
        public static bool operator !=(PlayerId a, PlayerId b) => a.Value != b.Value;
    }
}
