using System;
using System.Collections.Generic;

namespace AndroidConsolizer.ButtonMapping
{
    /// <summary>
    /// Turns the buttons physically held this tick into the buttons and keys the game should see.
    /// A single-button row replaces that button. A combination row ("hold First, press Button")
    /// starts when Button goes down while First is held and lasts until Button is released; while
    /// it lasts Button does nothing else. First always keeps what it does on its own. A row's
    /// target is never fed back in as another row's source.
    /// </summary>
    public sealed class ButtonMapResolver
    {
        private static readonly PadButton[] AllButtons = (PadButton[])Enum.GetValues(typeof(PadButton));

        private readonly List<ButtonMapRow> _combinations = new List<ButtonMapRow>();
        private readonly Dictionary<PadButton, ButtonMapRow> _singles = new Dictionary<PadButton, ButtonMapRow>();
        /// <summary>The combination each held second button is serving, until that button is released.</summary>
        private readonly Dictionary<PadButton, ButtonMapRow> _active = new Dictionary<PadButton, ButtonMapRow>();
        private PadButton _previous;

        public ButtonMapResolver(IEnumerable<ButtonMapRow> rows)
        {
            foreach (ButtonMapRow row in ButtonMapParser.Normalize(rows))
            {
                if (row.IsCombination) _combinations.Add(row);
                else _singles[row.Button] = row;
            }
        }

        public bool IsEmpty => _combinations.Count == 0 && _singles.Count == 0;

        /// <summary>Call once per tick. Returns the buttons the game should see; <paramref name="keys"/>
        /// is cleared and filled with the key names to hold this tick.</summary>
        public PadButton Resolve(PadButton physical, List<string> keys)
        {
            keys?.Clear();
            PadButton output = PadButton.None;
            foreach (PadButton button in AllButtons)
            {
                if (button == PadButton.None) continue;
                if ((physical & button) == 0)
                {
                    _active.Remove(button);
                    continue;
                }

                bool pressedNow = (_previous & button) == 0;
                if (pressedNow && TryStartCombination(button, physical, out ButtonMapRow started))
                    _active[button] = started;

                if (_active.TryGetValue(button, out ButtonMapRow row) || _singles.TryGetValue(button, out row))
                    output |= Emit(row, keys);
                else
                    output |= button;
            }
            _previous = physical;
            return output;
        }

        /// <summary>Forget what was held, so no combination carries over (a settings change, the way out).</summary>
        public void Reset()
        {
            _active.Clear();
            _previous = PadButton.None;
        }

        private bool TryStartCombination(PadButton button, PadButton physical, out ButtonMapRow started)
        {
            foreach (ButtonMapRow row in _combinations)
            {
                if (row.Button == button && (physical & row.First) != 0)
                {
                    started = row;
                    return true;
                }
            }
            started = null;
            return false;
        }

        private static PadButton Emit(ButtonMapRow row, List<string> keys)
        {
            if (row.ToKey != null && keys != null && !keys.Contains(row.ToKey))
                keys.Add(row.ToKey);
            return row.ToButton;
        }
    }
}
