using System.Linq;
using InariOnline.Core.GameBuild;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using InariOnline.Mod;
using Xunit;

namespace InariOnline.Tests
{
    public class SessionFlowTests
    {
        [Fact]
        public void ProductVersionIsSeparateFromTheV27WireCompatibilityVersion()
        {
            Assert.Equal("0.1.1", PluginInfo.Version);
            Assert.Equal("0.1.1", GameBuildCatalog.ProductVersion);
            Assert.Equal("0.1.0", GameBuildCatalog.WireCompatibleVersion);
            Assert.True(GameBuildCatalog.IsWireCompatibleVersion("0.1.0"));
            Assert.False(GameBuildCatalog.IsWireCompatibleVersion(GameBuildCatalog.ProductVersion));
            Assert.Equal(GameBuildCatalog.WireCompatibleVersion, GameBuildCatalog.ModVersion);
            Assert.Equal(GameBuildCatalog.WireCompatibleVersion, new HostOptions().ModVersion);
            Assert.Equal(GameBuildCatalog.WireCompatibleVersion, new ClientOptions().ModVersion);
        }

        [Fact]
        public void CurrentProductClientJoinsAndPlaysARegularCampaignUsingTheOldWireVersion()
        {
            using var harness = new SessionHarness();
            var client = harness.AddClient(1);
            Assert.Equal(SessionState.Lobby, client.Session.State);
            Assert.Equal(1, harness.Host.JoinedPlayerCount);
            harness.Host.Options.BuildStorySync = () => new StorySyncMsg { Scene = "Forest_01" };
            Assert.True(harness.Host.BeginLoad("Forest_01"));
            harness.TickAll(0.05f, 4);
            Assert.Equal(SessionState.InGame, client.Session.State);
            Assert.False(client.Session.IsBossChallenge);
        }

        [Fact]
        public void CurrentHostAcceptsAnAlpha010ClientAndKeepsBossChallengeCapabilityOptional()
        {
            using var harness = new SessionHarness();
            var client = harness.AddClient(1, options =>
            {
                options.SupportsBossChallenge = false;
            });

            Assert.Equal(SessionState.Lobby, client.Session.State);
            Assert.False(harness.Host.CanBeginBossChallenge());
            harness.Host.Options.BuildStorySync = () => new StorySyncMsg { Scene = "Forest_01" };
            Assert.True(harness.Host.BeginLoad("Forest_01"));
            harness.TickAll(0.05f, 4);
            Assert.Equal(SessionState.InGame, client.Session.State);
            Assert.False(client.Session.IsBossChallenge);
        }

        [Theory]
        [InlineData(null)]
        [InlineData((byte)0)]
        [InlineData((byte)1)]
        [InlineData((byte)5)]
        public void DefaultOrInvalidHostOptionsUseFourSlots(byte? configuredCapacity)
        {
            var network = new InMemoryPacketNetwork();
            var options = configuredCapacity.HasValue ? new HostOptions { MaxPlayers = configuredCapacity.Value } : null;
            var host = new HostSession(network.Host, new StubHostGame(), options);
            Assert.Equal(4, new SessionRules().MaxPlayers);
            Assert.Equal(4, host.Options.MaxPlayers);
            Assert.Equal(4, host.Rules.MaxPlayers);
            Assert.True(ProtocolValidation.IsValidRules(host.Rules));
            host.Dispose();
        }

        [Theory]
        [InlineData((byte)1, false)]
        [InlineData((byte)2, true)]
        [InlineData((byte)3, true)]
        [InlineData((byte)4, true)]
        [InlineData((byte)5, false)]
        public void RulesValidateRoomCapacity(byte capacity, bool valid)
        {
            Assert.Equal(valid, ProtocolValidation.IsValidRules(new SessionRules { MaxPlayers = capacity }));
        }

        [Fact]
        public void Join_With_Valid_Request_Enters_Lobby_And_Carries_Rules_And_Token()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            Assert.Equal(SessionState.Lobby, c.Session.State);
            Assert.Equal((byte)1, c.Session.LocalPlayerId);
            Assert.Equal(new byte[] { 1 }, h.HostGame.Joined.ToArray());
            Assert.Equal(16, c.Session.RejoinToken.Length);
            Assert.Equal(DeathMode.RespawnAtLastRespawnPoint, c.Session.Rules.DeathMode);
            Assert.True(c.Session.Rules.CatchUpEnabled);
            Assert.False(c.Session.Rules.ForceTeleportEnabled);
            Assert.Equal(3, c.Session.Rules.CatchUpPerHourLimit);
            Assert.False(c.Session.Rules.BalanceEnabled);
            Assert.Equal(1, h.Host.JoinedPlayerCount);
        }

