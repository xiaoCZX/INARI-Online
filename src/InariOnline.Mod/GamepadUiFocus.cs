using System;
using System.Collections.Generic;
using InariOnline.Core.Input;

namespace InariOnline.Mod
{
    internal sealed class GamepadUiFocus
    {
        private readonly GamepadFocusModel _rows;
        private readonly GamepadFocusModel _columns = new GamepadFocusModel();
        private readonly string[] _rememberedIds;
        private readonly List<int> _rowStarts = new List<int>();
        private readonly List<bool> _disabledRows = new List<bool>();
        private readonly List<bool> _disabledColumns = new List<bool>();
        private readonly List<(string Id, int Row, float X, bool Enabled)> _items =
            new List<(string Id, int Row, float X, bool Enabled)>();
        private float _rowY;

        public int TabIndex => _rows.TabIndex;
        public int TabCount => _rows.TabCount;
        public int Index { get; private set; } = -1;
        public string Id => Index >= 0 ? _items[Index].Id : null;

        public GamepadUiFocus(int tabs)
        {
            _rows = new GamepadFocusModel(tabs);
            _rememberedIds = new string[tabs];
        }

        public bool SetTab(int tab) => _rows.SetTab(tab);
        public bool MoveTab(int delta) => _rows.MoveTab(delta);

        public void BeginLayout()
        {
            Index = -1;
            _items.Clear();
            _rowStarts.Clear();
            _disabledRows.Clear();
        }

        // Controls are registered in drawing order. Controls drawn at the same Y share a row.
        public void Add(string id, float y, float centerX, bool enabled)
        {
            if (_rowStarts.Count == 0 || y != _rowY)
            {
                _rowY = y;
                _rowStarts.Add(_items.Count);
                _disabledRows.Add(true);
            }
            int row = _rowStarts.Count - 1;
            if (enabled) _disabledRows[row] = false;
            _items.Add((id, row, centerX, enabled));
        }

        public void Resolve()
        {
            string remembered = _rememberedIds[TabIndex];
            int saved = _items.FindIndex(item => item.Id == remembered);
            _rows.SetItems(_rowStarts.Count, disabled: _disabledRows);
            if (_rows.FocusIndex >= 0)
            {
                _rows.SetFocus(saved >= 0 ? _items[saved].Row : 0);
                SelectColumn(saved >= 0 ? _items[saved].X : float.NegativeInfinity);
            }

            // Temporarily unavailable controls can regain focus after a refresh, unless the player moved away.
            if (saved < 0) RememberFocus();
        }

        public bool Move(GamepadDirection direction)
        {
            if (Index < 0) return false;
            if (direction is GamepadDirection.Up or GamepadDirection.Down)
            {
                if (!_rows.Move(direction)) return false;
                SelectColumn(_items[Index].X);
            }
            else
            {
                if (!_columns.Move(direction)) return false;
                Index = _rowStarts[_rows.FocusIndex] + _columns.FocusIndex;
            }
            RememberFocus();
            return true;
        }

        public bool CanActivate(string visibleId) => visibleId != null && Id == visibleId;

        private void SelectColumn(float x)
        {
            int row = _rows.FocusIndex;
            int start = _rowStarts[row];
            int end = row + 1 < _rowStarts.Count ? _rowStarts[row + 1] : _items.Count;
            int closest = -1;
            float distance = float.PositiveInfinity;
            _disabledColumns.Clear();
            for (int i = start; i < end; i++)
            {
                var item = _items[i];
                _disabledColumns.Add(!item.Enabled);
                float gap = Math.Abs(item.X - x);
                if (!item.Enabled || (closest >= 0 && gap >= distance)) continue;
                closest = i - start;
                distance = gap;
            }
            _columns.SetItems(end - start, columns: end - start, disabled: _disabledColumns);
            _columns.SetFocus(closest, clamp: false);
            Index = start + _columns.FocusIndex;
        }

        private void RememberFocus() => _rememberedIds[TabIndex] = Id;

        internal static float Reveal(float scroll, float viewportHeight, float top, float bottom, float contentHeight)
        {
            float target = Math.Min(top, Math.Max(scroll, bottom - viewportHeight));
            return Math.Clamp(target, 0f, Math.Max(0f, contentHeight - viewportHeight));
        }
    }
}
