using System;
using System.Collections.Generic;
using System.Linq;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using Xunit;

namespace InariOnline.Tests
{
    // ====================================================================== 内存传输（测试用）

    public sealed class InMemoryPacketNetwork
    {
        private sealed class Packet
        {
            public byte From;
            public byte To;
            public PacketChannel Channel;
            public PacketDelivery Delivery;
            public byte[] Data;
            public bool IsDisconnect;
            public byte DisconnectClientId;
            public DisconnectReasonCode DisconnectReason;
        }

        private readonly Queue<Packet> _queue = new Queue<Packet>();
        private readonly Dictionary<byte, ClientEndpoint> _clients = new Dictionary<byte, ClientEndpoint>();
        public HostEndpoint Host { get; }
        internal List<PacketDelivery> VoiceDeliveries { get; } = new List<PacketDelivery>();
        internal Func<PacketChannel, byte[], bool> DropHostPacket;

        public InMemoryPacketNetwork()
        {
            Host = new HostEndpoint(this);
        }

        public ClientEndpoint AddClient(byte id)
        {
            var c = new ClientEndpoint(this, id);
            _clients[id] = c;
            Host.RaisePeerConnected(id);
            c.RaisePeerConnected(0);
            return c;
        }

        internal void Enqueue(byte from, byte to, PacketChannel channel, PacketDelivery delivery, byte[] data)
        {
            if (from == 0xFF && DropHostPacket?.Invoke(channel, data) == true) return;
            if (channel == PacketChannel.Voice) VoiceDeliveries.Add(delivery);
            _queue.Enqueue(new Packet { From = from, To = to, Channel = channel, Delivery = delivery, Data = data });
        }

        public int DeliverAll()
        {
            int n = 0;
            while (_queue.Count > 0)
            {
                var p = _queue.Dequeue();
                n++;
                if (n > 100000) throw new InvalidOperationException("packet storm");
                if (p.IsDisconnect)
                {
                    DisconnectClientNow(p.DisconnectClientId, p.DisconnectReason);
                    continue;
                }
                if (p.To == 0xFF)
                {
                    Host.RaisePacket(p.From, p.Channel, p.Data);
                }
                else if (_clients.TryGetValue(p.To, out var c))
                {
                    c.RaisePacket(0, p.Channel, p.Data);
                }
            }
            return n;
        }

        /// <summary>模拟连接断开：与真实 SNS 类似，已排队的可靠消息先送达，随后才触发断开事件。</summary>
        public void DisconnectClient(byte id, DisconnectReasonCode reason) =>
            _queue.Enqueue(new Packet { IsDisconnect = true, DisconnectClientId = id, DisconnectReason = reason });

        private void DisconnectClientNow(byte id, DisconnectReasonCode reason)
        {
            if (!_clients.TryGetValue(id, out var c)) return;
            Host.RaisePeerDisconnected(id, reason);
            c.RaisePeerDisconnected(0, reason);
        }

        public sealed class HostEndpoint : IPacketTransport
        {
            private readonly InMemoryPacketNetwork _net;
            internal HostEndpoint(InMemoryPacketNetwork net) => _net = net;
            public event Action<byte> PeerConnected;
            public event Action<byte, DisconnectReasonCode> PeerDisconnected;
            public event Action<byte, PacketChannel, byte[]> PacketReceived;
            public void Poll() { }
            public void Send(byte peerId, PacketChannel channel, PacketDelivery delivery, byte[] data) =>
                _net.Enqueue(0xFF, peerId, channel, delivery, data);
            public void DisconnectPeer(byte peerId, DisconnectReasonCode reason) => _net.DisconnectClient(peerId, reason);
            internal void RaisePeerConnected(byte id) => PeerConnected?.Invoke(id);
            internal void RaisePeerDisconnected(byte id, DisconnectReasonCode reason) => PeerDisconnected?.Invoke(id, reason);
            internal void RaisePacket(byte from, PacketChannel ch, byte[] data) => PacketReceived?.Invoke(from, ch, data);
        }

