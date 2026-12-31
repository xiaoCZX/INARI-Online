using System.Collections.Generic;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;

namespace InariOnline.Core.Net
{
    /// <summary>Visuals sent by one player during one scene visit.</summary>
    internal sealed class ShurikenFxState
    {
        private readonly Dictionary<ulong, byte> _active = new Dictionary<ulong, byte>();
        private ulong _lastVisualId;

        public IEnumerable<ulong> VisualIds => _active.Keys;

        public bool TryApply(ShurikenFxMsg fx)
        {
            if (fx.Kind == ShurikenFxMsg.Dash) return true;
            if (fx.Kind == ShurikenFxMsg.Remove) return _active.Remove(fx.VisualId);

            if (_active.TryGetValue(fx.VisualId, out var previous))
            {
                if (previous == ShurikenFxMsg.Stick || fx.Kind == ShurikenFxMsg.Throw) return false;
            }
            else
            {
                // New IDs increase for each launch. Remember removed IDs without storing tombstones.
                if (fx.VisualId <= _lastVisualId) return false;
                _lastVisualId = fx.VisualId;
                if (_active.Count >= CombatPolicy.MaxKunaiVisualsPerPlayer) return false;
            }

            // A stick can reach the host after its flight was too old to display.
            _active[fx.VisualId] = fx.Kind;
            return true;
        }

        public void Clear()
        {
            _active.Clear();
            _lastVisualId = 0;
        }
    }
}
