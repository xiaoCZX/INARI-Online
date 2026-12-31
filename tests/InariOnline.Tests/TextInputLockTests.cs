using InariOnline.Core.Input;
using InariOnline.Game.Input;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class TextInputLockTests
    {
        [Fact]
        public void TextHolds_ReleaseIndependently_AndDisposeIsIdempotent()
        {
            Assert.False(UiInputGate.TextInputActive);

            using var first = UiInputGate.TextInputHold();
            using var second = UiInputGate.TextInputHold();
            Assert.True(UiInputGate.TextInputActive);

            first.Dispose();
            first.Dispose();
            Assert.True(UiInputGate.TextInputActive);
            second.Dispose();
            Assert.False(UiInputGate.TextInputActive);
        }

        [Theory]
        [InlineData(true, true, false, false, true)]
        [InlineData(false, true, false, false, false)]
        [InlineData(false, true, true, false, true)]
        [InlineData(true, false, false, true, true)]
        [InlineData(false, false, false, true, false)]
        [InlineData(true, false, false, false, false)]
        public void Capture_FollowsFocus_SteamAndClosingFrame(bool focused, bool open, bool steam, bool closing, bool capture)
        {
            Assert.Equal(capture, UiInputGate.ShouldCaptureTextInput(focused, open, steam, closing));
        }

        [Theory]
        [InlineData(true, true, false, true)]
        [InlineData(true, false, true, false)]
        [InlineData(true, false, false, false)]
        [InlineData(false, false, true, true)]
        [InlineData(false, true, false, false)]
        public void ChatPointer_UsesTheVisibleControl_AndHistoryPassesThrough(bool editing, bool input, bool entry, bool blocked)
        {
            Assert.Equal(blocked, UiInputGate.ShouldBlockChatPointer(editing, input, entry));
        }

        [Fact]
        public void NativeLock_PreservesAnExistingLockAndNativeChanges()
        {
            var state = new InputLockState();
            state.Hold(false);
            Assert.False(state.Release());

            state.Hold(true);
            state.SetNativeInputable(false);
            Assert.False(state.Release());

            state.Hold(false);
            state.SetNativeInputable(true);
            state.Hold(false);
            Assert.True(state.Release());
            Assert.False(state.IsHeld);
            Assert.False(state.Release());
        }
    }
}
