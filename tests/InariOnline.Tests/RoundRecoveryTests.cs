using System;
using System.Collections.Generic;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class RoundRecoveryTests
    {
        private const string Scene = "Forest_01";

        [Fact]
        public void StoryArrivesDuringLoadAndAllGuestsMustFinishBeforeStart()
        {
            using var h = new SessionHarness(maxPlayers: 4);
            h.Host.Options.BuildStorySync = () => new StorySyncMsg { Scene = Scene };
            var first = h.AddClient(1);
            var second = h.AddClient(2);
            second.Game.LoadState = ClientLoadState.Pending;
            second.Session.SetReady(true);
            Assert.True(h.Host.BeginLoad(Scene));
            h.TickAll(0.1f, 10);
            Assert.Equal(SessionState.Loading, h.Host.State);
            Assert.Equal(h.Host.RoundId, Assert.Single(second.Game.Stories).RoundId);
            Assert.Empty(second.Game.Baselines);
            Assert.Equal(0, h.HostGame.SessionStarts);

            h.Host.HostSceneReady = false;
            second.Game.LoadState = ClientLoadState.Ready;
            h.TickAll(0.1f, 1);
            Assert.Equal(SessionState.Loading, h.Host.State);
            h.Host.HostSceneReady = true;
            h.TickAll(0.1f, 1);
            Assert.Equal(1, h.HostGame.SessionStarts);
            Assert.Equal(SessionState.InGame, first.Session.State);
            Assert.Equal(h.Host.RoundId, second.Session.RoundId);

            var late = h.AddClient(3);
            Assert.Equal(SessionState.InGame, late.Session.State);
            Assert.Equal(h.Host.RoundId, late.Session.RoundId);
            Assert.Equal(h.Host.RoundId, Assert.Single(late.Game.Stories).RoundId);
            Assert.Empty(late.Game.LoadedScenes);
        }

        [Theory]
        [InlineData(ClientLoadState.EntryFailed, LoadFailure.EntryFailed)]
        [InlineData(ClientLoadState.InvalidScene, LoadFailure.InvalidScene)]
        [InlineData(ClientLoadState.Cancelled, LoadFailure.Cancelled)]
        public void FailedEntryReturnsGuestToRoomAndAllowsSameSceneNextRound(ClientLoadState outcome, LoadFailure reason)
        {
            using var h = new SessionHarness();
            var c = h.AddClient(1);
            c.Game.LoadState = ClientLoadState.Pending;
            ReturnToLobbyMsg returned = null;
            c.Session.ReturnedToLobbyReceived += msg => returned = msg;
            Assert.True(h.Host.BeginLoad(Scene));
            uint failedRound = h.Host.RoundId;
            h.TickAll(0.25f, 2);
            Assert.Equal(SessionState.Loading, c.Session.State);
            c.Game.LoadState = outcome;
            h.TickAll(0.25f, 1);
            Assert.Equal(SessionState.Lobby, c.Session.State);
            Assert.Equal(SessionState.Lobby, h.Host.State);
            Assert.Equal(RoundEndReason.LoadFailed, returned.Code);
            Assert.Equal(failedRound, returned.RoundId);
            Assert.Equal(reason, c.Session.LastLoadFailure);
            Assert.Equal(1, c.Game.RoundEnds);
            Assert.Equal(0, h.HostGame.SessionStarts);
            Assert.Empty(c.Game.Ended);

            c.Game.LoadState = ClientLoadState.Ready;
            h.StartGame(Scene);
            Assert.NotEqual(failedRound, c.Session.RoundId);
            Assert.Equal(LoadFailure.None, c.Session.LastLoadFailure);
        }

        [Fact]
        public void LeavingWhileLoadingCancelsTheAttemptAndHostCanStartAgain()
        {
            using var h = new SessionHarness();
            var c = h.AddClient(1);
            c.Game.LoadState = ClientLoadState.Pending;
            Assert.True(h.Host.BeginLoad(Scene));
            uint abandoned = h.Host.RoundId;
            h.Network.DeliverAll();
            c.Session.Leave();
            h.Network.DeliverAll();
            Assert.Equal(SessionState.Lobby, h.Host.State);
            Assert.Equal(SessionState.Closed, c.Session.State);
            Assert.Equal(0u, c.Session.RoundId);
            Assert.Equal(1, c.Game.RoundEnds);

            var replacement = h.AddClient(1);
            replacement.Game.LoadState = ClientLoadState.Pending;
            Assert.True(h.Host.BeginLoad(Scene));
            replacement.Session.SendControl(new LoadCompleteMsg { RoundId = abandoned, SceneId = Scene }.Encode());
            h.TickAll(0.1f, 1);
            Assert.Equal(SessionState.Loading, h.Host.State);
            replacement.Game.LoadState = ClientLoadState.Ready;
            h.TickAll(0.1f, 1);
            Assert.Equal(SessionState.InGame, h.Host.State);
        }

        [Fact]
        public void TitleReturnCancelsInFlightLoadAndAnOldReceiptCannotStartTheNextRound()
        {
            using var h = new SessionHarness();
            var guest = h.AddClient(1);
            guest.Game.LoadState = ClientLoadState.Pending;
            Assert.True(h.Host.BeginLoad(Scene));
            uint oldRound = h.Host.RoundId;
            h.Network.DeliverAll();
            Assert.True(h.Host.SuspendSessionToLobby("title ready"));
            h.Network.DeliverAll();
            Assert.Equal(1, guest.Game.RoundEnds);
            Assert.Equal(SessionState.Lobby, guest.Session.State);
            Assert.True(h.Host.BeginLoad(Scene));
            guest.Session.SendControl(new LoadCompleteMsg { RoundId = oldRound, SceneId = Scene }.Encode());
            h.TickAll(0.1f, 2);
            Assert.Equal(SessionState.Loading, h.Host.State);
            Assert.Equal(0, h.HostGame.SessionStarts);
            guest.Game.LoadState = ClientLoadState.Ready;
            h.TickAll(0.1f, 1);
            Assert.Equal(1, h.HostGame.SessionStarts);
        }

        [Fact]
        public void HostWaitsForTitleAfterLoadingAndIgnoresLateFramesFromTheOldRound()
        {
            using var h = new SessionHarness();
            var guest = h.AddClient(1);
            var sceneState = new HostRoundSceneState();
            Assert.False(sceneState.Observe(inGameScene: true, titleReady: false));
            h.StartGame(Scene);
            uint oldRound = h.Host.RoundId;
            Assert.False(sceneState.Observe(inGameScene: false, titleReady: false));
            Assert.True(sceneState.ExitPending);
            Assert.False(sceneState.Observe(inGameScene: true, titleReady: false));
            Assert.False(sceneState.ExitPending);
            for (int frame = 0; frame < 3; frame++) Assert.False(sceneState.Observe(inGameScene: false, titleReady: false));
            Assert.True(sceneState.ExitPending);
            Assert.True(sceneState.Observe(inGameScene: false, titleReady: true));
            Assert.True(h.Host.SuspendSessionToLobby("title ready"));
            Assert.False(sceneState.Observe(inGameScene: false, titleReady: true));
            Assert.False(h.Host.SuspendSessionToLobby("title ready"));
            h.Network.DeliverAll();
            Assert.Equal(0u, guest.Session.RoundId);

            var baselines = new[]
            {
                new BaselineBeginMsg { RoundId = oldRound, BaselineId = 20, ChunkCount = 1 }.Encode(),
                new BaselineChunkMsg { RoundId = oldRound, BaselineId = 20 }.Encode(),
                new BaselineEndMsg { RoundId = oldRound, BaselineId = 20 }.Encode()
            };
            var oldPackets = new (PacketChannel Channel, byte[] Payload)[]
            {
                (PacketChannel.Control, new BeginLoadMsg { RoundId = oldRound, SceneId = Scene }.Encode()),
                (PacketChannel.Control, new StartSessionMsg { RoundId = oldRound, CombatRound = oldRound, CombatConnection = 1 }.Encode()),
                (PacketChannel.Control, new ReturnToLobbyMsg { RoundId = oldRound }.Encode()),
                (PacketChannel.Control, new RulesUpdateMsg { RoundId = oldRound, Rules = new SessionRules { CatchUpEnabled = false } }.Encode()),
                (PacketChannel.Control, new CutsceneSyncMsg { RoundId = oldRound, Key = "Scene_A|id:intro", SyncId = 1 }.Encode()),
                (PacketChannel.Control, new CatchUpTeleportMsg { RoundId = oldRound, ReservationId = 1, SceneName = Scene }.Encode()),
                (PacketChannel.Control, new StorySyncMsg { RoundId = oldRound, Scene = Scene }.Encode()),
                (PacketChannel.Snapshots, new Snapshot { RoundId = oldRound, Seq = 800 }.Encode()),
                (PacketChannel.Events, new GameEventMsg { RoundId = oldRound, EventId = 4 }.Encode()),
                (PacketChannel.Events, new EntitySpawnMsg { RoundId = oldRound, EntityId = 5, SceneId = Scene }.Encode()),
                (PacketChannel.Events, new EntityDespawnMsg { RoundId = oldRound, EntityId = 5 }.Encode())
            };
            int receivedRules = 0, receivedCutscenes = 0, receivedTeleports = 0;
            guest.Session.RulesUpdated += _ => receivedRules++;
            guest.Session.CutsceneSyncReceived += _ => receivedCutscenes++;
            guest.Session.CatchUpTeleportReceived += _ => receivedTeleports++;
            foreach (var packet in oldPackets) guest.Endpoint.InjectFromHost(packet.Channel, packet.Payload);
            foreach (var baseline in baselines) guest.Endpoint.InjectFromHost(PacketChannel.Baseline, baseline);
            Assert.Equal(SessionState.Lobby, guest.Session.State);
            Assert.False(sceneState.Observe(inGameScene: true, titleReady: false));
            h.StartGame(Scene);
            foreach (var packet in oldPackets) guest.Endpoint.InjectFromHost(packet.Channel, packet.Payload);
            foreach (var baseline in baselines) guest.Endpoint.InjectFromHost(PacketChannel.Baseline, baseline);

            Assert.Equal(2, h.HostGame.SessionStarts);
            Assert.Equal(2, guest.Game.Baselines.Count);
            Assert.Empty(guest.Game.Snapshots);
            Assert.Empty(guest.Game.Stories);
            Assert.Empty(guest.Game.Events);
            Assert.Empty(guest.Game.Spawns);
            Assert.Empty(guest.Game.Despawns);
            Assert.Equal(1, guest.Game.RoundEnds);
            Assert.Equal(0, receivedRules + receivedCutscenes + receivedTeleports);
            Assert.True(guest.Session.Rules.CatchUpEnabled);
            Assert.Equal(SessionState.InGame, guest.Session.State);
            Assert.Equal(h.Host.RoundId, guest.Session.RoundId);
        }

        [Theory]
        [InlineData(MsgId.BaselineBegin, false, "request timed out")]
        [InlineData(MsgId.BaselineEnd, false, "reassembly timed out")]
        [InlineData(MsgId.BaselineChunk, false, "reassembly timed out")]
        [InlineData(MsgId.BaselineChunk, true, "crc mismatch")]
        public void BaselineRetriesDespiteHealthySnapshots(MsgId affected, bool corrupt, string error)
        {
            using var h = new SessionHarness();
            var guest = h.AddClient(1, o =>
            {
                o.BaselineTransferTimeoutSeconds = 0.75f;
                o.StateSyncRequestTimeoutSeconds = 1f;
            });
            h.Network.DropHostPacket = (channel, bytes) =>
            {
                if (channel != PacketChannel.Baseline || bytes[0] != (byte)affected) return false;
                if (!corrupt) return true;
                bytes[bytes.Length - 1] ^= 1;
                // Only one chunk per baseline is corrupted so that CRC cannot cancel the change.
                return false;
            };
            if (corrupt) h.HostGame.Baseline = new byte[10];
            h.StartGame(Scene);
            h.TickAll(0.25f, 12);
            Assert.NotEmpty(guest.Game.Snapshots);
            Assert.Empty(guest.Game.Baselines);
            Assert.Equal(1, guest.Session.StateSyncRequests);
            Assert.Contains(error, guest.Session.LastBaselineError);

            h.Network.DropHostPacket = null;
            h.TickAll(0.25f, 24);
            Assert.Equal(2, guest.Session.StateSyncRequests);
            Assert.Equal(h.HostGame.Baseline, Assert.Single(guest.Game.Baselines));
            Assert.Empty(guest.Session.LastBaselineError);
        }

        [Fact]
        public void OversizeBaselineHasAnObservableTerminalFailureAndCanRecoverOnAValidPush()
        {
            using var h = new SessionHarness();
            h.HostGame.Baseline = new byte[ProtocolConstants.MaxBaselineBytes + 1];
            var guest = h.AddClient(1, o => o.StateSyncMaxAttempts = 2);
            var failures = new List<string>();
            var sendErrors = new List<string>();
            guest.Session.BaselineRecoveryFailed += failures.Add;
            h.Host.BaselineSendFailed += (_, error) => sendErrors.Add(error);
            h.StartGame(Scene);
            h.TickAll(0.25f, 120);
            Assert.Equal(2, guest.Session.StateSyncRequests);
            Assert.True(guest.Session.BaselineSyncFailed);
            Assert.Contains("timed out", Assert.Single(failures));
            Assert.All(sendErrors, err => Assert.Contains(ProtocolConstants.MaxBaselineBytes.ToString(), err));
            Assert.Equal(3, sendErrors.Count);
            Assert.Empty(guest.Game.Baselines);

            h.HostGame.Baseline = new byte[ProtocolConstants.MaxBaselineBytes];
            h.Host.SendBaseline(1);
            h.Network.DeliverAll();
            Assert.Equal(h.HostGame.Baseline, Assert.Single(guest.Game.Baselines));
            Assert.False(guest.Session.BaselineSyncFailed);
            Assert.Equal(ProtocolConstants.MaxBaselineChunks, guest.Session.BaselineChunksReceived);
        }

        [Fact]
        public void StoryEncodingAndSendFailuresAreRetriedBeforeStartUntilAcknowledged()
        {
            using var h = new SessionHarness();
            int builds = 0, sends = 0;
            h.Host.Options.BuildStorySync = () => new StorySyncMsg
            {
                Scene = Scene,
                PlayedKeys = ++builds == 1 ? new string[StorySyncMsg.MaxPlayedKeys + 1] : new[] { "boss_IsPlayed" }
            };
            h.Network.DropHostPacket = (channel, packet) =>
            {
                if (packet[0] != (byte)MsgId.StorySyncData) return false;
                if (++sends == 1) throw new InvalidOperationException("transport rejected story");
                return sends == 2;
            };
            var guest = h.AddClient(1);
            var failures = new List<string>();
            h.Host.StorySyncFailed += (_, error) => failures.Add(error);
            Assert.True(h.Host.BeginLoad(Scene));
            h.TickAll(0.25f, 58);
            Assert.Equal(SessionState.Loading, h.Host.State);
            Assert.Empty(guest.Game.Stories);
            Assert.Equal(2, failures.Count);
            Assert.Contains("exceeds", failures[0]);
            Assert.Contains("transport rejected", failures[1]);
            h.TickAll(0.25f, 8);
            Assert.Equal(SessionState.InGame, h.Host.State);
            Assert.Equal(new[] { "boss_IsPlayed" }, Assert.Single(guest.Game.Stories).PlayedKeys);
            h.Host.SendBaseline(1);
            h.TickAll(0.25f, 24);
            Assert.Equal(3, sends);
            Assert.Single(guest.Game.Stories);
        }

        [Fact]
        public void UnscaledTimeDrivesTimeoutAndFixedHostTicksAtThirtyFramesPerSecond()
        {
            using var h = new SessionHarness(loadTimeout: 1f);
            var guest = h.AddClient(1);
            guest.Game.LoadState = ClientLoadState.Pending;
            Assert.True(h.Host.BeginLoad(Scene));
            Assert.Equal(0u, h.Host.HostTick);
            h.TickAll(1f / 30f, 31);
            Assert.Equal(RoundEndReason.LoadTimedOut, h.Host.LastRoundEndReason);
            Assert.Equal(SessionState.Lobby, guest.Session.State);
            Assert.Equal(0u, h.Host.HostTick);
            Assert.Equal(0, h.HostGame.SessionStarts);

            guest.Game.LoadState = ClientLoadState.Ready;
            h.StartGame(Scene);
            h.TickAll(1f / 30f, 30);
            Assert.Equal(60u, h.Host.HostTick);
            Assert.Equal(20, guest.Session.SnapshotsReceived);
            Assert.Equal(30, guest.Session.InputFramesSent);
            h.Host.Tick(4f);
            Assert.InRange(h.Host.HostTick, 61u, 68u);
            Assert.InRange(h.Host.Clock, 6f, 6.1f);
        }
    }
}
