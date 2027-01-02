using InariOnline.Core.Rules;
using Xunit;
using InariOnline.Core.Protocol;
using System.Collections.Generic;
using System.Linq;

namespace InariOnline.Tests
{
    public class EntityBalancePolicyTests
    {
        [Fact]
        public void GuestSnapshot_DifferentScene_IsRejected()
        {
            Assert.True(CoopEntityBalancePolicy.SameScene(0x10u, 0x10u));
            Assert.False(CoopEntityBalancePolicy.SameScene(0x10u, 0x20u));
            Assert.False(CoopEntityBalancePolicy.SameScene(0u, 0x10u));
        }

        [Fact]
        public void SnapshotBudget_PreservesBosses_AndDoesNotTreatTrimmedRowsAsMissing()
        {
            var candidates = new[]
            {
                new EntitySelectionCandidate(1, 10, 30, false),
                new EntitySelectionCandidate(2, 20, 30, true),
                new EntitySelectionCandidate(3, 10, 30, false)
            };
            var selected = CoopEntityBalancePolicy.SelectEntityIndices(candidates, 2, 60);
            Assert.Contains(1, selected);
            Assert.Equal(2, selected.Length);
            Assert.False(CoopEntityBalancePolicy.ShouldDespawn(false, false));
            Assert.True(CoopEntityBalancePolicy.ShouldDespawn(true, false));
        }

        [Fact]
        public void SnapshotBudgetKeepsBossAndAvoidableWarningAheadOfOrdinaryEntities()
        {
            var candidates = new[]
            {
                new EntitySelectionCandidate(1, 10, 30, false),
                new EntitySelectionCandidate(2, 20, 30, true),
                new EntitySelectionCandidate(3, BossChallengeHazard.Warning, 30, false, isHazardWarning: true),
                new EntitySelectionCandidate(4, 10, 30, false)
            };
            var selected = CoopEntityBalancePolicy.SelectEntityIndices(candidates, 2, 60);
            Assert.Equal(new[] { 1, 2 }, selected);
        }

        [Fact]
        public void EntityIdentity_RequiresArchetypePrototypeAndPosition()
        {
            Assert.True(CoopEntityBalancePolicy.MatchesEntityIdentity(20, 20, 77, 77, 4f, 16f));
            Assert.False(CoopEntityBalancePolicy.MatchesEntityIdentity(20, 10, 77, 77, 4f, 16f));
            Assert.False(CoopEntityBalancePolicy.MatchesEntityIdentity(20, 20, 77, 88, 4f, 16f));
            Assert.False(CoopEntityBalancePolicy.MatchesEntityIdentity(20, 20, 77, 77, 25f, 16f));
        }

        [Fact]
        public void AuthoritativePlayerCount_IsTheSameForTwoAndThreePlayers()
        {
            Assert.Equal(2, CoopEntityBalancePolicy.AuthoritativePlayerCount(1));
            Assert.Equal(3, CoopEntityBalancePolicy.AuthoritativePlayerCount(2));
            Assert.Equal(4, CoopEntityBalancePolicy.AuthoritativePlayerCount(3));
            Assert.Equal(1, CoopEntityBalancePolicy.AuthoritativePlayerCount(0));
        }

        [Fact]
        public void PlayerRoster_UsesConfirmedSavePresenceWhenPoseIsUnavailable()
        {
            var roster = new List<PlayerSnapshot>();
            var present = new HashSet<byte> { 1, 3 };
            CoopEntityBalancePolicy.CollectPlayerRoster(roster, present, _ => default);

            Assert.Equal(new byte[] { 0, 1, 3 }, roster.Select(p => p.PlayerId));
            Assert.Equal(3, roster.Count);
        }

        [Theory]
        [InlineData(false, false, false, false, 0f, KunaiAnchorState.Waiting)]
        [InlineData(false, false, false, true, 0f, KunaiAnchorState.Remove)]
        [InlineData(true, false, false, false, 64f, KunaiAnchorState.Attached)]
        [InlineData(true, false, false, false, 64.1f, KunaiAnchorState.Waiting)]
        [InlineData(false, true, false, false, 0f, KunaiAnchorState.Remove)]
        [InlineData(true, false, true, false, 900f, KunaiAnchorState.Attached)]
        public void KunaiAnchorState_HidesUntilSafeAndRemovesGoneTargets(bool resolved, bool gone, bool attached,
            bool waitExpired, float distanceSquared, KunaiAnchorState expected)
        {
            Assert.Equal(expected, CombatPolicy.GetKunaiAnchorState(resolved, gone, attached, waitExpired, distanceSquared));
        }

        [Fact]
        public void DeadEntitiesKeepZeroHealthAndDoNotReviveDuringRefresh()
        {
            Assert.Equal(0f, CoopEntityBalancePolicy.AdjustCurrentHealth(0f, 100f, 150f, true));
            Assert.Equal(0f, CoopEntityBalancePolicy.AdjustCurrentHealth(0f, 100f, 150f, false));
            Assert.Equal(75f, CoopEntityBalancePolicy.AdjustCurrentHealth(50f, 100f, 150f, false));
        }

        [Fact]
        public void DisablingBalanceRestoresOriginalHealthScale()
        {
            Assert.Equal(40f, CoopEntityBalancePolicy.RestoreCurrentHealth(80f, 200f, 100f, false));
            Assert.Equal(0f, CoopEntityBalancePolicy.RestoreCurrentHealth(0f, 200f, 100f, true));

            var options = new CoopBalanceOptions
            {
                Enabled = true,
                Mode = CoopBalanceMode.PerAdditionalPlayer,
                HealthUnit = CoopBonusUnit.Percent,
                PoiseUnit = CoopBonusUnit.Flat,
                HealthBonusPerAdditionalPlayer = 50f,
                PoiseBonusPerAdditionalPlayer = 25f
            };
            Assert.Equal(150f, options.ApplyHealth(100f, 2));
            Assert.Equal(50f, options.ApplyPoise(25f, 2));
        }
    }
}

