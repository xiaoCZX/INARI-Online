namespace InariOnline.Core.Protocol
{
    /// <summary>Visit is the guest's current visit to SceneHash. The connection refers to that same guest in either direction.</summary>
    public readonly struct CombatStamp
    {
        public readonly uint Round, Connection, SceneHash, Visit, Sequence, TimeMs;

        public CombatStamp(uint round, uint connection, uint sceneHash, uint visit, uint sequence, uint timeMs)
        {
            Round = round;
            Connection = connection;
            SceneHash = sceneHash;
            Visit = visit;
            Sequence = sequence;
            TimeMs = timeMs;
        }

        public bool IsFor(uint round, uint connection, uint sceneHash, uint visit) =>
            Round != 0 && Round == round && Connection != 0 && Connection == connection &&
            SceneHash != 0 && SceneHash == sceneHash && Visit != 0 && Visit == visit && Sequence != 0;

        internal void Write(PacketWriter w)
        {
            w.WriteUInt(Round); w.WriteUInt(Connection); w.WriteUInt(SceneHash);
            w.WriteUInt(Visit); w.WriteUInt(Sequence); w.WriteUInt(TimeMs);
        }

        internal static bool TryRead(ref PacketReader r, out CombatStamp stamp)
        {
            stamp = default;
            if (!r.TryReadUInt(out var round) || !r.TryReadUInt(out var connection) || !r.TryReadUInt(out var scene) ||
                !r.TryReadUInt(out var visit) || !r.TryReadUInt(out var sequence) || !r.TryReadUInt(out var time)) return false;
            stamp = new CombatStamp(round, connection, scene, visit, sequence, time);
            return true;
        }
    }

    /// <summary>Reliable announcement of a new scene visit, including scene zero while loading or away.</summary>
    public sealed class CombatSceneMsg
    {
        public uint Round, Connection, SceneHash, Visit;

        public byte[] Encode()
        {
            var w = new PacketWriter(17);
            w.WriteByte((byte)MsgId.CombatScene);
            w.WriteUInt(Round); w.WriteUInt(Connection); w.WriteUInt(SceneHash); w.WriteUInt(Visit);
            return w.ToArray();
        }

        public static bool TryDecode(PacketReader r, out CombatSceneMsg msg)
        {
            msg = null;
            if (!r.TryReadUInt(out var round) || !r.TryReadUInt(out var connection) || !r.TryReadUInt(out var scene) ||
                !r.TryReadUInt(out var visit) || !r.IsAtEnd || round == 0 || connection == 0 || visit == 0) return false;
            msg = new CombatSceneMsg { Round = round, Connection = connection, SceneHash = scene, Visit = visit };
            return true;
        }
    }
}
