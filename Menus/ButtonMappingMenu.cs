using System;
using System.Collections.Generic;
using System.Linq;
using AndroidConsolizer.ButtonMapping;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using StardewValley;
using StardewValley.Menus;

namespace AndroidConsolizer.Menus
{
    /// <summary>
    /// The button mapping screen: every controller button with what it acts as, the combinations in a
    /// strip below, and Add a combination / Reset all / Done. While it is open the controller passes
    /// through unmapped (<see cref="ButtonMapService.Listening"/>), so the screen can always be worked
    /// and a combination is recorded as the controller really sends it. Every change is saved at once.
    /// Drawing is in ButtonMappingMenu.Draw.cs.
    /// </summary>
    internal sealed partial class ButtonMappingMenu : IClickableMenu
    {
        private enum Mode { Table, PickTarget, PickKey, Capture }

        /// <summary>One thing the cursor can rest on: where it is drawn and what choosing it does.</summary>
        private sealed class Cell
        {
            public Rectangle Bounds;
            public string Label;
            public PadButton Chip;          // drawn as a button chip when not None
            public PadButton Chip2;         // second chip of a combination
            public string Value;            // text after the chip(s)
            public PadButton ValueChip;     // or a button chip after them
            public bool Dim;                // "itself"
            public Action Choose;
        }

        internal static readonly PadButton[] Buttons =
        {
            PadButton.A, PadButton.B, PadButton.X, PadButton.Y,
            PadButton.LeftShoulder, PadButton.RightShoulder, PadButton.LeftTrigger, PadButton.RightTrigger,
            PadButton.LeftStick, PadButton.RightStick, PadButton.Start, PadButton.Back,
            PadButton.DPadUp, PadButton.DPadDown, PadButton.DPadLeft, PadButton.DPadRight,
        };

        private const int RowsPerColumn = 8;
        private const int TableColumns = 2;
        private const int CaptureTimeoutTicks = 480;   // eight seconds with nothing recorded

        // Player-facing words: placeholders until Jeff rewrites them.
        private const string Title = "Button mapping";
        private const string EscapeNote = "Lost your buttons? Hold Start and Back for five seconds to switch mapping off.";
        private const string Itself = "itself";
        private const string Nothing = "nothing";
        private const string KeyWord = "key ";
        private const string HeldTogether = "Held together";
        private const string AddCombination = "Add a combination";
        private const string ResetAll = "Reset all";
        private const string Done = "Done";
        private const string MappingOn = "Mapping: on";
        private const string MappingOff = "Mapping: off";
        private const string CapturePrompt = "Hold one button, then press another.";
        private const string CaptureCancelHint = "Wait a few seconds to cancel.";
        private const string ActsAs = "acts as:";
        private const string PickItself = "Itself";
        private const string PickNothing = "Nothing";
        private const string PickKeyboard = "A keyboard key";
        private const string PickRemove = "Remove";
        private const string PickCancel = "Cancel";

        private static readonly (string Label, string Key)[] KeyChoices = BuildKeyChoices();

        private readonly List<ButtonMapRow> _rows = new List<ButtonMapRow>();
        private readonly List<ButtonMapEntry> _unreadable = new List<ButtonMapEntry>();
        private readonly List<Cell> _cells = new List<Cell>();
        private int _columns = 1;           // grid width of the current mode's cells (pickers)
        private int _selected;
        private Mode _mode = Mode.Table;

        /// <summary>The row being edited in the pickers: First is None for a single button.</summary>
        private PadButton _editFirst, _editButton;
        private bool _editExists;

        private PadButton _capturePrevious;
        private int _captureTicks;

        public ButtonMappingMenu()
            : base(0, 0, Game1.uiViewport.Width, Game1.uiViewport.Height)
        {
            ButtonMapService.Listening = true;
            ReadRows();
            Layout();
        }

        // ---------- rows ----------

        private void ReadRows()
        {
            _rows.Clear();
            _unreadable.Clear();
            foreach (ButtonMapEntry entry in ModEntry.Config.ButtonMappings ?? new List<ButtonMapEntry>())
            {
                if (entry != null && ButtonMapParser.TryParse(entry.From, entry.To, out ButtonMapRow row, out _))
                    _rows.Add(row);
                else if (entry != null)
                    _unreadable.Add(entry);
            }
            List<ButtonMapRow> kept = ButtonMapParser.Normalize(_rows);
            _rows.Clear();
            _rows.AddRange(kept);
        }