        public sealed class ClientEndpoint : IPacketTransport
        {
            private readonly InMemoryPacketNetwork _net;
            public byte Id { get; }
            internal ClientEndpoint(InMemoryPacketNetwork net, byte id) { _net = net; Id = id; }
            public event Action<byte> PeerConnected;
            public event Action<byte, DisconnectReasonCode> PeerDisconnected;
            public event Action<byte, PacketChannel, byte[]> PacketReceived;
            public void Poll() { }
            public void Send(byte peerId, PacketChannel channel, PacketDelivery delivery, byte[] data) =>
                _net.Enqueue(Id, 0xFF, channel, delivery, data);
            public void DisconnectPeer(byte peerId, DisconnectReasonCode reason) => _net.DisconnectClient(Id, reason);
            internal void RaisePeerConnected(byte id) => PeerConnected?.Invoke(id);
            internal void RaisePeerDisconnected(byte id, DisconnectReasonCode reason) => PeerDisconnected?.Invoke(id, reason);
            internal void RaisePacket(byte from, PacketChannel ch, byte[] data) => PacketReceived?.Invoke(from, ch, data);
            /// <summary>测试用：绕过会话直接注入一条来自房主的包（模拟乱序/伪造/直接发送）。</summary>
            public void InjectFromHost(PacketChannel ch, byte[] data) => PacketReceived?.Invoke(0, ch, data);
        }
    }

    // ====================================================================== 桩游戏

    public sealed class StubHostGame : IHostGame
    {
        public readonly List<byte> Joined = new List<byte>();
        public readonly List<(byte Player, DisconnectReasonCode Reason)> Left = new List<(byte, DisconnectReasonCode)>();
        public readonly List<(byte Player, InputSample Sample)> Applied = new List<(byte, InputSample)>();
        public readonly Dictionary<byte, PlayerSnapshot> Players = new Dictionary<byte, PlayerSnapshot>();
        public readonly List<EntitySnapshot> Entities = new List<EntitySnapshot>();
        public int Ticks;
        public int SessionStarts;
        public SessionRules StartedRules;
        public byte[] Baseline = new byte[3700];
        public int _entityCount = 3;

        public StubHostGame()
        {
            for (int i = 0; i < Baseline.Length; i++) Baseline[i] = (byte)(i * 7 + 3);
            Players[0] = new PlayerSnapshot { PlayerId = 0, Hp = 100, PosX = 1f };
            for (uint i = 1; i <= _entityCount; i++)
                Entities.Add(new EntitySnapshot { EntityId = i, Archetype = 10, Hp = (byte)(20 + i), PosX = i * 2f, VelX = 1f, Extra = new byte[] { 1, 2 } });
        }

        public void OnPlayerJoined(byte playerId)
        {
            Joined.Add(playerId);
            Players[playerId] = new PlayerSnapshot { PlayerId = playerId, Hp = 100 };
        }

        public void OnPlayerLeft(byte playerId, DisconnectReasonCode reason)
        {
            Left.Add((playerId, reason));
            Players.Remove(playerId);
        }

        public void ApplyInput(byte playerId, in InputSample sample)
        {
            Applied.Add((playerId, sample));
            var p = Players[playerId];
            p.PosX += sample.MoveX / 32767f;
            p.State = (byte)(sample.Buttons & 0xFF);
            Players[playerId] = p;
        }

        public void Tick(float dt) => Ticks++;

        public void CollectPlayers(List<PlayerSnapshot> dst)
        {
            foreach (var kv in Players.OrderBy(k => k.Key)) dst.Add(kv.Value);
        }

        public void CollectEntities(List<EntitySnapshot> dst, int maxEntities)
        {
            for (int i = 0; i < Entities.Count && i < maxEntities; i++) dst.Add(Entities[i]);
        }

        public byte[] BuildBaseline() => Baseline;
        public void OnSessionStarted(SessionRules rules) { SessionStarts++; StartedRules = rules; }
    }

    public sealed class StubClientGame : IClientGame
    {
        public byte LocalPlayerId;
        public SessionRules Rules;
        public InputSample NextInput;
        public readonly List<Snapshot> Snapshots = new List<Snapshot>();
        public readonly List<byte[]> Baselines = new List<byte[]>();
        public readonly List<GameEventMsg> Events = new List<GameEventMsg>();
        public readonly List<EntitySpawnMsg> Spawns = new List<EntitySpawnMsg>();
        public readonly List<EntityDespawnMsg> Despawns = new List<EntityDespawnMsg>();
        public readonly List<string> LoadedScenes = new List<string>();
        public readonly List<(DisconnectReasonCode Reason, string Message)> Ended = new List<(DisconnectReasonCode, string)>();
        public bool FailNextLoad;
        public ClientLoadState LoadState = ClientLoadState.Ready;
        public readonly List<StorySyncMsg> Stories = new List<StorySyncMsg>();
        public int RoundEnds;

