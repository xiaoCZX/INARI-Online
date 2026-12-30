using InariOnline.Mod;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class GamepadGestureStateTests
    {
        [Fact]
        public void PressFiresOnceUntilRelease()
        {
            var gesture = new GamepadGestureState();

            Assert.True(gesture.Sample(true, true, 0, 10));
            Assert.True(gesture.IsHeld);
            Assert.False(gesture.Sample(true, true, 0, 12));
            Assert.False(gesture.Sample(false, true, 0, 13));
            Assert.False(gesture.IsHeld);
            Assert.True(gesture.Sample(true, true, 0, 14));
        }

        [Fact]
        public void HoldMeasuresContinuousTimeAndCanBeRecognizedOnRelease()
        {
            var gesture = new GamepadGestureState();

            Assert.False(gesture.Sample(true, true, 350, 50));
            Assert.False(gesture.Sample(false, true, 350, 100));
            Assert.False(gesture.Sample(true, true, 350, 200));
            Assert.False(gesture.Sample(true, true, 350, 549));
            Assert.True(gesture.Sample(false, true, 350, 550));
            Assert.False(gesture.IsHeld);
        }

        [Fact]
        public void GestureRequiresFreshPressAfterContextChangesOrReset()
        {
            var gesture = new GamepadGestureState();

            Assert.False(gesture.Sample(true, false, 350, 0));
            Assert.False(gesture.Sample(true, true, 350, 600));
            Assert.False(gesture.Sample(false, true, 350, 601));
            Assert.False(gesture.Sample(true, true, 350, 602));
            Assert.True(gesture.Sample(true, true, 350, 952));
            Assert.True(gesture.IsHeld);
            gesture.Reset(down: true);
            Assert.False(gesture.IsHeld);
            Assert.False(gesture.Sample(true, true, 0, 1000));
            Assert.False(gesture.Sample(false, true, 0, 1001));
            Assert.True(gesture.Sample(true, true, 0, 1002));
        }

        [Fact]
        public void DiagnosticsCanCancelThePendingSingleButtonToggle()
        {
            var panelToggle = new GamepadGestureState();

            Assert.False(panelToggle.Sample(true, true, 0, 0, fireOnRelease: true));
            Assert.True(panelToggle.IsArmed);
            Assert.False(panelToggle.Sample(true, false, 0, 50, fireOnRelease: true));
            Assert.False(panelToggle.Sample(true, true, 0, 70, fireOnRelease: true));
            Assert.False(panelToggle.Sample(false, true, 0, 90, fireOnRelease: true));

            Assert.False(panelToggle.Sample(true, true, 0, 100, fireOnRelease: true));
            Assert.True(panelToggle.Sample(false, true, 0, 110, fireOnRelease: true));
        }
    }
}
