using InariOnline.Core.Input;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class KeyRepeatStateTests
    {
        [Fact]
        public void Press_Fires_Immediately_Then_Repeats_After_The_Delay()
        {
            var repeat = new KeyRepeatState();

            Assert.True(repeat.Update(1000, pressed: true, held: true));
            Assert.False(repeat.Update(1399, pressed: false, held: true));
            Assert.True(repeat.Update(1400, pressed: false, held: true));
            Assert.False(repeat.Update(1449, pressed: false, held: true));
            Assert.True(repeat.Update(1450, pressed: false, held: true));
        }

        [Fact]
        public void Release_Rearms_The_Initial_Delay_And_A_Quick_Tap_Still_Fires()
        {
            var repeat = new KeyRepeatState();

            Assert.True(repeat.Update(0, pressed: true, held: true));
            Assert.False(repeat.Update(400, pressed: false, held: false));
            Assert.True(repeat.Update(401, pressed: true, held: false));
            Assert.False(repeat.Update(900, pressed: false, held: false));
            Assert.True(repeat.Update(901, pressed: true, held: true));
            Assert.False(repeat.Update(1300, pressed: false, held: true));
            Assert.True(repeat.Update(1301, pressed: false, held: true));
        }

        [Fact]
        public void Reset_Requires_A_Fresh_Press_Even_If_The_Key_Is_Still_Down()
        {
            var repeat = new KeyRepeatState();

            Assert.True(repeat.Update(0, pressed: true, held: true));
            repeat.Reset();
            Assert.False(repeat.Update(500, pressed: false, held: true));
            Assert.False(repeat.Update(501, pressed: false, held: false));
            Assert.True(repeat.Update(502, pressed: true, held: true));
        }

        [Fact]
        public void A_Late_Frame_Emits_Only_One_Repeat()
        {
            var repeat = new KeyRepeatState(initialDelayMs: 200, repeatIntervalMs: 60);
            const long lateFrame = 1_000_000_000_000;

            Assert.True(repeat.Update(0, pressed: true, held: true));
            Assert.False(repeat.Update(199, pressed: false, held: true));
            Assert.True(repeat.Update(lateFrame, pressed: false, held: true));
            Assert.False(repeat.Update(lateFrame, pressed: false, held: true));
            Assert.False(repeat.Update(lateFrame + 59, pressed: false, held: true));
            Assert.True(repeat.Update(lateFrame + 60, pressed: false, held: true));
        }
    }
}
