using InariOnline.Core.Input;
using InariOnline.Mod;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class GamepadUiFocusTests
    {
        [Fact]
        public void Direction_Uses_Visual_Rows_And_Skips_Disabled_Controls()
        {
            var focus = new GamepadUiFocus(1);
            Layout(focus, ("copy", 0, 10, true), ("invite", 0, 20, false), ("close", 0, 30, true),
                ("kick", 10, 30, false), ("sync", 20, 10, true), ("settings", 20, 30, true));

            Assert.Equal("copy", focus.Id);
            Assert.True(focus.Move(GamepadDirection.Right));
            Assert.Equal("close", focus.Id);
            Assert.False(focus.Move(GamepadDirection.Right));
            Assert.True(focus.Move(GamepadDirection.Down));
            Assert.Equal("settings", focus.Id);
            Assert.True(focus.Move(GamepadDirection.Left));
            Assert.True(focus.Move(GamepadDirection.Up));
            Assert.Equal("copy", focus.Id);
        }

        [Fact]
        public void Tabs_Wrap_And_Remember_Controls_By_Id_When_Their_Order_Changes()
        {
            var focus = new GamepadUiFocus(5);
            Layout(focus, ("language", 0, 10, true), ("font", 10, 10, true));
            Assert.True(focus.Move(GamepadDirection.Down));
            Assert.True(focus.MoveTab(-1));
            Assert.Equal(4, focus.TabIndex);
            Layout(focus, ("voice", 0, 10, true), ("volume", 10, 10, true));
            Assert.True(focus.Move(GamepadDirection.Down));

            Assert.True(focus.MoveTab(1));
            Layout(focus, ("preview", 0, 10, true), ("font", 10, 10, true), ("language", 20, 10, true));
            Assert.Equal("font", focus.Id);
            Assert.True(focus.MoveTab(-1));
            Layout(focus, ("volume", 0, 10, true), ("voice", 10, 10, true));
            Assert.Equal("volume", focus.Id);
        }

        [Fact]
        public void Refresh_Cannot_Activate_A_Replacement_And_Restores_A_Temporarily_Disabled_Target()
        {
            var focus = new GamepadUiFocus(1);
            Layout(focus, ("search", 0, 10, true), ("room/20", 10, 10, true), ("settings", 20, 10, true));
            Assert.True(focus.Move(GamepadDirection.Down));
            Assert.True(focus.CanActivate("room/20"));

            Layout(focus, ("search", 0, 10, false), ("room/20", 10, 10, false), ("settings", 20, 10, true));
            Assert.Equal("settings", focus.Id);
            Assert.False(focus.CanActivate("room/20"));

            Layout(focus, ("search", 0, 10, true), ("room/30", 10, 10, true), ("room/20", 20, 10, true), ("settings", 30, 10, true));
            Assert.Equal("room/20", focus.Id);
            Assert.False(focus.CanActivate("settings"));

            Layout(focus, ("search", 0, 10, true), ("room/30", 10, 10, true), ("settings", 20, 10, true));
            Assert.Equal("search", focus.Id);
            Assert.False(focus.CanActivate("room/20"));
        }

        [Fact]
        public void Moving_From_A_Disabled_Target_Updates_The_Remembered_Control()
        {
            var focus = new GamepadUiFocus(1);
            Layout(focus, ("room/20", 0, 10, true), ("room/30", 10, 10, true), ("back", 20, 10, true));
            Layout(focus, ("room/20", 0, 10, false), ("room/30", 10, 10, true), ("back", 20, 10, true));
            Assert.Equal("room/30", focus.Id);
            Assert.True(focus.Move(GamepadDirection.Down));
            Layout(focus, ("room/20", 0, 10, true), ("room/30", 10, 10, true), ("back", 20, 10, true));
            Assert.Equal("back", focus.Id);
        }

        [Fact]
        public void Empty_And_Unavailable_Layouts_Recover_On_The_Next_Eligible_Control()
        {
            var focus = new GamepadUiFocus(2);
            Layout(focus, ("friends", 0, 10, true));
            Assert.True(focus.SetTab(1));
            Layout(focus, ("friend/20", 0, 10, false));
            Assert.Equal(-1, focus.Index);
            Assert.False(focus.Move(GamepadDirection.Down));
            Assert.False(focus.CanActivate("friend/20"));
            Layout(focus);
            Assert.Null(focus.Id);
            Layout(focus, ("back", 0, 10, true));
            Assert.Equal("back", focus.Id);
            Assert.True(focus.SetTab(0));
            Layout(focus, ("friends", 0, 10, true));
            Assert.Equal("friends", focus.Id);
        }

        [Theory]
        [InlineData(0, 100, 170, 210, 220, 110)]
        [InlineData(110, 100, 125, 165, 220, 110)]
        [InlineData(110, 100, 50, 90, 220, 50)]
        [InlineData(120, 100, 40, 190, 220, 40)]
        [InlineData(100, 100, 30, 60, 85, 0)]
        public void Scroll_Reveals_The_Control_And_Clamps_To_The_Content(
            float scroll, float viewport, float top, float bottom, float content, float expected)
        {
            Assert.Equal(expected, GamepadUiFocus.Reveal(scroll, viewport, top, bottom, content));
        }

        private static void Layout(GamepadUiFocus focus, params (string Id, float Y, float X, bool Enabled)[] items)
        {
            focus.BeginLayout();
            foreach (var item in items) focus.Add(item.Id, item.Y, item.X, item.Enabled);
            focus.Resolve();
        }
    }
}