        public void OnSessionStarted(byte localPlayerId, StartSessionMsg msg) { LocalPlayerId = localPlayerId; Rules = msg.Rules; }
        public InputSample SampleInput(ushort seq, ushort clientTick) { var s = NextInput; s.Seq = seq; return s; }
        public void ApplySnapshot(Snapshot snap) => Snapshots.Add(snap);
        public bool ApplyBaseline(byte[] baseline) { Baselines.Add(baseline); return true; }
        public void OnEvent(GameEventMsg ev) => Events.Add(ev);
        public void OnEntitySpawn(EntitySpawnMsg msg) => Spawns.Add(msg);
        public void OnEntityDespawn(EntityDespawnMsg msg) => Despawns.Add(msg);
        public void OnBeginLoad(BeginLoadMsg msg)
        {
            if (FailNextLoad) { FailNextLoad = false; throw new InvalidOperationException("simulated load failure"); }
            LoadedScenes.Add(msg.SceneId);
        }
        public ClientLoadState PollLoad() => LoadState;
        public bool AcceptStorySync(StorySyncMsg msg) { Stories.Add(msg); return true; }
        public void OnRoundEnded() => RoundEnds++;
        public void OnSessionEnded(DisconnectReasonCode reason, string message) => Ended.Add((reason, message));
    }

    // ====================================================================== 会话测试夹具

    public sealed class SessionHarness : IDisposable
    {
        public const uint BuildHash = 0x09F6C2EDu;
        public readonly InMemoryPacketNetwork Network = new InMemoryPacketNetwork();
        public readonly StubHostGame HostGame = new StubHostGame();
        public readonly HostSession Host;
        public readonly Dictionary<byte, ClientNode> Clients = new Dictionary<byte, ClientNode>();

        public sealed class ClientNode
        {
            public byte PeerId;
            public InMemoryPacketNetwork.ClientEndpoint Endpoint;
            public StubClientGame Game;
            public ClientSession Session;
            public ClientOptions Options;
        }

        public SessionHarness(byte maxPlayers = ProtocolConstants.MaxPlayers, float loadTimeout = 60f)
        {
            var rules = SessionRules.FromOptions(maxPlayers, CoopRuleDefaults.DefaultDeathMode, CoopRuleDefaults.CreatePenalty(), CoopRuleDefaults.CreateCatchUp(), new CoopBalanceOptions());
            Host = new HostSession(Network.Host, HostGame, new HostOptions
            {
                MaxPlayers = maxPlayers,
                TickRate = 60,
                SnapshotHz = 20,
                GameBuildHash = BuildHash,
                Rules = rules,
                LoadTimeoutSeconds = loadTimeout
            });
        }

        public ClientNode AddClient(byte id, Action<ClientOptions> tweak = null)
        {
            var node = new ClientNode { PeerId = id, Game = new StubClientGame() };
            node.Options = new ClientOptions { GameBuildHash = BuildHash, ClientNonce = id };
            tweak?.Invoke(node.Options);
            node.Endpoint = Network.AddClient(id);
            node.Session = new ClientSession(node.Endpoint, node.Game, node.Options);
            node.Session.Join(); // 端点连接事件在会话创建前已触发，这里主动发起（与真实 SNS Connected 回调语义等价）
            Clients[id] = node;
            Network.DeliverAll();
            return node;
        }

        public void CompleteHandshake(byte id)
        {
            var n = Clients[id];
            Assert.Equal(SessionState.Lobby, n.Session.State);
        }

        public void StartGame(string scene = "TestScene")
        {
            Assert.True(Host.BeginLoad(scene));
            Network.DeliverAll();
            Assert.Equal(SessionState.InGame, Host.State);
        }

        public void TickAll(float dt, int steps)
        {
            for (int i = 0; i < steps; i++)
            {
                Host.Tick(dt);
                foreach (var c in Clients.Values) c.Session.Tick(dt);
                Network.DeliverAll();
            }
        }

        public void Dispose()
        {
            Host.Dispose();
            foreach (var c in Clients.Values) c.Session.Dispose();
        }
    }

    // ====================================================================== 编解码

    public class ProtocolCodecTests
    {
        private static bool Decode(byte[] bytes, Func<PacketReader, (bool, object)> fn)
        {
            if (bytes == null || bytes.Length < 1) return false;
            var r = new PacketReader(bytes, 1, bytes.Length - 1);
            var (ok, _) = fn(r);
            return ok;
        }

