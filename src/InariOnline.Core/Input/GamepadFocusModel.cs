using System;
using System.Collections.Generic;

namespace InariOnline.Core.Input
{
    public enum GamepadDirection { Up, Down, Left, Right }

    public enum GamepadFocusAction { None, Activate, Back }

    public readonly struct GamepadFocusResult
    {
        public GamepadFocusAction Action { get; }
        public int TabIndex { get; }
        public int FocusIndex { get; }

        internal GamepadFocusResult(GamepadFocusAction action, int tabIndex, int focusIndex)
        {
            Action = action;
            TabIndex = tabIndex;
            FocusIndex = focusIndex;
        }
    }

    public sealed class GamepadFocusModel
    {
        private sealed class Tab
        {
            public int Count;
            public int Columns = 1;
            public bool[] Disabled;
            public int FocusIndex = -1;

            public bool IsEnabled(int index) => index >= 0 && index < Count && (Disabled == null || !Disabled[index]);
        }

        private readonly Tab[] _tabs;
        private Tab CurrentTab => _tabs[TabIndex];

        public int TabCount => _tabs.Length;
        public int TabIndex { get; private set; }
        public int FocusIndex => CurrentTab.FocusIndex;
        public bool WrapItems { get; }
        public bool WrapTabs { get; }

        public GamepadFocusModel(int tabCount = 1, bool wrapItems = false, bool wrapTabs = true)
        {
            if (tabCount < 1) throw new ArgumentOutOfRangeException(nameof(tabCount));
            _tabs = new Tab[tabCount];
            for (int i = 0; i < _tabs.Length; i++) _tabs[i] = new Tab();
            WrapItems = wrapItems;
            WrapTabs = wrapTabs;
        }

        /// <summary>Updates the active tab's row-major layout and preserves its enabled focus.</summary>
        public void SetItems(int count, int columns = 1, IReadOnlyList<bool> disabled = null)
        {
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            if (columns < 1) throw new ArgumentOutOfRangeException(nameof(columns));
            if (disabled != null && disabled.Count != count)
                throw new ArgumentException("Supply one disabled flag per item.", nameof(disabled));

            var tab = CurrentTab;
            if (disabled == null)
            {
                tab.Disabled = null;
            }
            else
            {
                if (tab.Disabled == null || tab.Disabled.Length != count) tab.Disabled = new bool[count];
                for (int i = 0; i < count; i++) tab.Disabled[i] = disabled[i];
            }
            tab.Count = count;
            tab.Columns = columns;
            if (!tab.IsEnabled(tab.FocusIndex)) tab.FocusIndex = FindEnabledFrom(tab, tab.FocusIndex);
        }

        /// <summary>Returns whether focus changed. Clamping prefers the next enabled item, then the previous one.</summary>
        public bool SetFocus(int index, bool clamp = true)
        {
            var tab = CurrentTab;
            if (clamp) index = FindEnabledFrom(tab, index);
            if (!tab.IsEnabled(index) || index == tab.FocusIndex) return false;
            tab.FocusIndex = index;
            return true;
        }

        /// <summary>Moves along one row or column, skipping disabled cells and wrapping within that axis if enabled.</summary>
        public bool Move(GamepadDirection direction)
        {
            var tab = CurrentTab;
            bool vertical = direction == GamepadDirection.Up || direction == GamepadDirection.Down;
            int step = direction switch
            {
                GamepadDirection.Up => -tab.Columns,
                GamepadDirection.Down => tab.Columns,
                GamepadDirection.Left => -1,
                GamepadDirection.Right => 1,
                _ => throw new ArgumentOutOfRangeException(nameof(direction))
            };
            int origin = tab.FocusIndex;
            if (origin < 0) return false;

            int column = origin % tab.Columns;
            int rowStart = origin - column;
            int first = vertical ? column : rowStart;
            int last = vertical
                ? (tab.Count - 1 - first) / tab.Columns * tab.Columns + first
                : rowStart + Math.Min(tab.Columns, tab.Count - rowStart) - 1;
            int edge = step > 0 ? last : first;
            int index = origin;
            do
            {
                if (index == edge)
                {
                    if (!WrapItems) return false;
                    index = step > 0 ? first : last;
                }
                else
                {
                    index += step;
                }

                if (index != origin && tab.IsEnabled(index))
                {
                    tab.FocusIndex = index;
                    return true;
                }
            } while (index != origin);
            return false;
        }

        public bool SetTab(int index)
        {
            if (index < 0 || index >= TabCount) throw new ArgumentOutOfRangeException(nameof(index));
            if (index == TabIndex) return false;
            TabIndex = index;
            return true;
        }

        public bool MoveTab(int delta)
        {
            if (delta != -1 && delta != 1) throw new ArgumentOutOfRangeException(nameof(delta));
            int index = TabIndex + delta;
            if (index >= 0 && index < TabCount) return SetTab(index);
            return WrapTabs && SetTab(delta > 0 ? 0 : TabCount - 1);
        }

        public GamepadFocusResult Activate() => new GamepadFocusResult(
            FocusIndex >= 0 ? GamepadFocusAction.Activate : GamepadFocusAction.None, TabIndex, FocusIndex);

        public GamepadFocusResult Back() => new GamepadFocusResult(GamepadFocusAction.Back, TabIndex, FocusIndex);

        private static int FindEnabledFrom(Tab tab, int index)
        {
            if (tab.Count == 0) return -1;
            index = Math.Clamp(index, 0, tab.Count - 1);
            for (int i = index; i < tab.Count; i++)
                if (tab.IsEnabled(i)) return i;
            for (int i = index - 1; i >= 0; i--)
                if (tab.IsEnabled(i)) return i;
            return -1;
        }
    }
}
