using System;
using System.Collections.Generic;
using System.Linq;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class CutsceneDeathCheckpointTests
    {
        private static readonly PlayerId Guest = new PlayerId(1);

        private static CheckpointLocation Point(string scene, float x = 1f, float y = 2f)
        {
            Assert.True(CheckpointLocation.TryCreate(scene, x, y, out var point));
            return point;
        }

        [Fact]
        public void LastGuestMustReachDeathCallbackAndEachWipeIsCollectedOnce()
        {
            var team = new TeamWipeTracker();
            var ready = new Dictionary<byte, uint>();
            team.Add(1);
            team.SetPresence(1, true);
            team.ObservePose(1, 1f);
            team.ObserveLife(1, 2, TeamPlayerObservation.DeathAnimation);
            Assert.False(team.TryCollectWipe(1, true, 1.1f, ready));
            team.ObserveLife(1, 2, TeamPlayerObservation.WaitingRespawn);
            Assert.True(team.TryCollectWipe(1, true, 4f, ready)); // 可靠回执跨过姿态中断
            Assert.Equal(2u, ready[1]);
            Assert.False(team.TryCollectWipe(1, true, 4f, ready));
            team.ObserveLife(1, 2, TeamPlayerObservation.WaitingRespawn);
            Assert.False(team.TryCollectWipe(2, true, 4f, ready));
        }

        [Fact]
        public void RejectedWipeTransactionKeepsAllDeathReceiptsForRetry()
        {
            var team = new TeamWipeTracker();
            var ready = new Dictionary<byte, uint>();
            team.Add(1);
            team.SetPresence(1, true);
            team.ObservePose(1, 2f);
            team.ObserveLife(1, 4, TeamPlayerObservation.WaitingRespawn);

            Assert.True(team.TryObserveWipe(3, true, 2.1f, ready));
            Assert.Equal(4u, ready[1]);
            Assert.True(team.TryObserveWipe(3, true, 2.2f, ready));
            Assert.Equal(4u, ready[1]);
            Assert.True(team.CommitWipe(3, ready));
            Assert.False(team.TryObserveWipe(3, true, 2.3f, ready));
        }

        [Fact]
        public void UnknownOrStaleAliveGuestStillBlocksWipeUntilExplicitExit()
        {
            var team = new TeamWipeTracker();
            var ready = new Dictionary<byte, uint>();
            team.Add(1);
            Assert.False(team.TryCollectWipe(1, true, 0f, ready));
            team.SetPresence(1, true);
            team.ObservePose(1, 0f);
            team.ObserveLife(1, 0, TeamPlayerObservation.Alive);
            Assert.False(team.TryCollectWipe(1, true, 1f, ready));
            Assert.Equal(TeamPlayerObservation.Unknown, team.GetObservation(1, 3f));
            Assert.False(team.TryCollectWipe(1, true, 3f, ready));
            team.SetPresence(1, false);
            Assert.True(team.TryCollectWipe(1, true, 3f, ready));
            Assert.Empty(ready);
            team.Add(2);
            Assert.False(team.TryCollectWipe(2, true, 5f, ready));
            team.Remove(2);
            Assert.True(team.TryCollectWipe(2, true, 5f, ready));
        }

        [Fact]
        public void TeamRespawnWaitsForCallbackAndDeduplicatesAcrossDeaths()
        {
            var delivery = new TeamRespawnDelivery();
            delivery.Reset(3);
            uint death = delivery.BeginDeath();
            delivery.Receive(2, 99, death);
            Assert.False(delivery.TryConsume(true));
            delivery.Receive(3, 7, death);
            delivery.Receive(3, 7, death);
            Assert.False(delivery.TryConsume(false));
            Assert.True(delivery.TryConsume(true));
            Assert.False(delivery.TryConsume(true));
            uint next = delivery.BeginDeath();
            delivery.Receive(3, 7, death);
            delivery.Receive(3, 8, death);
            Assert.False(delivery.TryConsume(true));
            delivery.Receive(3, 8, next);
            Assert.True(delivery.TryConsume(true));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void LoadingAbortKeepsHostDeathUntilCallbackAndResume(bool guestLeaves, bool callbackReady)
        {
            using var h = new SessionHarness();
            var guest = h.AddClient(1);
            guest.Game.LoadState = ClientLoadState.Pending;
            Assert.True(h.Host.BeginLoad("Scene_A"));
            h.Network.DeliverAll();
            var hostScene = new HostRoundSceneState();
            Assert.False(hostScene.Observe(inGameScene: true, titleReady: false));
            var delivery = new TeamRespawnDelivery();
            delivery.Reset(h.Host.RoundId);
            uint death = delivery.BeginDeath();
            int epoch = delivery.Epoch;
            int released = 0;
            delivery.ReleaseOverride = () => released++;
            h.Host.StateChanged += state =>
            {
                if (state == SessionState.Lobby && hostScene.InRound)
                    delivery.InterruptHostRound(DeathMode.SpectateUntilNextRespawnPoint);
            };

            if (guestLeaves) guest.Session.Leave();
            else guest.Game.LoadState = ClientLoadState.Cancelled;
            h.TickAll(0.25f, 1);

            Assert.Equal(SessionState.Lobby, h.Host.State);
            Assert.Equal(RoundEndReason.LoadFailed, h.Host.LastRoundEndReason);
            Assert.True(hostScene.InRound);
            Assert.Equal(death, delivery.DeathId);
            Assert.Equal(epoch, delivery.Epoch);
            Assert.False(delivery.TryConsume(waitingRespawn: callbackReady, paused: true));
            if (!callbackReady) Assert.False(delivery.TryConsume(waitingRespawn: false));
            Assert.Equal(0, released);
            Assert.True(delivery.TryConsume(waitingRespawn: true));
            Assert.Equal(1, released);
            Assert.NotEqual(epoch, delivery.Epoch);
            Assert.False(delivery.TryConsume(waitingRespawn: true));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void WipeAndNewCheckpointAtTheSameDeathWakeExactlyOnce(bool checkpointFirst)
        {
            var delivery = new TeamRespawnDelivery();
            delivery.Reset(3);
            uint death = delivery.BeginDeath();
            int released = 0;
            delivery.ReleaseOverride = () => released++;
            if (checkpointFirst)
            {
                delivery.RequestLocalRestart();
                delivery.Receive(3, 1, death);
            }
            else
            {
                delivery.Receive(3, 1, death);
                delivery.RequestLocalRestart();
            }

            Assert.False(delivery.TryConsume(waitingRespawn: false));
            Assert.False(delivery.TryConsume(waitingRespawn: true, paused: true));
            Assert.True(delivery.TryConsume(waitingRespawn: true));
            delivery.Receive(3, 1, death);
            delivery.RequestLocalRestart();
            Assert.False(delivery.TryConsume(waitingRespawn: true));
            Assert.Equal(1, released);
            delivery.BeginDeath();
            delivery.Receive(3, 2, death);
            Assert.False(delivery.TryConsume(waitingRespawn: true));
        }

        [Fact]
        public void ConfirmedTitleDiscardsQueuedHostDeathAndReleasesOverride()
        {
            var scene = new HostRoundSceneState();
            scene.Observe(inGameScene: true, titleReady: false);
            var delivery = new TeamRespawnDelivery();
            delivery.Reset(1);
            uint death = delivery.BeginDeath();
            int released = 0;
            int epoch = delivery.Epoch;
            delivery.ReleaseOverride = () => released++;
            delivery.InterruptHostRound(DeathMode.SpectateUntilNextRespawnPoint);

            Assert.False(scene.Observe(inGameScene: false, titleReady: false));
            Assert.True(scene.InRound);
            Assert.Equal(death, delivery.DeathId);
            Assert.True(scene.Observe(inGameScene: false, titleReady: true));
            delivery.Reset(0);

            Assert.False(scene.InRound);
            Assert.Equal(1, released);
            Assert.NotEqual(epoch, delivery.Epoch);
            Assert.Equal(0u, delivery.DeathId);
            Assert.False(delivery.TryConsume(waitingRespawn: true));
        }

        [Fact]
        public void HostRoundInterruptionPreservesModeTwoPenaltyAndDiscardsOldWipe()
        {
            var delivery = new TeamRespawnDelivery();
            delivery.Reset(1);
            uint death = delivery.BeginDeath();
            delivery.Receive(1, 1, death);
            delivery.InterruptHostRound(DeathMode.RespawnAtLastRespawnPoint);
            delivery.Receive(1, 2, death);

            Assert.Equal(death, delivery.DeathId);
            Assert.False(delivery.TryConsume(waitingRespawn: true));
            delivery.RequestLocalRestart();
            Assert.True(delivery.TryConsume(waitingRespawn: true, allowTeamNotice: false));
        }

        [Fact]
        public void LastGuestLeavingAnActiveRoundUnblocksTheWaitingHost()
        {
            using var h = new SessionHarness();
            var guest = h.AddClient(1);
            h.StartGame("Scene_A");
            var team = new TeamWipeTracker();
            team.Add(1);
            team.SetPresence(1, true);
            team.ObserveLife(1, 0, TeamPlayerObservation.Alive);
            team.ObservePose(1, 1f);
            h.Host.PlayerLeft += (player, _) => team.Remove(player);

            var death = new TeamRespawnDelivery();
            uint id = death.BeginDeath();
            var notices = new Dictionary<byte, uint>();
            Assert.False(team.TryCollectWipe(id, hostWaiting: true, 1f, notices));

            guest.Session.Leave();
            h.Network.DeliverAll();
            Assert.Equal(SessionState.InGame, h.Host.State);
            Assert.True(team.TryCollectWipe(id, hostWaiting: true, 2f, notices));
            Assert.Empty(notices);
            death.RequestLocalRestart();
            Assert.True(death.TryConsume(waitingRespawn: true));
            Assert.False(team.TryCollectWipe(id, hostWaiting: true, 2f, notices));
        }

        [Fact]
        public void NewCheckpointInvalidatesGuestWaitingReceiptForCurrentDeath()
        {
            var team = new TeamWipeTracker();
            team.Add(1);
            team.SetPresence(1, true);
            team.ObservePose(1, 0f);
            team.ObserveLife(1, 2, TeamPlayerObservation.DeathAnimation);
            team.InvalidateWaitingReceipt(1);
            team.ObserveLife(1, 2, TeamPlayerObservation.WaitingRespawn);
            Assert.False(team.TryCollectWipe(1, true, 1f, new Dictionary<byte, uint>()));
        }

        [Fact]
        public void CutsceneQueueRetriesReportsAndRequiresPlaybackConfirmationForEveryKey()
        {
            var queue = new CutscenePlaybackQueue<object>();
            var original = new object();
            var played = new List<string>();
            var released = new List<object>();
            var attemptedKeys = new List<(string, bool)>();
            int reports = 0;
            bool targetReady = false;
            bool Report(string _) => ++reports > 1;
            bool Play(string key, object trigger, bool retry)
            {
                attemptedKeys.Add((key, retry));
                if (!targetReady) return false;
                if (key == "first") Assert.Same(original, trigger);
                played.Add(key);
                return true;
            }
            void Release(string _, object trigger) => released.Add(trigger);

            Assert.True(queue.Hold("first", original, 0f));
            queue.Tick(0f, true, Report, Play, Release);
            queue.Tick(0.5f, true, Report, Play, Release);
            Assert.Equal(1, reports);
            queue.Tick(1f, true, Report, Play, Release);
            Assert.Equal(2, reports);
            queue.Authorize("first", 2f);
            queue.Authorize("other-scene", 2f);
            queue.Tick(2f, true, Report, Play, Release);
            Assert.Empty(played);
            Assert.Equal(2, queue.Count);
            targetReady = true;
            queue.Tick(3f, true, Report, Play, Release);
            Assert.Equal(new[] { "first", "other-scene" }, played.OrderBy(k => k));
            Assert.Contains(("first", true), attemptedKeys);
            Assert.Contains(("other-scene", true), attemptedKeys);
            Assert.Equal(0, queue.Count);
            Assert.Empty(released);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        public void CutsceneTimeoutAndRuleDisableReleaseTheOriginalTrigger(bool enabled, bool authorized)
        {
            var queue = new CutscenePlaybackQueue<object>();
            var trigger = new object();
            var released = new List<object>();
            Assert.True(queue.Hold("scene|intro", trigger, 0f));
            if (authorized) queue.Authorize("scene|intro", 14f);
            queue.Tick(enabled ? (authorized ? 34f : 15f) : 1f, enabled, _ => false, (_, _, _) => false, (_, target) => released.Add(target));
            Assert.Same(trigger, Assert.Single(released));
            Assert.Equal(0, queue.Count);
        }

        [Fact]
        public void GuestOnlyCutsceneCannotOpenBarrierAndStartReceiptIsRequiredToFinish()
        {
            var barrier = new CutsceneBarrier(new byte[] { 1, 2 }, 15f);
            barrier.Trigger(1);
            barrier.Trigger(2);
            Assert.False(barrier.IsReady(14f));
            Assert.False(barrier.IsReady(16f));
            barrier.Trigger(0);
            Assert.True(barrier.IsReady(14f));
            barrier.Confirm(0);
            barrier.Confirm(1);
            Assert.False(barrier.IsComplete);
            barrier.Remove(2);
            Assert.True(barrier.IsComplete);
        }

        [Fact]
        public void CutsceneQueueRetriesRemotePlaybackAfterOriginalSceneUnloads()
        {
            var queue = new CutscenePlaybackQueue<object>();
            var oldTarget = new object();
            queue.Hold("intro", oldTarget, 0f);
            queue.Hold("local-only", oldTarget, 0f);
            queue.Authorize("intro", 1f);
            queue.ForgetLocalTriggers(target => target == oldTarget);
            Assert.Equal(1, queue.Count);
            int confirmations = 0;
            queue.Tick(2f, true, _ => false, (key, original, _) =>
            {
                Assert.Equal("intro", key);
                Assert.Null(original);
                confirmations++;
                return true;
            }, (_, _) => throw new InvalidOperationException());
            Assert.Equal(0, queue.Count);
            Assert.Equal(1, confirmations);
        }

        [Fact]
        public void CheckpointIdentityAndHostOrdinalRejectConflictsAndRepeats()
        {
            var ledger = new CheckpointLedger();
            var point = Point("Scene_A");
            var differentScene = Point("Scene_B");
            Assert.True(ledger.TryConfirm(3, point));
            Assert.False(ledger.TryConfirm(3, differentScene));
            Assert.False(ledger.TryConfirm(4, point));
            Assert.Equal("Scene_A", ledger.Latest.Location.Scene);
            Assert.True(point.IsNear("Scene_A", 2f, 2f, 2f));
            Assert.False(point.IsNear("Scene_B", 1f, 2f, 24f));
            Assert.False(point.IsNear("Scene_A", 30f, 2f, 24f));

            var engine = RespawnRuleEngine.CreateDefault(new[] { PlayerId.Host, Guest });
            Assert.True(engine.RecordCheckpoint(PlayerId.Host, point, 1f));
            Assert.True(engine.RecordCheckpoint(PlayerId.Host, differentScene, 2f));
            Assert.False(engine.RecordCheckpoint(Guest, point, 3f));
            Assert.Equal(1, engine.GetState(Guest).RespawnPointIndex);
            Assert.Equal("Scene_B", engine.ActiveCheckpoint.Location.Scene);
            Assert.Equal(2, engine.ActiveCheckpoint.Index);
        }

        [Fact]
        public void CatchUpFailureAndDuplicateDoNotConsumeAndLandingUsesReservedPoint()
        {
            var engine = RespawnRuleEngine.CreateDefault(new[] { PlayerId.Host, Guest });
            engine.RecordCheckpoint(PlayerId.Host, Point("Scene_A"), 0f);
            engine.RecordCheckpoint(PlayerId.Host, Point("Scene_B"), 0f);
            var failure = engine.ReserveCatchUpTeleport(Guest, 1f);
            Assert.True(failure.Success);
            Assert.Equal(CatchUpReason.InProgress, engine.ReserveCatchUpTeleport(Guest, 1f).Reason);
            Assert.False(engine.CommitCatchUpTeleport(Guest, failure.ReservationId, landed: false, 2f));
            Assert.Equal(0, engine.GetState(Guest).RespawnPointIndex);
            Assert.Equal(3, engine.GetRemainingTeleports(Guest, 2f));
            var success = engine.ReserveCatchUpTeleport(Guest, 3f);
            engine.RecordCheckpoint(PlayerId.Host, Point("Scene_C"), 3.5f);
            Assert.False(engine.CommitCatchUpTeleport(PlayerId.Host, success.ReservationId, landed: true, 4f));
            Assert.True(engine.CommitCatchUpTeleport(Guest, success.ReservationId, landed: true, 4f));
            Assert.False(engine.CommitCatchUpTeleport(Guest, success.ReservationId, landed: true, 4f));
            Assert.Equal(2, engine.GetState(Guest).RespawnPointIndex);
            Assert.Equal(2, engine.GetRemainingTeleports(Guest, 4f));
        }

        [Fact]
        public void ForcedCatchUpNeedsLandingAndDoesNotConsumeVoluntaryUse()
        {
            var options = new CatchUpTeleportOptions { ForceTeleportEnabled = true, ForceGapThreshold = 1, ForceCountdownSeconds = 2f };
            var engine = new RespawnRuleEngine(DeathMode.RespawnAtLastRespawnPoint, null, new[] { PlayerId.Host, Guest }, options);
            engine.RecordCheckpoint(PlayerId.Host, Point("Scene_A"), 0f);
            engine.RecordCheckpoint(PlayerId.Host, Point("Scene_B"), 0f);
            Assert.Equal(Guest, Assert.Single(engine.Update(2f, deferForcedTeleports: true).ForcedTeleports));
            var failed = engine.ReserveCatchUpTeleport(Guest, 2f, forced: true);
            Assert.False(engine.CommitCatchUpTeleport(Guest, failed.ReservationId, false, 3f));
            Assert.Equal(0, engine.GetState(Guest).RespawnPointIndex);
            var landed = engine.ReserveCatchUpTeleport(Guest, 4f, forced: true);
            Assert.True(engine.CommitCatchUpTeleport(Guest, landed.ReservationId, true, 5f));
            Assert.Equal(2, engine.GetState(Guest).RespawnPointIndex);
            Assert.Equal(3, engine.GetRemainingTeleports(Guest, 5f));
        }

        [Fact]
        public void RoundResetClearsLocalQueuesAndAuthority()
        {
            var queue = new CutscenePlaybackQueue<object>();
            var released = new List<object>();
            var trigger = new object();
            queue.Hold("local", trigger, 0f);
            queue.Authorize("remote", 0f);
            queue.Reset((_, target) => { if (target != null) released.Add(target); });
            Assert.Same(trigger, Assert.Single(released));
            Assert.Equal(0, queue.Count);

            var delivery = new TeamRespawnDelivery();
            delivery.Reset(1);
            delivery.Receive(1, 1, delivery.BeginDeath());
            delivery.Reset(2);
            Assert.Equal(0u, delivery.DeathId);
            Assert.False(delivery.TryConsume(true));

            var ledger = new CheckpointLedger();
            var point = Point("Scene_A");
            Assert.True(ledger.TryConfirm(5, point));
            ledger.Reset();
            Assert.Equal(0, ledger.Latest.Index);
            Assert.True(ledger.TryConfirm(1, point));
        }

        [Fact]
        public void RuleMessagesAreDispatchedOnlyInTheCurrentRound()
        {
            using var h = new SessionHarness();
            var guest = h.AddClient(1);
            var lives = new List<DeathStateMsg>();
            var arrivals = new List<CatchUpArrivalMsg>();
            var wipes = new List<TeamRespawnMsg>();
            var cutscenes = new List<CutsceneSyncMsg>();
            var presence = new List<bool>();
            var avatarPresence = new List<bool>();
            var avatars = new List<AvatarStateMsg>();
            int checkpoints = 0;
            h.Host.DeathStateReceived += (_, msg) => lives.Add(msg);
            h.Host.CatchUpArrivalReceived += (_, msg) => arrivals.Add(msg);
            h.Host.RespawnPointActivatedReceived += (_, _) => checkpoints++;
            h.Host.SavePresenceReceived += (_, present) => presence.Add(present);
            h.Host.PlayerPresenceReceived += (_, visible) => avatarPresence.Add(visible);
            h.Host.AvatarStateReceived += (_, avatar) => avatars.Add(avatar);
            guest.Session.TeamRespawnReceivedWithGeneration += wipes.Add;
            guest.Session.CutsceneSyncReceived += cutscenes.Add;
            h.StartGame();
            uint oldRound = guest.Session.RoundId;
            Assert.Equal(h.Host.RoundId, oldRound);

            void SendRuleMessages(uint round)
            {
                var death = new DeathStateMsg { RoundId = round, DeathId = 17, State = TeamPlayerObservation.WaitingRespawn }.Encode();
                Assert.Equal(0x7B, death[0]);
                guest.Session.SendControl(death);
                guest.Session.SendControl(new RespawnActivatedMsg { RoundId = round, SceneName = "A", CheckpointId = "100:200", X = 1, Y = 2 }.Encode());
                guest.Session.SendControl(new CatchUpArrivalMsg { RoundId = round, ReservationId = 9, Landed = true, AvatarSequence = 20 }.Encode());
                guest.Session.SendControl(new PlayerPresenceMsg { RoundId = round, InSave = true, InGame = false }.Encode());
                guest.Session.SendAvatarState(new AvatarStateMsg { RoundId = round, SceneHash = 1, Seq = 20 }.Encode());
                h.Host.SendControl(1, new TeamRespawnMsg { RoundId = round, Generation = 1, DeathId = 17 }.Encode());
                h.Host.SendControl(1, new CutsceneSyncMsg
                {
                    RoundId = round, SyncId = 12, Action = CutsceneSyncMsg.Waiting,
                    TriggeredCount = 1, ExpectedCount = 2, RemainingMs = 15000, Key = "A|id:intro"
                }.Encode());
                h.Network.DeliverAll();
            }
            Assert.True(h.Host.SuspendSessionToLobby("next"));
            h.Network.DeliverAll();
            SendRuleMessages(oldRound);
            h.StartGame();
            uint nextRound = guest.Session.RoundId;
            Assert.NotEqual(oldRound, nextRound);
            SendRuleMessages(oldRound);
            Assert.Empty(lives);
            Assert.Empty(wipes);
            Assert.Empty(arrivals);
            Assert.Empty(cutscenes);
            Assert.Empty(presence);
            Assert.Empty(avatars);
            Assert.Equal(0, checkpoints);
            SendRuleMessages(nextRound);
            Assert.Equal(17u, Assert.Single(lives).DeathId);
            Assert.Equal(17u, Assert.Single(wipes).DeathId);
            Assert.Equal(9ul, Assert.Single(arrivals).ReservationId);
            var cutscene = Assert.Single(cutscenes);
            Assert.Equal(nextRound, cutscene.RoundId);
            Assert.Equal(12u, cutscene.SyncId);
            Assert.Equal((byte)CutsceneSyncMsg.Waiting, cutscene.Action);
            Assert.Equal((byte)1, cutscene.TriggeredCount);
            Assert.Equal((byte)2, cutscene.ExpectedCount);
            Assert.True(Assert.Single(presence));
            Assert.False(Assert.Single(avatarPresence));
            Assert.Equal(nextRound, Assert.Single(avatars).RoundId);
            Assert.Equal(1, checkpoints);
        }

        [Fact]
        public void TeamRespawnWireLayoutIncludesRoundWipeAndDeath()
        {
            var notice = new TeamRespawnMsg { RoundId = 0x01020304, Generation = 9, DeathId = 30 };
            var bytes = notice.Encode();
            Assert.Equal(new byte[] { 0x76, 4, 3, 2, 1, 9, 0, 0, 0, 30, 0, 0, 0 }, bytes);
            for (int n = 0; n < bytes.Length - 1; n++)
                Assert.False(TeamRespawnMsg.TryDecode(new PacketReader(bytes, 1, n), out _));
            Assert.True(TeamRespawnMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var decoded));
            Assert.Equal(notice.RoundId, decoded.RoundId);
            Assert.Equal(notice.Generation, decoded.Generation);
            Assert.Equal(notice.DeathId, decoded.DeathId);
        }
    }
}