        private static void AssertTruncationsFail(byte[] bytes, Func<PacketReader, (bool, object)> fn)
        {
            for (int len = 0; len < bytes.Length; len++)
            {
                Assert.False(Decode(bytes.Take(len).ToArray(), fn), $"truncated length {len}/{bytes.Length} must fail");
            }
            Assert.True(Decode(bytes, fn));
            Assert.False(Decode(bytes.Concat(new byte[] { 0 }).ToArray(), fn));
        }

        [Fact]
        public void All_Control_Messages_RoundTrip_And_Reject_Truncation()
        {
            AssertTruncationsFail(new JoinRequestMsg { ModVersion = "0.1.0", GameBuildHash = 7, ClientNonce = 99, PreferredSlot = 1 }.Encode(), r => (JoinRequestMsg.TryDecode(r, out var m), m));
            AssertTruncationsFail(new JoinAcceptedMsg { PlayerId = 1, Slot = 1, HostTick = 42, RejoinToken = Enumerable.Repeat((byte)5, 16).ToArray(), Rules = new SessionRules() }.Encode(), r => (JoinAcceptedMsg.TryDecode(r, out var m), m));
            AssertTruncationsFail(new JoinRejectedMsg { Reason = JoinRejectReason.LobbyFull, Message = "full" }.Encode(), r => (JoinRejectedMsg.TryDecode(r, out var m), m));
            AssertTruncationsFail(new PlayerReadyMsg { Ready = true }.Encode(), r => (PlayerReadyMsg.TryDecode(r, out var m), m));
            AssertTruncationsFail(new BeginLoadMsg { RoundId = 7, SceneId = "Forest_A", Mode = 1, HostTick = 9 }.Encode(), r => (BeginLoadMsg.TryDecode(r, out var m), m));
            AssertTruncationsFail(new LoadCompleteMsg { RoundId = 7, SceneId = "Forest_A", Ok = true }.Encode(), r => (LoadCompleteMsg.TryDecode(r, out var m), m));
            AssertTruncationsFail(new StartSessionMsg { StartHostTick = 5, RoundId = 7, CombatRound = 11, CombatConnection = 13, Rules = new SessionRules() }.Encode(), r => (StartSessionMsg.TryDecode(r, out var m), m));
            AssertTruncationsFail(new KickMsg { PlayerId = 1, Reason = 7, Message = "bye" }.Encode(), r => (KickMsg.TryDecode(r, out var m), m));
            AssertTruncationsFail(new SessionEndMsg { Reason = 5, Message = "done" }.Encode(), r => (SessionEndMsg.TryDecode(r, out var m), m));
            AssertTruncationsFail(new RejoinRequestMsg { RejoinToken = Enumerable.Repeat((byte)3, 16).ToArray(), LastSnapshotSeq = 123 }.Encode(), r => (RejoinRequestMsg.TryDecode(r, out var m), m));
        }

        [Theory]
        [InlineData(3, (byte)2)]
        [InlineData(4, (byte)3)]
        public void JoinAccepted_Carries_Rules_Verbatim(int capacity, byte slot)
        {
            var rules = SessionRules.FromOptions(
                capacity, DeathMode.SpectateUntilNextRespawnPoint,
                new DeathPenaltyOptions { Enabled = false, BaseDelaySeconds = 4f, IncrementPerDeathSeconds = 1.5f, MaxDelaySeconds = 20f },
                new CatchUpTeleportOptions { Enabled = false, GapThreshold = 4, LimitMode = CatchUpLimitMode.PerSave, PerHourLimit = 7, PerSaveLimit = 2, ForceTeleportEnabled = true, ForceGapThreshold = 5, ForceCountdownSeconds = 8f },
                new CoopBalanceOptions { Enabled = true, Mode = CoopBalanceMode.Fixed, HealthUnit = CoopBonusUnit.Flat, PoiseUnit = CoopBonusUnit.Percent, FixedHealthBonus = 120f, FixedPoiseBonus = 35f });
            Assert.Equal(capacity, rules.MaxPlayers);
            var bytes = new JoinAcceptedMsg { PlayerId = slot, Slot = slot, Rules = rules }.Encode();
            Assert.True(JoinAcceptedMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var decoded));
            Assert.Equal(slot, decoded.PlayerId);
            Assert.Equal(DeathMode.SpectateUntilNextRespawnPoint, decoded.Rules.DeathMode);
            Assert.False(decoded.Rules.DeathPenaltyEnabled);
            Assert.Equal(CatchUpLimitMode.PerSave, decoded.Rules.CatchUpLimitMode);
            Assert.True(decoded.Rules.ForceTeleportEnabled);
            Assert.Equal(5, decoded.Rules.ForceTeleportGapThreshold);
            Assert.Equal(CoopBonusUnit.Flat, decoded.Rules.BalanceHealthUnit);
            Assert.Equal(120f, decoded.Rules.BalanceFixedHealth);
            Assert.Equal(capacity, decoded.Rules.MaxPlayers);
            // 与本地选项互转一致
            Assert.Equal(220f, decoded.Rules.ToBalance().ApplyHealth(100f, 1), 3); // 100 + 固定 120
            Assert.Equal(35f, decoded.Rules.ToBalance().ComputeBonus(4).PoiseBonus, 3);
        }