        /// <summary>Write the rows to the settings and the file, and hand them to the mapping.</summary>
        private void SaveRows()
        {
            var entries = _rows
                .Select(r => new ButtonMapEntry { From = ButtonMapParser.FormatFrom(r), To = ButtonMapParser.FormatTo(r) })
                .Concat(_unreadable)
                .ToList();
            ModEntry.Config.ButtonMappings = entries;
            ButtonMapService.Save();
        }

        private ButtonMapRow Find(PadButton first, PadButton button)
            => _rows.Find(r => r.First == first && r.Button == button);

        private void SetRow(PadButton first, PadButton button, PadButton toButton, string toKey)
        {
            _rows.RemoveAll(r => r.First == first && r.Button == button);
            _rows.Add(new ButtonMapRow(first, button, toButton, toKey));
            SaveRows();
        }

        private void RemoveRow(PadButton first, PadButton button)
        {
            if (_rows.RemoveAll(r => r.First == first && r.Button == button) > 0)
                SaveRows();
        }

        // ---------- modes ----------

        private void Show(Mode mode, int selected = 0)
        {
            _mode = mode;
            Layout();
            _selected = Math.Max(0, Math.Min(selected, _cells.Count - 1));
            Game1.playSound("smallSelect");
        }

        private void EditRow(PadButton first, PadButton button)
        {
            _editFirst = first;
            _editButton = button;
            _editExists = Find(first, button) != null;
            Show(Mode.PickTarget);
        }

        private void StartCapture()
        {
            _capturePrevious = ButtonMapService.LastPhysical;
            _captureTicks = 0;
            Show(Mode.Capture);
        }

        private void ChooseTarget(PadButton toButton, string toKey)
        {
            SetRow(_editFirst, _editButton, toButton, toKey);
            Show(Mode.Table, TableIndexOf(_editFirst, _editButton));
        }

        private void ChooseRemove()
        {
            RemoveRow(_editFirst, _editButton);
            Show(Mode.Table, TableIndexOf(_editFirst, _editButton));
        }

        /// <summary>Where a row sits among the table's cells, so the cursor returns to it.</summary>
        private int TableIndexOf(PadButton first, PadButton button)
        {
            if (first == PadButton.None)
                return Math.Max(0, Array.IndexOf(Buttons, button));
            int combo = Combinations().FindIndex(r => r.First == first && r.Button == button);
            return combo >= 0 ? Buttons.Length + combo : 0;
        }

        private List<ButtonMapRow> Combinations() => _rows.Where(r => r.IsCombination).ToList();

        private void Back()
        {
            switch (_mode)
            {
                case Mode.Table:
                    exitThisMenu();
                    break;
                case Mode.PickKey:
                    Show(Mode.PickTarget);
                    break;
                default:
                    Show(Mode.Table, TableIndexOf(_editFirst, _editButton));
                    break;
            }
        }

        // ---------- input ----------

        public override bool readyToClose() => false;      // B is handled here, per mode

        /// <summary>The game otherwise turns every A press into a click at the cursor as well
        /// (Game1.updateActiveMenu), which would choose twice.</summary>
        public override bool areGamePadControlsImplemented() => true;

        public override void receiveKeyPress(Keys key) { }

        public override void receiveGamePadButton(Buttons b)
        {
            if (_mode == Mode.Capture) return;              // update() reads the raw buttons instead
            switch (b)
            {
                case Microsoft.Xna.Framework.Input.Buttons.DPadUp:
                case Microsoft.Xna.Framework.Input.Buttons.LeftThumbstickUp: Move(0, -1); break;
                case Microsoft.Xna.Framework.Input.Buttons.DPadDown:
                case Microsoft.Xna.Framework.Input.Buttons.LeftThumbstickDown: Move(0, 1); break;
                case Microsoft.Xna.Framework.Input.Buttons.DPadLeft:
                case Microsoft.Xna.Framework.Input.Buttons.LeftThumbstickLeft: Move(-1, 0); break;
                case Microsoft.Xna.Framework.Input.Buttons.DPadRight:
                case Microsoft.Xna.Framework.Input.Buttons.LeftThumbstickRight: Move(1, 0); break;
                case Microsoft.Xna.Framework.Input.Buttons.A: ChooseSelected(); break;
                case Microsoft.Xna.Framework.Input.Buttons.B: Back(); break;
            }
        }

        public override void receiveLeftClick(int x, int y, bool playSound = true)
        {
            if (_mode == Mode.Capture)
            {
                Show(Mode.Table);                           // a tap cancels the recording
                return;
            }
            int hit = _cells.FindIndex(c => c.Bounds.Contains(x, y));
            if (hit < 0) return;
            _selected = hit;
            ChooseSelected();
        }