        [Fact]
        public void Join_With_Wrong_Protocol_Mod_Or_Build_Is_Rejected_With_Reason()
        {
            using (var h = new SessionHarness())
            {
                Assert.Equal(GameBuildCatalog.ProtocolVersion, h.Host.Options.ProtocolVersion);
                var c = h.AddClient(1, o => o.ProtocolVersion = GameBuildCatalog.ProtocolVersion - 1);
                Assert.Equal(SessionState.Closed, c.Session.State);
                Assert.Contains("VersionMismatch", c.Game.Ended.Single().Message);
                Assert.Empty(h.HostGame.Joined);
                Assert.Equal(0, h.Host.JoinedPlayerCount);
            }
            using (var h = new SessionHarness())
            {
                var c = h.AddClient(1, o => o.ModVersion = "9.9.9");
                Assert.Equal(SessionState.Closed, c.Session.State);
                Assert.Contains("VersionMismatch", c.Game.Ended.Single().Message);
            }
            using (var h = new SessionHarness())
            {
                var c = h.AddClient(1, o => o.GameBuildHash = 0xDEADBEEF);
                Assert.Equal(SessionState.Closed, c.Session.State);
                Assert.Contains("GameBuildMismatch", c.Game.Ended.Single().Message);
            }
        }

        [Fact]
        public void Full_Room_Rejects_Third_Player_With_LobbyFull()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c1 = h.AddClient(1);
            Assert.Equal(SessionState.Lobby, c1.Session.State);
            var c2 = h.AddClient(2);
            Assert.Equal(SessionState.Closed, c2.Session.State);
            Assert.Contains("LobbyFull", c2.Game.Ended.Single().Message);
            Assert.Equal(1, h.Host.JoinedPlayerCount);
            Assert.Equal(SessionState.Lobby, c1.Session.State);
        }

        [Fact]
        public void Full_Flow_Load_Baseline_Input_Snapshot()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.Network.DeliverAll();
            Assert.True(h.Host.TryGetPeer(1, out var peer));
            Assert.True(peer.Ready);

            Assert.True(h.Host.BeginLoad("Forest_01"));
            Assert.Equal(SessionState.Loading, h.Host.State);
            h.Network.DeliverAll();
            // 客人收到 BeginLoad → 加载 → LoadComplete → 房主自动 StartSession → StartSession + 基线
            Assert.Equal(SessionState.InGame, h.Host.State);
            Assert.Equal(SessionState.InGame, c.Session.State);
            Assert.Equal(new[] { "Forest_01" }, c.Game.LoadedScenes.ToArray());
            Assert.Equal(1, h.HostGame.SessionStarts);
            Assert.Single(c.Game.Baselines);
            Assert.Equal(h.HostGame.Baseline, c.Game.Baselines[0]);
            Assert.Equal(1, c.Session.BaselinesApplied);
            Assert.Equal("", c.Session.LastBaselineError);

            // 客人输入：按住右 + 跳
            c.Game.NextInput = new InputSample { MoveX = 32767, Buttons = InputButtons.Jump };
            h.TickAll(1f / 60f, 12);

            Assert.True(c.Session.InputFramesSent >= 10);
            Assert.NotEmpty(h.HostGame.Applied);
            Assert.All(h.HostGame.Applied, a => Assert.Equal((byte)1, a.Player));
            Assert.Contains(h.HostGame.Applied, a => a.Sample.MoveX == 32767 && (a.Sample.Buttons & InputButtons.Jump) != 0);
            Assert.True(h.Host.InputTicksApplied >= 10);
            Assert.True(h.HostGame.Ticks >= 10);

            // 快照：20Hz（每 3 tick 一次）
            Assert.InRange(h.Host.SnapshotsSent, 3, 5);
            Assert.Equal(h.Host.SnapshotsSent, c.Session.SnapshotsReceived);
            Assert.NotEmpty(c.Game.Snapshots);
            var last = c.Game.Snapshots.Last();
            Assert.Equal(2, last.Players.Length); // P0 房主 + P1 客人
            Assert.Equal(3, last.Entities.Length);
            Assert.True(last.LastProcessedInputSeq > 0);
            Assert.Equal(last.LastProcessedInputSeq, c.Session.LastProcessedInputSeq);
            Assert.Equal(h.Host.HostTick, last.Tick);
            // 客人 P1 的 X 坐标随输入前进
            Assert.True(last.Players.Single(p => p.PlayerId == 1).PosX > 0.5f);
            Assert.Equal((byte)0, last.Players.Single(p => p.PlayerId == 0).PlayerId);
        }

        [Fact]
        public void Input_Stops_Repeating_After_Stale_And_Falls_Back_To_Neutral()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.StartGame();
            c.Game.NextInput = new InputSample { MoveX = 32767 };
            h.TickAll(1f / 60f, 6);
            Assert.Contains(h.HostGame.Applied, a => a.Sample.MoveX == 32767);

            // 只推进房主时钟（客人不再发输入）：先重复上一帧，超过 250ms 后回退中性
            int appliedBefore = h.HostGame.Applied.Count;
            for (int i = 0; i < 24; i++) h.Host.Tick(1f / 60f);
            var tail = h.HostGame.Applied.Skip(appliedBefore).ToList();
            Assert.NotEmpty(tail);
            Assert.Contains(tail, a => a.Sample.MoveX == 32767); // 早期重复
            Assert.Equal(0, tail.Last().Sample.MoveX);             // 最终中性
            Assert.Equal(0, tail.Last().Sample.Buttons);
        }

        [Fact]
        public void Stale_Snapshot_Sequence_Is_Dropped_By_Client()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.StartGame();
            h.TickAll(1f / 60f, 6);
            long before = c.Session.SnapshotsReceived;
            var old = new Snapshot { RoundId = h.Host.RoundId, Tick = 1, Seq = 1, Players = new[] { new PlayerSnapshot { PlayerId = 0 } } }.Encode();
            c.Endpoint.InjectFromHost(PacketChannel.Snapshots, old);
            Assert.Equal(before, c.Session.SnapshotsReceived);
            Assert.Equal(1, c.Session.SnapshotsDroppedStale);
            // 更新的序号仍被接受
            var newer = new Snapshot { RoundId = h.Host.RoundId, Tick = 999, Seq = (ushort)(c.Session.LastSnapshotSeq + 1), Players = new[] { new PlayerSnapshot { PlayerId = 0 } } }.Encode();
            c.Endpoint.InjectFromHost(PacketChannel.Snapshots, newer);
            Assert.Equal(before + 1, c.Session.SnapshotsReceived);
        }

        [Fact]
        public void Host_Events_Spawns_Despawns_Reach_Client_With_Auto_EventId()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.StartGame();

            h.Host.BroadcastEvent(new GameEventMsg { Type = 7, EntityId = 100, SourcePlayerId = 0, Tick = 1, Payload = new byte[] { 1, 2, 3 } });
            h.Host.BroadcastEvent(new GameEventMsg { Type = 8, EntityId = 101, SourcePlayerId = 1, Tick = 2, Payload = new byte[0] });
            h.Host.BroadcastSpawn(new EntitySpawnMsg { EntityId = 500, Archetype = 10, PrefabKey = "Enemies/Guard_A", OwnerPlayerId = 0, SceneId = "Forest_01", SpawnTick = 2, InitialState = new byte[] { 9 } });
            h.Host.BroadcastDespawn(new EntityDespawnMsg { EntityId = 500, Reason = 1 });
            h.Network.DeliverAll();

            Assert.Equal(2, c.Game.Events.Count);
            Assert.Equal(1u, c.Game.Events[0].EventId);
            Assert.Equal(2u, c.Game.Events[1].EventId);
            Assert.Equal(new byte[] { 1, 2, 3 }, c.Game.Events[0].Payload);
            Assert.Single(c.Game.Spawns);
            Assert.Equal("Enemies/Guard_A", c.Game.Spawns[0].PrefabKey);
            Assert.Single(c.Game.Despawns);
            Assert.Equal(500u, c.Game.Despawns[0].EntityId);
        }

        [Fact]
        public void StateSyncRequest_When_Snapshots_Stop_Triggers_Baseline_Refresh()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.StartGame();
            long baseBefore = c.Session.BaselinesApplied;

            // 房主不再 tick（快照中断），只推进客户端 0.7s；客人应发出 StateSyncRequest，房主回基线
            for (int i = 0; i < 42; i++) { c.Session.Tick(1f / 60f); h.Network.DeliverAll(); }
            Assert.True(c.Session.StateSyncRequests >= 1);
            Assert.True(c.Session.BaselinesApplied > baseBefore);
            Assert.Equal(h.HostGame.Baseline, c.Game.Baselines.Last());

            // 冷却时间内不重复请求
            long req1 = c.Session.StateSyncRequests;
            for (int i = 0; i < 60; i++) { c.Session.Tick(1f / 60f); h.Network.DeliverAll(); }
            Assert.Equal(req1, c.Session.StateSyncRequests);
        }

        [Fact]
        public void Join_During_InGame_Is_Accepted_As_LateJoin_With_StartSession_And_Baseline()
        {
            using var h = new SessionHarness(maxPlayers: 3);
            var c1 = h.AddClient(1);
            c1.Session.SetReady(true);
            h.StartGame();
            var c2 = h.AddClient(2);
            // 迟到加入：JoinAccepted → StartSession（直接进入 InGame 会话）→ 基线
            Assert.Equal(SessionState.InGame, c2.Session.State);
            Assert.Equal((byte)2, c2.Session.LocalPlayerId);
            Assert.NotEqual(0u, c1.Session.RoundId);
            Assert.Equal(c1.Session.RoundId, c2.Session.RoundId);
            Assert.Equal(2, h.Host.JoinedPlayerCount);
            Assert.NotEmpty(c2.Game.Baselines);
            Assert.Equal(h.HostGame.Baseline, c2.Game.Baselines[0]);
        }

        [Fact]
        public void Load_Failure_On_Client_Kicks_It_And_Continues_With_Loaded_Players()
        {
            using var h = new SessionHarness(maxPlayers: 3);
            var c1 = h.AddClient(1);
            var c2 = h.AddClient(2);
            c1.Session.SetReady(true);
            c2.Session.SetReady(true);
            h.Network.DeliverAll();

            c2.Game.FailNextLoad = true;
            h.Host.BeginLoad("Boss_01");
            h.Network.DeliverAll();

            Assert.Equal(SessionState.InGame, h.Host.State);
            Assert.Equal(SessionState.InGame, c1.Session.State);
            Assert.Equal(SessionState.Closed, c2.Session.State);
            Assert.Equal(DisconnectReasonCode.Kicked, c2.Game.Ended.Single().Reason);
            Assert.Contains("load failed", c2.Game.Ended.Single().Message);
            Assert.Equal(1, h.Host.JoinedPlayerCount);
            Assert.Contains(h.HostGame.Left, l => l.Player == 2 && l.Reason == DisconnectReasonCode.Kicked);
        }

        [Fact]
        public void Host_Kick_Delivers_Reason_And_Removes_Player()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.StartGame();
            h.Host.Kick(1, "test kick");
            h.Network.DeliverAll();
            Assert.Equal(SessionState.Closed, c.Session.State);
            Assert.Equal(DisconnectReasonCode.Kicked, c.Game.Ended.Single().Reason);
            Assert.Contains("test kick", c.Game.Ended.Single().Message);
            Assert.Equal(0, h.Host.JoinedPlayerCount);
            Assert.Contains(h.HostGame.Left, l => l.Player == 1 && l.Reason == DisconnectReasonCode.Kicked);
        }

        [Fact]
        public void Host_EndSession_Notifies_Client_With_SessionEnded()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.StartGame();
            h.Host.EndSession("bye");
            h.Network.DeliverAll();
            Assert.Equal(SessionState.Closed, h.Host.State);
            Assert.Equal(SessionState.Closed, c.Session.State);
            Assert.Equal(DisconnectReasonCode.SessionEnded, c.Game.Ended.Single().Reason);
            Assert.Equal("bye", c.Game.Ended.Single().Message);
        }

        [Fact]
        public void Client_Leave_Notifies_Host_PlayerLeft()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.StartGame();
            c.Session.Leave();
            h.Network.DeliverAll();
            Assert.Equal(SessionState.Closed, c.Session.State);
            Assert.Equal(0, h.Host.JoinedPlayerCount);
            Assert.Contains(h.HostGame.Left, l => l.Player == 1 && l.Reason == DisconnectReasonCode.LocalClosed);
        }

        [Fact]
        public void Snapshot_Is_Trimmed_To_Byte_Budget_When_Too_Many_Entities()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.StartGame();
            h.HostGame.Entities.Clear();
            for (uint i = 0; i < 80; i++)
                h.HostGame.Entities.Add(new EntitySnapshot { EntityId = i + 1, Archetype = 10, PosX = i, PosY = i, Extra = new byte[40] });
            h.TickAll(1f / 60f, 3);
            Assert.NotEmpty(c.Game.Snapshots);
            Assert.InRange(c.Game.Snapshots.Last().Entities.Length, 1, 30);
        }

        [Fact]
        public void Wrong_Channel_Or_Garbage_Packets_Are_Ignored_Without_Exceptions()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.StartGame();
            long invalidBefore = h.Host.InvalidPackets;
            c.Endpoint.Send(0, PacketChannel.Input, PacketDelivery.UnreliableSequenced, new byte[] { (byte)MsgId.InputFrame, 0xFF, 0xFF });
            c.Endpoint.Send(0, PacketChannel.Control, PacketDelivery.ReliableOrdered, new byte[] { 0xEE, 1, 2, 3 });
            c.Endpoint.Send(0, PacketChannel.Snapshots, PacketDelivery.UnreliableSequenced, new byte[5]);
            h.Network.DeliverAll();
            Assert.True(h.Host.InvalidPackets > invalidBefore);
            Assert.Equal(SessionState.InGame, h.Host.State);
            Assert.Equal(SessionState.InGame, c.Session.State);
        }
    }
}