        [Fact]
        public void InputFrame_Snapshot_Baseline_Entity_Messages_RoundTrip_And_Reject_Truncation()
        {
            var input = new InputFrame
            {
                Seq = 7, ClientTick = 700,
                Samples = new[]
                {
                    new InputSample { Seq = 7, MoveX = -32767, MoveY = 1234, Buttons = InputButtons.Jump | InputButtons.Attack },
                    new InputSample { Seq = 6, MoveX = 32767, MoveY = -1234, Buttons = InputButtons.Dash }
                }
            }.Encode();
            AssertTruncationsFail(input, r => (InputFrame.TryDecode(r, out var m), m));
            Assert.True(InputFrame.TryDecode(new PacketReader(input, 1, input.Length - 1), out var frame));
            Assert.Equal(2, frame.Samples.Length);
            Assert.Equal(-32767, frame.Samples[0].MoveX);
            Assert.Equal((ushort)(InputButtons.Jump | InputButtons.Attack), frame.Samples[0].Buttons);

            var snap = new Snapshot
            {
                Tick = 55, Seq = 12, LastProcessedInputSeq = 33, HostTimeMs = 98765,
                Players = new[] { new PlayerSnapshot { PlayerId = 1, Flags = 1, PosX = 1.5f, PosY = -2.25f, VelX = 0.5f, VelY = 9.75f, Facing = 1, State = 3, AnimStateHash = 4660, AnimPhase = 128, Hp = 99, Stamina = 42, ActionSeq = 5 } },
                Entities = new[] { new EntitySnapshot { EntityId = 77, Archetype = 20, Flags = 2, Hp = 30, PosX = 10f, PosY = 4f, VelX = -1f, VelY = 0f, Extra = new byte[] { 9, 8, 7 } } }
            }.Encode();
            Assert.True(snap.Length <= ProtocolConstants.MaxSnapshotBytes, $"snapshot too big: {snap.Length}");
            AssertTruncationsFail(snap, r => (Snapshot.TryDecode(r, out var m), m));
            Assert.True(Snapshot.TryDecode(new PacketReader(snap, 1, snap.Length - 1), out var s));
            Assert.Equal(55u, s.Tick);
            Assert.Equal(33, s.LastProcessedInputSeq);
            Assert.Equal(1.5f, s.Players[0].PosX);
            Assert.Equal(-2.25f, s.Players[0].PosY);
            Assert.Equal(4660, s.Players[0].AnimStateHash);
            Assert.Equal(77u, s.Entities[0].EntityId);
            Assert.Equal(new byte[] { 9, 8, 7 }, s.Entities[0].Extra);

            AssertTruncationsFail(new BaselineBeginMsg { BaselineId = 3, HostTick = 9, UncompressedSize = 1234, Crc32 = 0xDEADBEEF, ChunkCount = 2, Compressed = false }.Encode(), r => (BaselineBeginMsg.TryDecode(r, out var m), m));
            AssertTruncationsFail(new BaselineChunkMsg { BaselineId = 3, Index = 1, Data = new byte[] { 1, 2, 3, 4 } }.Encode(), r => (BaselineChunkMsg.TryDecode(r, out var m), m));
            AssertTruncationsFail(new BaselineEndMsg { BaselineId = 3, HostTick = 9 }.Encode(), r => (BaselineEndMsg.TryDecode(r, out var m), m));
            AssertTruncationsFail(new EntitySpawnMsg { EntityId = 5, Archetype = 10, PrefabKey = "Enemies/Guard_A", OwnerPlayerId = 2, SceneId = "S1", SpawnTick = 8, InitialState = new byte[] { 4, 5 } }.Encode(), r => (EntitySpawnMsg.TryDecode(r, out var m), m));
            AssertTruncationsFail(new EntityDespawnMsg { EntityId = 5, Reason = 1 }.Encode(), r => (EntityDespawnMsg.TryDecode(r, out var m), m));
            AssertTruncationsFail(new GameEventMsg { EventId = 11, Type = 3, EntityId = 9, SourcePlayerId = 1, Tick = 77, Payload = new byte[] { 6, 6 } }.Encode(), r => (GameEventMsg.TryDecode(r, out var m), m));
        }