        private void ChooseSelected()
        {
            if (_selected >= 0 && _selected < _cells.Count)
                _cells[_selected].Choose?.Invoke();
        }

        private void Move(int dx, int dy)
        {
            int next = _mode == Mode.Table ? MoveInTable(dx, dy) : MoveInGrid(dx, dy);
            if (next == _selected || next < 0 || next >= _cells.Count) return;
            _selected = next;
            Game1.playSound("shiny4");
        }

        /// <summary>Pickers are a plain grid, <see cref="_columns"/> wide.</summary>
        private int MoveInGrid(int dx, int dy)
        {
            int next = _selected + dx + dy * _columns;
            if (dx != 0 && next / _columns != _selected / _columns) return _selected;   // no wrap at a row's end
            return next >= 0 && next < _cells.Count ? next : _selected;
        }

        /// <summary>The table: two columns of buttons, then the combinations in a row, then the three
        /// buttons at the bottom.</summary>
        private int MoveInTable(int dx, int dy)
        {
            int combos = Combinations().Count;
            int firstCombo = Buttons.Length;
            int firstFooter = firstCombo + combos;
            int i = _selected;

            if (i < firstCombo)
            {
                int column = i / RowsPerColumn, row = i % RowsPerColumn;
                if (dx != 0)
                {
                    int target = column + dx;
                    return target >= 0 && target < TableColumns ? target * RowsPerColumn + row : i;
                }
                if (dy < 0) return row > 0 ? i - 1 : i;
                if (row < RowsPerColumn - 1) return i + 1;
                return combos > 0 ? firstCombo : (column == 0 ? firstFooter : _cells.Count - 1);
            }
            if (i < firstFooter)
            {
                if (dx != 0) return Math.Max(firstCombo, Math.Min(firstFooter - 1, i + dx));
                return dy < 0 ? RowsPerColumn - 1 : firstFooter;
            }
            if (dx != 0) return Math.Max(firstFooter, Math.Min(_cells.Count - 1, i + dx));
            if (dy < 0) return combos > 0 ? firstCombo : (i == _cells.Count - 1 ? Buttons.Length - 1 : RowsPerColumn - 1);
            return i;
        }

        public override void update(GameTime time)
        {
            base.update(time);
            if (_mode != Mode.Capture) return;

            PadButton now = ButtonMapService.LastPhysical;
            PadButton pressed = now & ~_capturePrevious;
            PadButton heldBefore = now & _capturePrevious;
            _capturePrevious = now;

            // Exactly one button newly pressed while exactly one other was already held.
            if (IsSingle(pressed) && IsSingle(heldBefore))
            {
                EditRow(heldBefore, pressed);
                return;
            }
            if (++_captureTicks >= CaptureTimeoutTicks)
                Show(Mode.Table);
        }

        private static bool IsSingle(PadButton set) => set != PadButton.None && (set & (set - 1)) == 0;

        protected override void cleanupBeforeExit()
        {
            ButtonMapService.Listening = false;
            base.cleanupBeforeExit();
        }

        public override void gameWindowSizeChanged(Rectangle oldBounds, Rectangle newBounds)
        {
            base.gameWindowSizeChanged(oldBounds, newBounds);
            width = Game1.uiViewport.Width;
            height = Game1.uiViewport.Height;
            Layout();
        }

        // ---------- names ----------

        internal static string Name(PadButton button) => button switch
        {
            PadButton.LeftShoulder => "LB",
            PadButton.RightShoulder => "RB",
            PadButton.LeftTrigger => "LT",
            PadButton.RightTrigger => "RT",
            PadButton.LeftStick => "L3",
            PadButton.RightStick => "R3",
            PadButton.DPadUp => "D-pad up",
            PadButton.DPadDown => "D-pad down",
            PadButton.DPadLeft => "D-pad left",
            PadButton.DPadRight => "D-pad right",
            _ => button.ToString(),
        };

        private static string KeyLabel(string key)
        {
            foreach ((string label, string name) in KeyChoices)
                if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase)) return label;
            return key;
        }

        private static (string, string)[] BuildKeyChoices()
        {
            var keys = new List<(string, string)>();
            for (char c = 'A'; c <= 'Z'; c++) keys.Add((c.ToString(), c.ToString()));
            for (int n = 0; n <= 9; n++) keys.Add((n.ToString(), "D" + n));
            for (int n = 1; n <= 12; n++) keys.Add(("F" + n, "F" + n));
            keys.Add(("Space", "Space"));
            keys.Add(("Tab", "Tab"));
            keys.Add(("Enter", "Enter"));
            keys.Add(("Esc", "Escape"));
            return keys.ToArray();
        }
    }
}
