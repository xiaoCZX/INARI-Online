using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class CatchUpHudTests
    {
        private static CatchUpStateMsg State(uint round = 1, int self = 1, int active = 3, int gap = 2, byte flags = 1) =>
            new CatchUpStateMsg
            {
                RoundId = round,
                SelfIndex = self,
                ActiveIndex = active,
                Gap = gap,
                RemainingUses = 3,
                ForceRemainingMs = 0,
                Flags = flags
            };

        [Fact]
        public void CatchUpStatePolicy_SendsFirstChangeAndPeriodicRetry()
        {
            var current = State();
            Assert.True(CatchUpStatePolicy.ShouldSend(null, current, 0f, 0f));
            Assert.True(CatchUpStatePolicy.ShouldSend(current, State(gap: 3), 0f, 0.1f));
            Assert.False(CatchUpStatePolicy.ShouldSend(current, State(), 0f, 1.9f));
            Assert.True(CatchUpStatePolicy.ShouldSend(current, State(), 0f, 2f));
            Assert.True(CatchUpStatePolicy.ShouldSend(current, State(), 5f, 4f));
        }

        [Fact]
        public void CatchUpStatePolicy_TreatsRoundChangeAsAStateChange()
        {
            Assert.True(CatchUpStatePolicy.Same(State(), State()));
            Assert.False(CatchUpStatePolicy.Same(State(), State(round: 2)));
            Assert.True(CatchUpStatePolicy.ShouldSend(State(), State(round: 2), 1f, 1.1f));
        }

        [Fact]
        public void PresenceResetRequiresFreshPoseAndLifeAfterLeavingSave()
        {
            var team = new TeamWipeTracker();
            team.Add(1);
            team.SetPresence(1, true);
            team.ObservePose(1, 10f);
            team.ObserveLife(1, 0, TeamPlayerObservation.Alive);
            Assert.Equal(TeamPlayerObservation.Alive, team.GetObservation(1, 10.1f));

            team.SetPresence(1, false);
            Assert.Equal(TeamPlayerObservation.Absent, team.GetObservation(1, 10.1f));
            team.SetPresence(1, true);
            Assert.Equal(TeamPlayerObservation.Unknown, team.GetObservation(1, 10.1f));
        }
    }
}
