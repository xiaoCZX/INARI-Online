using System;
using System.Collections;
using System.Reflection;
using InariOnline.Core.Rules;
using InariOnline.Game;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class MarkDetonationHookTests : IDisposable
    {
        private const BindingFlags Hook = BindingFlags.Static | BindingFlags.NonPublic;
        private static readonly Assembly GameAssembly = typeof(CoopRuntime).Assembly;
        private static readonly Type Logic = GameAssembly.GetType("InariOnline.Game.Patches.MarkHookLogic", throwOnError: true);
        private static readonly Type Patch = GameAssembly.GetType("InariOnline.Game.Patches.Patch_DamageReaction_TriggerWeakPointExplosion", throwOnError: true);
        private static readonly Type ResetPatch = GameAssembly.GetType("InariOnline.Game.Patches.Patch_EnemyWeakPoint_Reset", throwOnError: true);
        private static readonly IDictionary Explosions = (IDictionary)Logic.GetField("Explosions", Hook).GetValue(null);
        private static readonly MarkOwner Host = new MarkOwner(PlayerId.Host, 0);
        private static readonly MarkOwner Guest = new MarkOwner(new PlayerId(1), 1);

        private readonly TestWeakPoint _point = new TestWeakPoint();
        private readonly CoopNetRole _previousRole = CoopRuntime.Role;
        private readonly uint _targetId;

        public MarkDetonationHookTests()
        {
            CoopRuntime.Role = CoopNetRole.Host;
            _targetId = CoopRuntime.EntityIds.GetId(_point);
            CoopRuntime.Marks.TryAddMark(_targetId, Host);
            CoopRuntime.Marks.TryAddMark(_targetId, Guest);
        }

        [Fact]
        public void CompletedResetCommitsAllMarks()
        {
            Assert.True(TryBegin(Host, out var state));
            ResetWeakPoint();
            Patch.GetMethod("Postfix", Hook).Invoke(null, new[] { state, true });

            Finish(state);

            Assert.Equal(0, _point.WeakPoint);
            Assert.Equal(0, CoopRuntime.Marks.Count(_targetId));
        }

        [Fact]
        public void IneligibleAttackerLeavesNoStateToCommit()
        {
            var outsider = new MarkOwner(new PlayerId(2), 1);
            Assert.False(TryBegin(outsider, out var state));
            Assert.Null(state);

            Patch.GetMethod("Postfix", Hook).Invoke(null, new[] { state, false });
            Finish(state);

            Assert.Equal(2, _point.WeakPoint);
            AssertOwnersPreserved();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ExceptionRestoresWeakPointAndPreservesOwners(bool postfixRan)
        {
            Assert.True(TryBegin(Guest, out var state));
            ResetWeakPoint();
            if (postfixRan) Patch.GetMethod("Postfix", Hook).Invoke(null, new[] { state, true });

            Finish(state, new InvalidOperationException());

            Assert.Equal(2, _point.WeakPoint);
            Assert.Equal(4f, _point.ResetTime);
            AssertOwnersPreserved();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void NoOriginalCompletionPreservesOwnersEvenAfterReset(bool postfixRan)
        {
            Assert.True(TryBegin(Guest, out var state));
            ResetWeakPoint();
            if (postfixRan) Patch.GetMethod("Postfix", Hook).Invoke(null, new[] { state, false });

            Finish(state);

            AssertOwnersPreserved();
        }

        [Fact]
        public void OriginalCompletionWithoutResetPreservesOwners()
        {
            Assert.True(TryBegin(Host, out var state));
            Patch.GetMethod("Postfix", Hook).Invoke(null, new[] { state, true });

            Finish(state);

            Assert.Equal(2, _point.WeakPoint);
            AssertOwnersPreserved();
        }

        private bool TryBegin(MarkOwner owner, out object state)
        {
            var args = new object[] { _point, _targetId, owner, null };
            var allowed = (bool)Logic.GetMethod("TryBeginExplosion", Hook).Invoke(null, args);
            state = args[3];
            return allowed;
        }

        private void ResetWeakPoint()
        {
            _point.ResetWeakPoint();
            ResetPatch.GetMethod("Postfix", Hook).Invoke(null, new object[] { _point, true });
        }

        private void Finish(object state, Exception failure = null)
        {
            Patch.GetMethod("Finalizer", Hook).Invoke(null, new[] { state, failure });
            Assert.False(Explosions.Contains(_point));
        }

        private void AssertOwnersPreserved() =>
            Assert.Equal(new[] { Host.Player, Guest.Player }, CoopRuntime.Marks.GetOwners(_targetId));

        public void Dispose()
        {
            Explosions.Remove(_point);
            CoopRuntime.Marks.Reset(_targetId);
            CoopRuntime.Role = _previousRole;
        }

        private sealed class TestWeakPoint : EnemyWeakPointComponent
        {
            public TestWeakPoint()
            {
                WeakPoint = 2;
                ResetTime = 4f;
            }

            public override void ResetWeakPoint()
            {
                WeakPoint = 0;
                ResetTime = 0f;
            }

            public override void RequestWeakPoint(WeakPointInfo change)
            {
                WeakPoint += change.Amount;
                ResetTime = change.ResetTime;
            }
        }
    }
}
