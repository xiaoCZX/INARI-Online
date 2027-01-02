using System;
using System.Collections.Generic;
using System.Text;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class BossChallengeTests
    {
        private const string First = "Scene_BossChallenge_0";
        private const string Second = "Scene_BossChallenge_1";
        private const string Third = "Scene_BossChallenge_2";
        private const string Story = "Forest_01";

        [Theory]
        [InlineData(First, 1, true)]
        [InlineData(Second, 1, true)]
        [InlineData(Third, 1, true)]
        [InlineData(Story, 0, true)]
        [InlineData(Story, 1, false)]
        [InlineData(Third, 0, false)]
        [InlineData("Scene_BossChallenge_3", 1, false)]
        public void OnlyAuthoredScenesCanUseTheChallengeMode(string scene, byte mode, bool expected)
        {
            Assert.Equal(expected, BossChallengeRound.MatchesScene(mode, scene));
        }

        [Fact]
        public void PortalsOnlyAdvanceToTheAuthoredNextStage()
        {
            Assert.True(BossChallengeRound.CanAdvance(First, Second));
            Assert.True(BossChallengeRound.CanAdvance(Second, Third));
            Assert.False(BossChallengeRound.CanAdvance(First, Third));
            Assert.False(BossChallengeRound.CanAdvance(Second, First));
            Assert.False(BossChallengeRound.CanAdvance(Third, Story));
            Assert.False(BossChallengeRound.CanAdvance(First, First));
        }

        [Fact]
        public void FourPlayersLoadWithoutStoryAcksAndReceiveBaselineAndSnapshots()
        {
            using var harness = NewHarness(out var first);
            var second = AddChallengeGuest(harness, 2);
            var third = AddChallengeGuest(harness, 3);
            third.Game.LoadState = ClientLoadState.Pending;
            int storyBuilds = 0;
            harness.Host.Options.BuildStorySync = () => { storyBuilds++; return new StorySyncMsg { Scene = Story }; };
            harness.HostGame.Baseline = Encoding.UTF8.GetBytes(Third);

            Assert.True(harness.Host.BeginLoad(Third, BossChallengeRound.ChallengeMode));
            harness.TickAll(0.1f, 1);
            Assert.Equal(SessionState.Loading, first.Session.State);
            Assert.Equal(SessionState.Loading, harness.Host.State);
            Assert.Empty(second.Game.Baselines);
            third.Game.LoadState = ClientLoadState.Ready;
            harness.TickAll(0.05f, 8);

            Assert.Equal(0, storyBuilds);
            Assert.True(harness.Host.IsBossChallenge);
            foreach (var guest in new[] { first, second, third })
            {
                Assert.True(guest.Session.IsBossChallenge);
                Assert.Equal(SessionState.InGame, guest.Session.State);
                Assert.Equal(Third, Assert.Single(guest.Game.LoadedScenes));
                Assert.Equal(Third, Encoding.UTF8.GetString(Assert.Single(guest.Game.Baselines)));
                Assert.Empty(guest.Game.Stories);
                Assert.Equal(4, guest.Game.Snapshots[^1].Players.Length);
            }

            var results = new List<BossChallengeState>();
            third.Session.BossChallengeStateReceived += results.Add;
            third.Endpoint.InjectFromHost(PacketChannel.Control, new StorySyncMsg { Scene = Third, RoundId = harness.Host.RoundId }.Encode());
            harness.Host.BroadcastBossChallengeState(Result(harness.Host.RoundId));
            harness.Network.DeliverAll();
            Assert.Empty(third.Game.Stories);
            Assert.Equal(12.34f, Assert.Single(results).ClearTime);
        }

        [Fact]
        public void AStoryOnlyV27PeerCanStillPlayStoryInTheSameRoom()
        {
            using var harness = NewHarness(out var capable);
            var storyOnly = harness.AddClient(2);
            Assert.Equal(SessionState.Lobby, storyOnly.Session.State);
            Assert.False(harness.Host.CanBeginBossChallenge());
            Assert.False(harness.Host.BeginLoad(First, BossChallengeRound.ChallengeMode));
            Assert.Empty(capable.Game.LoadedScenes);
            Assert.Empty(storyOnly.Game.LoadedScenes);

            harness.Host.Options.BuildStorySync = () => new StorySyncMsg { Scene = Story };
            Assert.True(harness.Host.BeginLoad(Story));
            harness.TickAll(0.05f, 4);
            Assert.Equal(SessionState.InGame, storyOnly.Session.State);
            Assert.Equal(Story, Assert.Single(storyOnly.Game.LoadedScenes));
            Assert.Equal(Story, Assert.Single(capable.Game.Stories).Scene);
            var results = new List<BossChallengeState>();
            capable.Session.BossChallengeStateReceived += results.Add;
            capable.Endpoint.InjectFromHost(PacketChannel.Control, Result(capable.Session.RoundId).Encode());
            Assert.Empty(results);
        }

        [Fact]
        public void CapabilityBelongsToTheJoinedConnectionRatherThanItsSlot()
        {
            using var harness = NewHarness(out var guest);
            Assert.True(harness.Host.CanBeginBossChallenge());
            guest.Session.Leave();
            harness.Network.DeliverAll();

            var olderGuest = harness.AddClient(guest.PeerId);
            Assert.Equal(SessionState.Lobby, olderGuest.Session.State);
            Assert.False(harness.Host.CanBeginBossChallenge());
        }

        [Fact]
        public void LateJoinedCapabilityIsAcceptedDuringCampaignAndSurvivesReturnToLobby()
        {
            using var harness = NewHarness(out var first);
            Assert.True(harness.Host.BeginLoad(Story));
            harness.Network.DeliverAll();
            var late = AddChallengeGuest(harness, 2);
            Assert.Equal(SessionState.InGame, late.Session.State);
            Assert.True(harness.Host.CanBeginBossChallenge());

            Assert.True(harness.Host.SuspendSessionToLobby("return", RoundEndReason.HostReturned));
            harness.Network.DeliverAll();
            Assert.Equal(SessionState.Lobby, first.Session.State);
            Assert.Equal(SessionState.Lobby, late.Session.State);
            Assert.True(harness.Host.CanBeginBossChallenge());
            Assert.True(harness.Host.BeginLoad(First, BossChallengeRound.ChallengeMode));
            harness.TickAll(0.05f, 4);
            Assert.True(first.Session.IsBossChallenge);
            Assert.True(late.Session.IsBossChallenge);
        }

        [Theory]
        [InlineData(DeathMode.SpectateUntilNextRespawnPoint)]
        [InlineData(DeathMode.RespawnAtLastRespawnPoint)]
        public void EntryAndResultDeathsRecoverForBothDeathModes(DeathMode mode)
        {
            Assert.Equal(ChallengeDeathAction.RecoverDuringEntry,
                BossChallengeDeathPolicy.Resolve(true, true, false, mode));
            Assert.Equal(ChallengeDeathAction.RecoverAfterResult,
                BossChallengeDeathPolicy.Resolve(true, false, true, mode));

            var entry = new ChallengeEntryProtection();
            entry.Begin(22);
            Assert.False(entry.CanCompleteLoad(22, alive: false));
            Assert.True(entry.NeedsRecovery(22, alive: false));
            Assert.False(entry.CanCompleteLoad(21, alive: true));
            Assert.True(entry.CanCompleteLoad(22, alive: true));
            Assert.True(entry.MarkAlive(22));
            Assert.False(entry.IsActive(22));

            var fightAction = mode == DeathMode.SpectateUntilNextRespawnPoint
                ? ChallengeDeathAction.WaitForTeam : ChallengeDeathAction.WaitForPenalty;
            Assert.Equal(fightAction, BossChallengeDeathPolicy.Resolve(true, false, false, mode));
        }

        [Fact]
        public void RejectedChallengeRequestDoesNotConsumeSceneRoundContext()
        {
            var context = new ChallengeRequestContext();
            var source = new object();
            Assert.False(context.TryBegin(source, 8, requestAccepted: false));
            Assert.False(context.Active);
            Assert.True(context.TryBegin(source, 8, requestAccepted: true));
            Assert.True(context.Matches(source, 8));
            Assert.False(context.Matches(new object(), 8));
            Assert.False(context.Matches(source, 9));
            Assert.False(context.TryBegin(new object(), 9, requestAccepted: true));
            context.Clear();
            Assert.False(context.Active);
            Assert.True(context.TryBegin(source, 9, requestAccepted: true));
        }

        [Fact]
        public void WipeRetryWaitsBetweenAttemptsAndRecoversAfterDeadline()
        {
            var retry = new ChallengeWipeRetryState();
            retry.Begin(10f, 3f);
            Assert.True(retry.CanRetry(10f));
            retry.Rejected(10f, 0.5f);
            Assert.False(retry.CanRetry(10.25f));
            Assert.True(retry.CanRetry(10.5f));
            retry.Rejected(10.5f, 0.5f);
            Assert.False(retry.ShouldRecover(12.99f));
            Assert.True(retry.ShouldRecover(13f));
            retry.Complete();
            Assert.False(retry.Active);
        }

        [Theory]
        [InlineData(First, BossChallengeRound.StoryMode, false)]
        [InlineData(First, BossChallengeRound.ChallengeMode, true)]
        [InlineData(Story, BossChallengeRound.ChallengeMode, false)]
        public void MismatchedOrStoryBearingChallengeLoadFailsBeforeGuestEntry(string scene, byte mode, bool story)
        {
            using var harness = NewHarness(out var guest);
            guest.Endpoint.InjectFromHost(PacketChannel.Control, new BeginLoadMsg
            {
                RoundId = 1,
                SceneId = scene,
                Mode = mode,
                IncludesStory = story
            }.Encode());
            Assert.Equal(LoadFailure.InvalidScene, guest.Session.LastLoadFailure);
            Assert.Empty(guest.Game.LoadedScenes);
            Assert.Empty(guest.Game.Stories);
        }

        [Fact]
        public void LateJoinAndReconnectWaitUntilTheChallengeRoomReopens()
        {
            using var harness = NewHarness(out var guest);
            bool entryClosed = true;
            harness.Host.Options.BossChallengeEntryClosed = () => entryClosed;
            Assert.True(harness.Host.BeginLoad(First, BossChallengeRound.ChallengeMode));
            harness.Network.DeliverAll();
            Assert.Equal(JoinRejectReason.GameInProgress, AddChallengeGuest(harness, 2).Session.LastJoinRejection);
            Assert.Equal(SessionState.InGame, guest.Session.State);

            Assert.True(harness.Host.SuspendSessionToLobby("retry", RoundEndReason.ChallengeReload));
            harness.Network.DeliverAll();
            Assert.Equal(SessionState.Lobby, guest.Session.State);
            Assert.Equal(JoinRejectReason.GameInProgress, AddChallengeGuest(harness, 3).Session.LastJoinRejection);
            entryClosed = false;
            Assert.Equal(SessionState.Lobby, AddChallengeGuest(harness, 3).Session.State);
        }

        [Fact]
        public void SameSceneRetryRejectsPreviousReadyAndResultBeforeStartingFreshRound()
        {
            using var harness = NewHarness(out var guest);
            var states = new List<BossChallengeState>();
            guest.Session.BossChallengeStateReceived += states.Add;
            Assert.True(harness.Host.BeginLoad(First, BossChallengeRound.ChallengeMode));
            harness.Network.DeliverAll();
            uint previousRound = guest.Session.RoundId;

            Assert.True(harness.Host.SuspendSessionToLobby("retry", RoundEndReason.ChallengeReload));
            harness.Network.DeliverAll();
            Assert.False(guest.Session.IsBossChallenge);
            Assert.Equal(1, guest.Game.RoundEnds);
            guest.Game.LoadState = ClientLoadState.Pending;
            Assert.True(harness.Host.BeginLoad(First, BossChallengeRound.ChallengeMode));
            guest.Session.SendControl(new LoadCompleteMsg { RoundId = previousRound, SceneId = First }.Encode());
            harness.TickAll(0.05f, 4);
            Assert.Equal(SessionState.Loading, harness.Host.State);
            guest.Game.LoadState = ClientLoadState.Ready;
            harness.TickAll(0.05f, 4);
            Assert.Equal(SessionState.InGame, guest.Session.State);
            Assert.NotEqual(previousRound, guest.Session.RoundId);

            guest.Endpoint.InjectFromHost(PacketChannel.Control, Result(previousRound).Encode());
            Assert.Empty(states);
            harness.Host.BroadcastBossChallengeState(Result(guest.Session.RoundId));
            harness.Network.DeliverAll();
            Assert.Equal(guest.Session.RoundId, Assert.Single(states).RoundId);
            Assert.Equal(new[] { First, First }, guest.Game.LoadedScenes);
        }

        [Fact]
        public void ChallengeLoadTimeoutReturnsToLobbyAndTheNextStoryRoundKeepsStorySync()
        {
            using var harness = NewHarness(out var guest, loadTimeout: 0.5f);
            guest.Game.LoadState = ClientLoadState.Pending;
            Assert.True(harness.Host.BeginLoad(Second, BossChallengeRound.ChallengeMode));
            harness.TickAll(0.1f, 8);
            Assert.Equal(RoundEndReason.LoadTimedOut, harness.Host.LastRoundEndReason);
            Assert.Equal(SessionState.Lobby, guest.Session.State);
            Assert.Equal(1, guest.Game.RoundEnds);
            Assert.False(harness.Host.IsBossChallenge);
            Assert.True(harness.Host.CanBeginBossChallenge());

            guest.Game.LoadState = ClientLoadState.Ready;
            Assert.True(harness.Host.BeginLoad(Second, BossChallengeRound.ChallengeMode));
            harness.TickAll(0.05f, 4);
            Assert.Equal(SessionState.InGame, harness.Host.State);
            Assert.True(guest.Session.IsBossChallenge);
            Assert.True(harness.Host.SuspendSessionToLobby("story", RoundEndReason.HostReturned));
            harness.Network.DeliverAll();

            harness.Host.Options.BuildStorySync = () => new StorySyncMsg { Scene = Story };
            Assert.True(harness.Host.BeginLoad(Story));
            harness.TickAll(0.05f, 4);
            Assert.Equal(SessionState.InGame, guest.Session.State);
            Assert.False(guest.Session.IsBossChallenge);
            Assert.Equal(Story, Assert.Single(guest.Game.Stories).Scene);
        }

        [Fact]
        public void ResultsRoundTripAndRejectInvalidOrTrailingData()
        {
            var state = Result(5);
            var payload = state.Encode();
            Assert.True(BossChallengeState.TryDecode(new PacketReader(payload, 1, payload.Length - 1), out var decoded));
            Assert.Equal(state, decoded);
            Array.Resize(ref payload, payload.Length + 1);
            Assert.False(BossChallengeState.TryDecode(new PacketReader(payload, 1, payload.Length - 1), out _));

            var invalid = new BossChallengeState(5, BossChallengeFlags.HasClearTime, 1, 0, 55, 1f, 0f, 100f, 0f, 0f, float.NaN).Encode();
            Assert.False(BossChallengeState.TryDecode(new PacketReader(invalid, 1, invalid.Length - 1), out _));
        }

        [Fact]
        public void DefenceValuesForAllAuthoredBossesAndDefaultBalanceStayWithinUiBudget()
        {
            foreach (float maximum in new[] { 3500f, 3000f, 4000f, 6000f, BossChallengeState.MaxDisplayDefence })
            {
                var state = new BossChallengeState(7, BossChallengeFlags.Started, 1, 3, 12, 1f,
                    100f, 100f, maximum, maximum, 0f);
                byte[] bytes = state.Encode();
                Assert.True(BossChallengeState.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var decoded));
                Assert.Equal(maximum, decoded.MaxDefence);
                Assert.True(decoded.MaxDefence / BossChallengeState.DefencePerSegment <= BossChallengeState.MaxDefenceSegments);
            }
        }

        [Fact]
        public void LegacyChallengeStateAndBoundedAnimationPlaybackDecodeSafely()
        {
            var state = new BossChallengeState(9, BossChallengeFlags.Started, 2, 3, -112, 1f,
                80f, 100f, 3500f, 4000f, 0f, animationSequence: 5, animationClipKey: 77,
                animationProgress: 0.5f, animationStopped: false);
            byte[] bytes = state.Encode();
            Assert.True(BossChallengeState.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var decoded));
            Assert.Equal(5u, decoded.AnimationSequence);
            Assert.Equal(77u, decoded.AnimationClipKey);
            Assert.Equal(0.5f, decoded.AnimationProgress);

            Array.Resize(ref bytes, bytes.Length - 13);
            Assert.True(BossChallengeState.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out decoded));
            Assert.Equal(0u, decoded.AnimationSequence);
        }

        [Fact]
        public void RepeatedHighDefenceMessagesAreRejectedAndCountedByTheClientSession()
        {
            using var harness = NewHarness(out var guest);
            Assert.True(harness.Host.BeginLoad(First, BossChallengeRound.ChallengeMode));
            harness.Network.DeliverAll();
            var invalid = new BossChallengeState(guest.Session.RoundId, BossChallengeFlags.Started, 1, 3, 12, 1f,
                100f, 100f, 12801f, 12801f, 0f).Encode();
            long before = guest.Session.InvalidPackets;
            for (int i = 0; i < 5; i++) guest.Endpoint.InjectFromHost(PacketChannel.Control, invalid);
            Assert.Equal(before + 5, guest.Session.InvalidPackets);
        }

        [Fact]
        public void HazardSnapshotAcceptsOnlyBoundedVisualData()
        {
            var hazard = new EntitySnapshot { EntityId = 4, Archetype = BossChallengeHazard.Projectile, PosX = 42f, PosY = 11f,
                Extra = BossChallengeHazard.EncodeVisual(17, 2f, 1f, 270f) };
            var snapshot = new Snapshot { RoundId = 3, Entities = new[] { hazard } };
            var bytes = snapshot.Encode();
            Assert.True(Snapshot.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var decoded));
            Assert.True(BossChallengeHazard.TryRead(Assert.Single(decoded.Entities), out uint sprite, out float width, out _, out float angle));
            Assert.Equal(17u, sprite);
            Assert.Equal(2f, width);
            Assert.Equal(270f, angle);

            hazard.Archetype = BossChallengeHazard.Impact;
            Assert.False(BossChallengeHazard.TryRead(hazard, out _, out _, out _, out _));
            hazard.Extra = BossChallengeHazard.EncodeVisual(0, float.PositiveInfinity, 1f, 0f);
            snapshot.Entities[0] = hazard;
            bytes = snapshot.Encode();
            Assert.False(Snapshot.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out _));
        }

        private static SessionHarness NewHarness(out SessionHarness.ClientNode guest, float loadTimeout = 60f)
        {
            var harness = new SessionHarness(loadTimeout: loadTimeout);
            harness.Host.Options.SupportsBossChallenge = true;
            guest = AddChallengeGuest(harness, 1);
            return harness;
        }

        private static SessionHarness.ClientNode AddChallengeGuest(SessionHarness harness, byte slot) =>
            harness.AddClient(slot, options => options.SupportsBossChallenge = true);

        private static BossChallengeState Result(uint roundId) => new BossChallengeState(roundId,
            BossChallengeFlags.Started | BossChallengeFlags.Defeated | BossChallengeFlags.Recorded | BossChallengeFlags.HasClearTime,
            2, 0, -3274, 1f, 0f, 800f, 0f, 100f, 12.34f, musicStep: 2, openDoors: 3);
    }
}
