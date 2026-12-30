using System;
using System.Collections.Generic;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using Xunit;

namespace InariOnline.Tests
{
    public class HardeningTests
    {
        [Fact]
        public void Host_RateLimits_Chat_Input_BaselineRequests_And_Counts_Drops()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.Network.DeliverAll();
            h.StartGame("RateScene");

            int chats = 0;
            h.Host.ChatSendRequested += (pid, msg) => chats++;
            byte[] chatBytes = new ChatSendMsg { Text = "hello" }.Encode();
            // 控制通道容量 60，留言限频 10 令牌；同一时刻连发 40 条留言只允许 10 条
            for (int i = 0; i < 40; i++) c.Session.SendControl(chatBytes);
            h.Network.DeliverAll();
            Assert.Equal(10, chats);
            Assert.True(h.Host.RateLimitedPackets >= 30);

            long before = h.Host.RateLimitedPackets;
            for (int i = 0; i < 300; i++)
            {
                var frame = new InputFrame { Seq = (ushort)(i + 1), ClientTick = (ushort)i, Samples = new[] { new InputSample { Seq = (ushort)(i + 1), MoveX = 10 } } };
                c.Endpoint.Send(0, PacketChannel.Input, PacketDelivery.UnreliableSequenced, frame.Encode());
            }
            h.Network.DeliverAll();
            h.Host.Tick(1f / 60f);
            Assert.True(h.Host.RateLimitedPackets >= before + 100);
            Assert.Equal(SessionState.InGame, h.Host.State);

            // 基线请求 1 次/5 秒：同一时刻连发两条只触发一次基线发送
            int baselineSends = 0;
            h.Host.BaselineSent += (pid, reason) => baselineSends++;
            long beforeBase = h.Host.RateLimitedPackets;
            var req = new byte[] { (byte)MsgId.StateSyncRequest };
            c.Endpoint.Send(0, PacketChannel.Control, PacketDelivery.ReliableOrdered, req);
            c.Endpoint.Send(0, PacketChannel.Control, PacketDelivery.ReliableOrdered, req);
            h.Network.DeliverAll();
            Assert.Equal(1, baselineSends);
            Assert.True(h.Host.RateLimitedPackets > beforeBase);
        }

        [Fact]
        public void Host_Rejects_NonFinite_And_Clamps_Client_State_And_Combat()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.Network.DeliverAll();
            h.StartGame("FiniteScene");

            int avatars = 0; AvatarStateMsg lastAvatar = null;
            h.Host.AvatarStateReceived += (pid, msg) => { avatars++; lastAvatar = msg; };
            uint round = c.Session.RoundId;
            c.Session.SendAvatarState(new AvatarStateMsg { PlayerId = 1, Seq = 1, Flags = 1, SceneHash = 1, PosX = float.NaN, PosY = 0f, RoundId = round }.Encode());
            h.Network.DeliverAll();
            Assert.Equal(0, avatars);
            Assert.True(h.Host.InvalidPackets >= 1);

            // 合法坐标但超大：被钳制到 ±100000
            c.Session.SendAvatarState(new AvatarStateMsg { PlayerId = 1, Seq = 2, Flags = 1, SceneHash = 1, PosX = 1e9f, PosY = -1e9f, VelX = float.PositiveInfinity, RoundId = round }.Encode());
            h.Network.DeliverAll();
            Assert.Equal(0, avatars); // VelX 非有限 → 拒绝
            c.Session.SendAvatarState(new AvatarStateMsg { PlayerId = 1, Seq = 3, Flags = 1, SceneHash = 1, PosX = 1e9f, PosY = -1e9f, VelX = 1e9f, VelY = 0f, RoundId = round }.Encode());
            h.Network.DeliverAll();
            Assert.Equal(1, avatars);
            Assert.NotNull(lastAvatar);
            Assert.Equal(100000f, lastAvatar.PosX);
            Assert.Equal(-100000f, lastAvatar.PosY);
            Assert.Equal(10000f, lastAvatar.VelX);