        [Fact]
        public void Malicious_Counts_And_Garbage_Are_Rejected()
        {
            // InputFrame sampleCount = 0 / 9
            var bad0 = new byte[] { (byte)MsgId.InputFrame, 1, 0, 0, 0, 1, 0, 0, 0, 0 };
            Assert.False(InputFrame.TryDecode(new PacketReader(bad0, 1, bad0.Length - 1), out _));
            var bad9 = new byte[] { (byte)MsgId.InputFrame, 1, 0, 0, 0, 1, 0, 0, 0, 9 };
            Assert.False(InputFrame.TryDecode(new PacketReader(bad9, 1, bad9.Length - 1), out _));
            // BaselineBegin chunkCount 0 / 999 / oversized size
            var w = new PacketWriter();
            w.WriteUInt(1); w.WriteUInt(1); w.WriteUInt(2); w.WriteUInt(3); w.WriteUInt(4); w.WriteUShort(0); w.WriteBool(false);
            var bytes = w.ToArray();
            Assert.False(BaselineBeginMsg.TryDecode(new PacketReader(bytes), out _));
            // Snapshot playerCount 5
            var sw = new PacketWriter();
            sw.WriteUInt(1); sw.WriteUInt(1); sw.WriteUShort(1); sw.WriteUShort(0); sw.WriteUShort(0); sw.WriteULong(0); sw.WriteUInt(0); sw.WriteByte(5);
            var sbytes = sw.ToArray();
            Assert.False(Snapshot.TryDecode(new PacketReader(sbytes), out _));
            // 随机垃圾不会抛异常
            var rng = new Random(1234);
            for (int i = 0; i < 2000; i++)
            {
                var junk = new byte[rng.Next(1, 64)];
                rng.NextBytes(junk);
                PingMsg.TryDecodePing(new PacketReader(junk), out _); // 只要求不抛异常
            }
            // 编码端上限
            Assert.Throws<ArgumentException>(() => new InputFrame { Seq = 1, Samples = new InputSample[9] }.Encode());
            Assert.Throws<ArgumentException>(() => new JoinRequestMsg { ModVersion = new string('a', 100) }.Encode());
        }

