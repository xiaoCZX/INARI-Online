using System;
using System.Collections.Generic;
using InariOnline.Core.Protocol;

namespace InariOnline.Core.Net
{
    /// <summary>会话层看到的传输接口（由 Transport 适配器实现；测试用内存网络实现）。</summary>
    public interface IPacketTransport
    {
        event Action<byte> PeerConnected;
        event Action<byte, DisconnectReasonCode> PeerDisconnected;
        event Action<byte, PacketChannel, byte[]> PacketReceived;
        void Poll();
        void Send(byte peerId, PacketChannel channel, PacketDelivery delivery, byte[] data);
        void DisconnectPeer(byte peerId, DisconnectReasonCode reason);
    }

    public readonly struct HostConnection
    {
        public readonly byte PlayerId;
        public readonly ulong SteamId;
        public readonly ulong Generation;
        public readonly ulong AttemptId;

        public HostConnection(byte playerId, ulong steamId, ulong generation, ulong attemptId)
        {
            PlayerId = playerId;
            SteamId = steamId;
            Generation = generation;
            AttemptId = attemptId;
        }

        public bool Matches(HostConnection other) => PlayerId == other.PlayerId && SteamId == other.SteamId && Generation == other.Generation;
    }

    public interface IHostPacketTransport : IPacketTransport
    {
        event Action<HostConnection> ConnectionOpened;
        event Action<HostConnection, DisconnectReasonCode> ConnectionClosed;
        event Action<HostConnection, PacketChannel, byte[]> ConnectionPacketReceived;
        void CompleteJoin(HostConnection connection);
        void RejectJoin(HostConnection connection, JoinRejectReason reason, string message);
    }

    /// <summary>房主侧游戏模拟接口（M5 由 Unity 适配器实现；M4 测试用桩实现）。</summary>
    public interface IHostGame
    {
        void OnPlayerJoined(byte playerId);
        void OnPlayerLeft(byte playerId, DisconnectReasonCode reason);
        void ApplyInput(byte playerId, in InputSample sample);
        void Tick(float dt);
        void CollectPlayers(List<PlayerSnapshot> dst);
        void CollectEntities(List<EntitySnapshot> dst, int maxEntities);
        byte[] BuildBaseline();
        void OnSessionStarted(SessionRules rules);
    }

    /// <summary>可选接口：房主游戏提供当前场景哈希，随快照下发给客人用于判断双方是否处于同一场景。</summary>
    public interface IHostSceneHash
    {
        uint GetSceneHash();
    }

    /// <summary>客人侧游戏接口。</summary>
    public interface IClientGame
    {
        void OnSessionStarted(byte localPlayerId, StartSessionMsg msg);
        InputSample SampleInput(ushort seq, ushort clientTick);
        void ApplySnapshot(Snapshot snap);
        bool ApplyBaseline(byte[] baseline);
        void OnEvent(GameEventMsg ev);
        void OnEntitySpawn(EntitySpawnMsg msg);
        void OnEntityDespawn(EntityDespawnMsg msg);
        void OnBeginLoad(BeginLoadMsg msg);
        ClientLoadState PollLoad();
        bool AcceptStorySync(StorySyncMsg msg);
        void OnRoundEnded();
        void OnSessionEnded(DisconnectReasonCode reason, string message);
    }

    public enum ClientLoadState
    {
        Pending,
        Ready,
        InvalidScene,
        EntryFailed,
        Cancelled
    }

    public sealed class HostRoundSceneState
    {
        private enum Phase { Title, Gameplay, ExitPending }
        private Phase _phase;
        public bool InRound => _phase != Phase.Title;
        public bool ExitPending => _phase == Phase.ExitPending;

        public bool Observe(bool inGameScene, bool titleReady)
        {
            if (inGameScene) _phase = Phase.Gameplay;
            else if (InRound) _phase = Phase.ExitPending;
            if (!ExitPending || !titleReady) return false;
            Reset();
            return true;
        }

        public void Reset() => _phase = Phase.Title;
    }

    public enum SessionState
    {
        Idle,
        Joining,
        Lobby,
        Loading,
        InGame,
        Closed
    }

    public static class Sequence
    {
        /// <summary>ushort 序号回绕比较：a 是否比 b 新。</summary>
        public static bool IsNewer(ushort a, ushort b) => (short)(a - b) > 0;
        public static bool IsNewer(uint a, uint b) => unchecked((int)(a - b)) > 0;
    }

    public static class Crc32
    {
        private static readonly uint[] Table = CreateTable();

        public static uint ComputeUtf8(string value)
        {
            if (string.IsNullOrEmpty(value)) return 0;
            var bytes = System.Text.Encoding.UTF8.GetBytes(value);
            return Compute(bytes, 0, bytes.Length);
        }

        private static uint[] CreateTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                table[i] = c;
            }
            return table;
        }

        public static uint Compute(byte[] data, int offset, int length)
        {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < length; i++)
                crc = Table[(crc ^ data[offset + i]) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFFu;
        }

        public static uint Compute(byte[] data) => Compute(data, 0, data != null ? data.Length : 0);
    }
}
