using System;
using System.Collections;
using System.Reflection;
using InariOnline.Core.Saves;
using InariOnline.Game.Coop;
using InariOnline.Game.Patches;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class BossChallengeNativeTests
    {
        private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;

        [Fact]
        public void ChallengeHooksAndPresentationFieldsResolveAgainstTheSupportedGame()
        {
            var descriptors = (IEnumerable)typeof(PatchRegistry).GetField("Descriptors", PrivateStatic).GetValue(null);
            int challengeHooks = 0;
            foreach (var descriptor in descriptors)
            {
                var type = descriptor.GetType();
                if (!(bool)type.GetField("BossChallenge").GetValue(descriptor)) continue;
                var patch = (Type)type.GetField("PatchType").GetValue(descriptor);
                Assert.IsAssignableFrom<MethodInfo>(patch.GetMethod("TargetMethod", PrivateStatic).Invoke(null, null));
                challengeHooks++;
            }
            Assert.True(challengeHooks > 0);
            Assert.True((bool)typeof(BossChallengeRuntime).GetMethod("CheckNativeBindings", PrivateStatic).Invoke(null, null));
            var clamp = typeof(BossChallengeRuntime).GetMethod("ClampDefenceSegmentCount", PrivateStatic);
            Assert.Equal(128, clamp.Invoke(null, new object[] { 10000 }));
            Assert.Equal(0, clamp.Invoke(null, new object[] { -4 }));
        }

        [Fact]
        public void ChallengeGuestSaveUsesTheTemporarySlotAndFreshHardDifficulty()
        {
            Assert.Equal(10, SavePaths.kBossChallengeSlot);
            Assert.Equal(99, CoopClientGame.GuestTempSaveSlot);
            var ownership = new GuestSaveOwnership();
            Assert.True(ownership.TryAcquire(out long generation));
            Assert.False(ownership.CanWrite(generation, SavePaths.kBossChallengeSlot));
            for (int slot = 0; slot < SavePaths.kSlotCount; slot++) Assert.False(ownership.CanWrite(generation, slot));

            var data = new OutGameData(GuestSaveOwnership.Slot);
            var save = typeof(BossChallengeRuntime).Assembly.GetType("InariOnline.Game.Coop.CoopGuestSave", throwOnError: true);
            save.GetMethod("ConfigureBossChallengeSave", PrivateStatic).Invoke(null, new object[] { data });
            Assert.Equal(DifficultyLevel.Hard, data.Difficulty);
            Assert.Equal(GuestSaveOwnership.Slot, data.SaveDataIndex);
            Assert.True(ownership.CanWrite(generation, data.SaveDataIndex));
            Assert.True(ownership.RequestCleanup(generation));
            Assert.False(ownership.CanWrite(generation, data.SaveDataIndex));
            Assert.False(ownership.TryAcquire(out _));
            Assert.False(ownership.CanClean(generation, slotInUse: false, writesIdle: false));
            Assert.True(ownership.CanClean(generation, slotInUse: false, writesIdle: true));
            ownership.CompleteCleanup(generation);
            Assert.True(ownership.TryAcquire(out long retryGeneration));
            Assert.NotEqual(generation, retryGeneration);
        }
    }
}