        [Fact]
        public void PacketReader_OutOfBounds_ReturnsFalse()
        {
            var r = new PacketReader(new byte[] { 1, 2, 3 });
            Assert.True(r.TryReadByte(out var b) && b == 1);
            Assert.False(r.TryReadUInt(out _));
            Assert.False(r.TryReadBytes(10, out _));
            Assert.True(r.TryReadUShort(out var u));
            Assert.True(r.IsAtEnd);
            Assert.False(r.TryReadByte(out _));
        }
    }

    // ====================================================================== 输入缓冲 / 基线重组

    public class InputBufferTests
    {
        private static InputFrame Frame(ushort seq, params InputSample[] samples) => new InputFrame { Seq = seq, Samples = samples };

        [Fact]
        public void Consumes_Newest_Sample_Skips_Redundant_Old_And_Reports_AckSeq()
        {
            var buf = new InputBuffer();
            Assert.True(buf.AddFrame(Frame(3,
                new InputSample { Seq = 3, MoveX = 300 },
                new InputSample { Seq = 2, MoveX = 200 },
                new InputSample { Seq = 1, MoveX = 100 }), 0f));
            Assert.Equal(3, buf.PendingCount);
            var s = buf.Consume(0.01f);
            Assert.Equal((ushort)3, s.Seq);
            Assert.Equal(300, s.MoveX);
            Assert.Equal((ushort)3, buf.LastConsumedSeq);
            Assert.Equal(0, buf.PendingCount);

            // 下一帧含冗余旧样本 3,4,5：只接受 4、5，消费最新 5
            Assert.True(buf.AddFrame(Frame(6,
                new InputSample { Seq = 5, MoveX = 500 },
                new InputSample { Seq = 4, MoveX = 400 },
                new InputSample { Seq = 3, MoveX = 300 }), 0.02f));
            var s2 = buf.Consume(0.03f);
            Assert.Equal((ushort)5, s2.Seq);
            Assert.Equal(500, s2.MoveX);
            Assert.Equal((ushort)5, buf.LastConsumedSeq);
        }

        [Fact]
        public void Repeats_LastSample_Within_StaleWindow_Then_Neutral()
        {
            var buf = new InputBuffer { StaleAfterSeconds = 0.25f };
            buf.AddFrame(Frame(1, new InputSample { Seq = 1, MoveX = 1000, Buttons = InputButtons.Jump }), 0f);
            buf.Consume(0f);
            // 0.2s 后无新输入：重复上一帧（保持序号 1）
            var repeat = buf.Consume(0.2f);
            Assert.Equal((ushort)1, repeat.Seq);
            Assert.Equal(1000, repeat.MoveX);
            Assert.Equal(InputButtons.Jump, repeat.Buttons);
            Assert.Equal(0, buf.StaleTicks);
            // 0.3s 后超过 250ms：中性输入
            var stale = buf.Consume(0.3f);
            Assert.Equal((ushort)1, stale.Seq);
            Assert.Equal(0, stale.MoveX);
            Assert.Equal(0, stale.Buttons);
            Assert.Equal(1, buf.StaleTicks);
            // 新输入到来后恢复
            buf.AddFrame(Frame(2, new InputSample { Seq = 2, MoveX = -500 }), 0.4f);
            var resumed = buf.Consume(0.4f);
            Assert.Equal((ushort)2, resumed.Seq);
            Assert.Equal(-500, resumed.MoveX);
        }

        [Fact]
        public void OldSamples_Are_Ignored_And_Duplicates_DoNotAdvance()
        {
            var buf = new InputBuffer();
            buf.AddFrame(Frame(2, new InputSample { Seq = 2, MoveX = 2 }), 0f);
            buf.Consume(0f);
            Assert.False(buf.AddFrame(Frame(2, new InputSample { Seq = 2, MoveX = 2 }, new InputSample { Seq = 1, MoveX = 1 }), 0.01f));
            Assert.Equal(0, buf.PendingCount);
            var s = buf.Consume(0.02f);
            Assert.Equal((ushort)2, s.Seq); // 重复上一帧，序号不倒退
        }

        [Fact]
        public void Sequence_Wraparound_IsHandled()
        {
            var buf = new InputBuffer();
            buf.AddFrame(Frame(65535, new InputSample { Seq = 65535, MoveX = 5 }), 0f);
            buf.Consume(0f);
            Assert.True(buf.AddFrame(Frame(1, new InputSample { Seq = 1, MoveX = 9 }), 0.01f)); // 65536 回绕为 1
            var s = buf.Consume(0.02f);
            Assert.Equal((ushort)1, s.Seq);
            Assert.Equal(9, s.MoveX);
            Assert.True(Sequence.IsNewer(1, 65535));
            Assert.False(Sequence.IsNewer(65535, 1));
        }
    }

    public class BaselineReassemblerTests
    {
        private static byte[] Data(int len, byte seed = 5)
        {
            var b = new byte[len];
            for (int i = 0; i < len; i++) b[i] = (byte)(seed + i * 13);
            return b;
        }

        [Fact]
        public void Split_Then_Reassemble_OutOfOrder_With_Duplicates()
        {
            var data = Data(2500);
            var chunks = BaselineReassembler.Split(data, out var count);
            Assert.Equal((ushort)3, count);
            Assert.All(chunks, c => Assert.InRange(c.Length, 1, ProtocolConstants.MaxBaselineChunkBytes));

            var ra = new BaselineReassembler();
            Assert.True(ra.Begin(new BaselineBeginMsg { BaselineId = 9, HostTick = 1, UncompressedSize = (uint)data.Length, Crc32 = Crc32.Compute(data), ChunkCount = count }));
            Assert.True(ra.AddChunk(new BaselineChunkMsg { BaselineId = 9, Index = 2, Data = chunks[2] }));
            Assert.True(ra.AddChunk(new BaselineChunkMsg { BaselineId = 9, Index = 0, Data = chunks[0] }));
            Assert.True(ra.AddChunk(new BaselineChunkMsg { BaselineId = 9, Index = 0, Data = chunks[0] })); // 重复
            Assert.Equal(2, ra.ReceivedCount);
            Assert.False(ra.IsComplete);
            Assert.True(ra.MarkEnd(new BaselineEndMsg { BaselineId = 9, HostTick = 1 }));
            Assert.Null(ra.TryAssemble(out var err)); // 缺分片
            Assert.Equal("incomplete", err);
            Assert.True(ra.AddChunk(new BaselineChunkMsg { BaselineId = 9, Index = 1, Data = chunks[1] }));
            Assert.True(ra.IsComplete);
            var result = ra.TryAssemble(out err);
            Assert.Null(err);
            Assert.Equal(data, result);
        }

        [Fact]
        public void Corrupted_Chunk_Fails_Crc_And_Resets()
        {
            var data = Data(1200);
            var chunks = BaselineReassembler.Split(data, out var count);
            var ra = new BaselineReassembler();
            ra.Begin(new BaselineBeginMsg { BaselineId = 1, HostTick = 0, UncompressedSize = (uint)data.Length, Crc32 = Crc32.Compute(data), ChunkCount = count });
            var bad = (byte[])chunks[1].Clone();
            bad[0] ^= 0xFF;
            ra.AddChunk(new BaselineChunkMsg { BaselineId = 1, Index = 0, Data = chunks[0] });
            ra.AddChunk(new BaselineChunkMsg { BaselineId = 1, Index = 1, Data = bad });
            ra.MarkEnd(new BaselineEndMsg { BaselineId = 1, HostTick = 0 });
            Assert.Null(ra.TryAssemble(out var err));
            Assert.Contains("crc mismatch", err);
            Assert.False(ra.IsActive);
        }

        [Fact]
        public void Invalid_Begin_And_Mismatched_Ids_Are_Rejected()
        {
            var ra = new BaselineReassembler();
            Assert.False(ra.Begin(new BaselineBeginMsg { BaselineId = 1, ChunkCount = 0, UncompressedSize = 10 }));
            Assert.False(ra.Begin(new BaselineBeginMsg { BaselineId = 1, ChunkCount = 257, UncompressedSize = 10 }));
            Assert.False(ra.Begin(new BaselineBeginMsg { BaselineId = 1, ChunkCount = 1, UncompressedSize = ProtocolConstants.MaxBaselineBytes + 1 }));
            Assert.False(ra.Begin(new BaselineBeginMsg { BaselineId = 1, ChunkCount = 1, UncompressedSize = 10, Compressed = true }));
            Assert.True(ra.Begin(new BaselineBeginMsg { BaselineId = 4, ChunkCount = 1, UncompressedSize = 3, Crc32 = Crc32.Compute(new byte[] { 1, 2, 3 }) }));
            Assert.False(ra.AddChunk(new BaselineChunkMsg { BaselineId = 5, Index = 0, Data = new byte[] { 1, 2, 3 } }));
            Assert.False(ra.AddChunk(new BaselineChunkMsg { BaselineId = 4, Index = 3, Data = new byte[] { 1, 2, 3 } }));
            Assert.False(ra.MarkEnd(new BaselineEndMsg { BaselineId = 5 }));
            Assert.True(ra.AddChunk(new BaselineChunkMsg { BaselineId = 4, Index = 0, Data = new byte[] { 1, 2, 3 } }));
            Assert.True(ra.MarkEnd(new BaselineEndMsg { BaselineId = 4 }));
            Assert.Equal(new byte[] { 1, 2, 3 }, ra.TryAssemble(out _));
        }

        [Fact]
        public void Empty_Baseline_Splits_Into_One_Empty_Chunk_And_RoundTrips()
        {
            var chunks = BaselineReassembler.Split(Array.Empty<byte>(), out var count);
            Assert.Equal((ushort)1, count);
            var ra = new BaselineReassembler();
            Assert.True(ra.Begin(new BaselineBeginMsg { BaselineId = 1, ChunkCount = 1, UncompressedSize = 0, Crc32 = Crc32.Compute(Array.Empty<byte>()) }));
            Assert.True(ra.AddChunk(new BaselineChunkMsg { BaselineId = 1, Index = 0, Data = chunks[0] }));
            ra.MarkEnd(new BaselineEndMsg { BaselineId = 1 });
            Assert.Empty(ra.TryAssemble(out _));
        }
    }
}
