using InariOnline.Core.Rules;
using Xunit;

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
            Assert.Equal(1, CoopEntityBalancePolicy.AuthoritativePlayerCount(0));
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