            CombatAttackMsg got = null;
            h.Host.CombatAttackReceived += (pid, msg) => got = msg;
            h.Host.SetCombatScene(42);
            CombatSyncTests.ReportPose(h, c, 42, x: 0f, y: 0f);
            c.Session.SendControl(new CombatAttackMsg { X = float.NaN, Y = 0f, Damage = 5f, AttackType = 2 }.Encode());
            h.Network.DeliverAll();
            Assert.Null(got);
            Assert.False(c.Session.SendCombatAttack(42, new CombatAttackMsg { X = 1e9f, Damage = 99999999f, AttackType = 2 }));
            Assert.True(c.Session.SendCombatAttack(42, new CombatAttackMsg { Shape = 1, Damage = 99999999f, AttackType = 2, P3 = 2f, P4 = 2f }));
            h.Network.DeliverAll();
            Assert.NotNull(got);
            Assert.Equal(0f, got.X);
            Assert.Equal(30f, got.Damage);
        }

        [Fact]
        public void Protocol_Decoders_Survive_Random_Mutations_Without_Throwing()
        {
            var samples = new List<(string Name, byte[] Data, Func<byte[], bool> Decode)>();
            void AddMsg(string name, byte[] bytes, Func<PacketReader, (bool, object)> fn)
            {
                AddRaw(name, bytes, data => { var r = new PacketReader(data, 1, data.Length - 1); var (ok, _) = fn(r); return ok; });
            }
            void AddRaw(string name, byte[] bytes, Func<byte[], bool> decode) => samples.Add((name, bytes, decode));

            AddMsg("JoinRequest", new JoinRequestMsg { ModVersion = "0.1.0", GameBuildHash = 7, ClientNonce = 9, PreferredSlot = 1, PasswordProof = new byte[8] }.Encode(), r => (JoinRequestMsg.TryDecode(r, out var m), m));
            AddMsg("JoinAccepted", new JoinAcceptedMsg { PlayerId = 1, Slot = 1, HostTick = 3, RejoinToken = new byte[16], Rules = new SessionRules() }.Encode(), r => (JoinAcceptedMsg.TryDecode(r, out var m), m));
            AddMsg("BeginLoad", new BeginLoadMsg { SceneId = "SceneX", Mode = 1 }.Encode(), r => (BeginLoadMsg.TryDecode(r, out var m), m));
            AddMsg("StartSession", new StartSessionMsg { StartHostTick = 1, RoundId = 2, CombatRound = 3, CombatConnection = 4, Rules = new SessionRules() }.Encode(), r => (StartSessionMsg.TryDecode(r, out var m), m));
            AddMsg("Snapshot", new Snapshot { Tick = 1, Seq = 2, SceneHash = 3, Players = new[] { new PlayerSnapshot { PlayerId = 0, PosX = 1, PosY = 2 } }, Entities = new[] { new EntitySnapshot { EntityId = 5, Archetype = 10, PosX = 3, PosY = 4, Extra = new byte[] { 1, 2, 3 } } } }.Encode(), r => (Snapshot.TryDecode(r, out var m), m));
            AddMsg("EntitySpawn", new EntitySpawnMsg { EntityId = 1, Archetype = 10, PrefabKey = "enemy", InitialState = new byte[] { 1 } }.Encode(), r => (EntitySpawnMsg.TryDecode(r, out var m), m));
            AddMsg("EntityDespawn", new EntityDespawnMsg { EntityId = 1, Reason = 1 }.Encode(), r => (EntityDespawnMsg.TryDecode(r, out var m), m));
            AddMsg("GameEvent", new GameEventMsg { EventId = 1, Type = 2, EntityId = 3, SourcePlayerId = 1, Tick = 4, Payload = new byte[] { 5 } }.Encode(), r => (GameEventMsg.TryDecode(r, out var m), m));
            AddMsg("GatherInvite", new GatherInviteMsg { InviteId = 1, Summoner = 0, RemainingMs = 15000 }.Encode(), r => (GatherInviteMsg.TryDecode(r, out var m), m));
            AddMsg("GatherResolved", new GatherResolvedMsg { InviteId = 1, Responder = 1, Accepted = true, Teleported = true, X = 1, Y = 2, Reason = 0, SceneName = "S" }.Encode(), r => (GatherResolvedMsg.TryDecode(r, out var m), m));
            AddMsg("RespawnActivated", new RespawnActivatedMsg { PlayerId = 1, Index = 2, X = 5, Y = 6, SceneName = "S", RoundId = 1, PoseSequence = 9, CheckpointId = "500:600" }.Encode(), r => (RespawnActivatedMsg.TryDecode(r, out var m), m));
            AddMsg("CatchUpState", new CatchUpStateMsg { SelfIndex = 1, ActiveIndex = 3, Gap = 2, RemainingUses = 3, ForceRemainingMs = 1000, Flags = 1, RoundId = 1 }.Encode(), r => (CatchUpStateMsg.TryDecode(r, out var m), m));
            AddMsg("CatchUpTeleport", new CatchUpTeleportMsg { X = 1, Y = 2, Forced = 0, SceneName = "S", RoundId = 1, ReservationId = 3, CheckpointId = "100:200" }.Encode(), r => (CatchUpTeleportMsg.TryDecode(r, out var m), m));
            AddMsg("CatchUpArrival", new CatchUpArrivalMsg { RoundId = 1, ReservationId = 3, Landed = true, AvatarSequence = 9 }.Encode(), r => (CatchUpArrivalMsg.TryDecode(r, out var m), m));
            AddMsg("DeathState", new DeathStateMsg { RoundId = 1, DeathId = 3, State = TeamPlayerObservation.WaitingRespawn }.Encode(), r => (DeathStateMsg.TryDecode(r, out var m), m));
            AddMsg("TeamRespawn", new TeamRespawnMsg { RoundId = 1, Generation = 1, DeathId = 3 }.Encode(), r => (TeamRespawnMsg.TryDecode(r, out var m), m));
            AddMsg("RulesUpdate", new RulesUpdateMsg { Rules = new SessionRules() }.Encode(), r => (RulesUpdateMsg.TryDecode(r, out var m), m));
            AddMsg("CombatAttack", new CombatAttackMsg { Shape = 1, X = 1, Y = 2, Damage = 3, Facing = 1, AttackType = 2, P1 = 0.1f, P3 = 2f }.Encode(), r => (CombatAttackMsg.TryDecode(r, out var m), m));
            AddMsg("PlayerHurt", new PlayerHurtMsg { Damage = 5, KnockbackPower = 2, KnockbackDuration = 0.2f, DirectionX = -1, SourceX = 9, SourceY = 8, AttackType = 11 }.Encode(), r => (PlayerHurtMsg.TryDecode(r, out var m), m));
            AddMsg("CombatScene", new CombatSceneMsg { Round = 1, Connection = 2, SceneHash = 3, Visit = 4 }.Encode(), r => (CombatSceneMsg.TryDecode(r, out var m), m));
            AddMsg("AvatarState", new AvatarStateMsg { PlayerId = 1, Seq = 2, Flags = 1, SceneHash = 3, SceneName = "S", PosX = 1, PosY = 2, Hp = 5, Stamina = 6, RoundId = 1, CombatRound = 2, CombatConnection = 3, CombatVisit = 4, CombatTimeMs = 5 }.Encode(), r => (AvatarStateMsg.TryDecode(r, out var m), m));
            AddMsg("ChatBroadcast", new ChatBroadcastMsg { Sender = 1, Text = "hello" }.Encode(), r => (ChatBroadcastMsg.TryDecode(r, out var m), m));
            AddMsg("ChatSend", new ChatSendMsg { Text = "hello" }.Encode(), r => (ChatSendMsg.TryDecode(r, out var m), m));
            AddRaw("VoicePacket", new VoicePacket { Kind = 1, Flags = 1, Sender = 1, StreamId = 1, FrameId = 5, Seq = 1, FragIndex = 0, FragCount = 2, Payload = new byte[16] }.Encode(), d => VoicePacket.TryDecode(d, 0, d.Length, out _));

            var rnd = new Random(20261229);
            int mutations = 0;
            foreach (var s in samples)
            {
                // 每条样例跑 1000 次变异
                for (int i = 0; i < 1000; i++)
                {
                    byte[] data;
                    int op = rnd.Next(5);
                    if (op == 0)
                    {
                        int len = rnd.Next(0, Math.Max(1, s.Data.Length));
                        data = new byte[len];
                        Buffer.BlockCopy(s.Data, 0, data, 0, len);
                    }
                    else if (op == 1)
                    {
                        data = (byte[])s.Data.Clone();
                        if (data.Length > 0) data[rnd.Next(data.Length)] ^= (byte)(1 << rnd.Next(8));
                    }
                    else if (op == 2)
                    {
                        int extra = rnd.Next(1, 33);
                        data = new byte[s.Data.Length + extra];
                        Buffer.BlockCopy(s.Data, 0, data, 0, s.Data.Length);
                        for (int j = s.Data.Length; j < data.Length; j++) data[j] = (byte)rnd.Next(256);
                    }
                    else if (op == 3 && s.Data.Length > 0)
                    {
                        data = (byte[])s.Data.Clone();
                        data[rnd.Next(data.Length)] = 0xFF;
                    }
                    else
                    {
                        data = new byte[rnd.Next(0, 65)];
                        rnd.NextBytes(data);
                    }
                    try
                    {
                        s.Decode(data);
                    }
                    catch (Exception ex)
                    {
                        Assert.Fail($"{s.Name} mutation op={op} threw {ex.GetType().Name}: {ex.Message}");
                    }
                    mutations++;
                }
            }
            Assert.True(mutations >= 20000);
        }

        [Fact]
        public void Sessions_Survive_Random_Hostile_Packets_On_All_Channels()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.Network.DeliverAll();
            h.StartGame("FuzzScene");

            var rnd = new Random(4242);
            for (int i = 0; i < 1500; i++)
            {
                var channel = (PacketChannel)rnd.Next(0, 8); // 含未知通道 7
                var data = new byte[rnd.Next(1, 280)];
                rnd.NextBytes(data);
                try
                {
                    c.Endpoint.Send(0, channel, PacketDelivery.UnreliableSequenced, data);
                    if ((i & 15) == 0)
                    {
                        h.Network.DeliverAll();
                        h.Host.Tick(1f / 60f);
                    }
                    // 模拟恶意房主/损坏链路向客人注入随机包：不得抛异常
                    if ((i & 7) == 0)
                    {
                        var inbound = new byte[rnd.Next(1, 280)];
                        rnd.NextBytes(inbound);
                        c.Endpoint.InjectFromHost((PacketChannel)rnd.Next(0, 8), inbound);
                    }
                }
                catch (Exception ex)
                {
                    Assert.Fail($"fuzz packet #{i} ch={channel} threw {ex.GetType().Name}: {ex.Message}");
                }
            }
            h.Network.DeliverAll();
            h.Host.Tick(1f / 60f);
            Assert.NotNull(h.HostGame);
            Assert.True(h.Host.UnknownPackets + h.Host.InvalidPackets + h.Host.RateLimitedPackets > 0);
        }
    }
}
