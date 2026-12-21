using System;
using System.Collections.Generic;
using AndroidConsolizer.ButtonMapping;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewValley;
using StardewValley.Menus;

namespace AndroidConsolizer.Menus
{
    internal sealed partial class ButtonMappingMenu
    {
        private const int ReferenceHeight = 1080;       // the sizes below are for a screen this tall
        private const float MinScale = 0.55f;
        private const int Margin = 32;
        private const int Padding = 40;
        private const int HeaderHeight = 150;
        private const int FooterHeight = 96;
        private const int ComboStripHeight = 84;
        private const int ChipPadX = 18;
        private const int Gap = 14;
        private const int PickerColumns = 4;
        private const int KeyColumns = 13;
        private const int PickerRowHeight = 76;

        private static readonly Rectangle BoxSource = new Rectangle(0, 256, 60, 60);        // Game1.menuTexture
        private static readonly Rectangle ButtonSource = new Rectangle(432, 439, 9, 9);     // Game1.mouseCursors
        private static readonly Color ChipColor = new Color(60, 60, 70);
        private static readonly Color SelectedColor = Color.White * 0.55f;
        private static readonly Color HeldColor = Color.LimeGreen * 0.35f;

        private float _scale = 1f;
        private Rectangle _panel, _pickerBox;
        private int _comboLabelY;

        private int S(int size) => (int)(size * _scale);

        private Vector2 Measure(string text) => Game1.dialogueFont.MeasureString(text) * _scale;

        private int ChipWidth(PadButton button) => (int)Measure(Name(button)).X + S(ChipPadX) * 2;

        // ---------- layout ----------

        private void Layout()
        {
            _scale = Math.Max(MinScale, Math.Min(1f, height / (float)ReferenceHeight));
            _panel = new Rectangle(S(Margin), S(Margin), width - S(Margin) * 2, height - S(Margin) * 2);
            _cells.Clear();
            switch (_mode)
            {
                case Mode.Table: LayoutTable(); break;
                case Mode.PickTarget: LayoutTargetPicker(); break;
                case Mode.PickKey: LayoutKeyPicker(); break;
                case Mode.Capture:
                    int boxWidth = Math.Min(_panel.Width - S(Padding) * 2, S(1200));
                    int boxHeight = S(Padding) * 2 + S(PickerRowHeight) * 3;
                    _pickerBox = new Rectangle((width - boxWidth) / 2, (height - boxHeight) / 2, boxWidth, boxHeight);
                    break;
            }
            if (_selected >= _cells.Count) _selected = Math.Max(0, _cells.Count - 1);
        }

        private void LayoutTable()
        {
            int left = _panel.X + S(Padding);
            int top = _panel.Y + S(HeaderHeight);
            int footerTop = _panel.Bottom - S(FooterHeight);
            int stripTop = footerTop - S(ComboStripHeight);
            int rowHeight = (stripTop - top) / RowsPerColumn;
            int columnWidth = (_panel.Width - S(Padding) * 2) / TableColumns;

            for (int i = 0; i < Buttons.Length; i++)
            {
                PadButton button = Buttons[i];
                ButtonMapRow row = Find(PadButton.None, button);
                var cell = new Cell
                {
                    Bounds = new Rectangle(left + (i / RowsPerColumn) * columnWidth, top + (i % RowsPerColumn) * rowHeight, columnWidth - S(Gap), rowHeight - 4),
                    Chip = button,
                    Choose = () => EditRow(PadButton.None, button),
                };
                Describe(cell, row);
                _cells.Add(cell);
            }

            _comboLabelY = stripTop + S(Gap);
            int x = left + (int)Measure(HeldTogether).X + S(Gap) * 3;
            foreach (ButtonMapRow combo in Combinations())
            {
                PadButton first = combo.First, button = combo.Button;
                var cell = new Cell { Chip = first, Chip2 = button, Choose = () => EditRow(first, button) };
                Describe(cell, combo);
                int valueWidth = cell.ValueChip != PadButton.None ? ChipWidth(cell.ValueChip) : (int)Measure(cell.Value).X;
                int cellWidth = ChipWidth(first) + (int)Measure("+").X + ChipWidth(button) + (int)Measure("=").X + valueWidth + S(Gap) * 6;
                cell.Bounds = new Rectangle(x, stripTop + 4, cellWidth, S(ComboStripHeight) - 8);
                _cells.Add(cell);
                x += cellWidth + S(Gap);
            }

            int buttonTop = footerTop + S(Gap);
            int buttonHeight = S(FooterHeight) - S(Gap) * 2;
            int addWidth = (int)Measure(AddCombination).X + S(Padding) * 2;
            int resetWidth = (int)Measure(ResetAll).X + S(Padding) * 2;
            int doneWidth = (int)Measure(Done).X + S(Padding) * 3;
            _cells.Add(new Cell { Label = AddCombination, Bounds = new Rectangle(left, buttonTop, addWidth, buttonHeight), Choose = StartCapture });
            _cells.Add(new Cell
            {
                Label = ResetAll,
                Bounds = new Rectangle(left + addWidth + S(Gap) * 2, buttonTop, resetWidth, buttonHeight),
                Choose = () => { _rows.Clear(); SaveRows(); Show(Mode.Table); },
            });
            // Switched off by the Start + Back hold (or by hand): this is where it goes back on.
            string onOff = ModEntry.Config.EnableButtonMapping ? MappingOn : MappingOff;
            int onOffWidth = (int)Math.Max(Measure(MappingOn).X, Measure(MappingOff).X) + S(Padding) * 2;
            _cells.Add(new Cell
            {
                Label = onOff,
                Bounds = new Rectangle(left + addWidth + resetWidth + S(Gap) * 4, buttonTop, onOffWidth, buttonHeight),
                Choose = () =>
                {
                    ModEntry.Config.EnableButtonMapping = !ModEntry.Config.EnableButtonMapping;
                    ButtonMapService.Save();
                    int keep = _selected;
                    Show(Mode.Table, keep);
                },
            });
            _cells.Add(new Cell { Label = Done, Bounds = new Rectangle(_panel.Right - S(Padding) - doneWidth, buttonTop, doneWidth, buttonHeight), Choose = exitThisMenuNoSound });
        }

        private void exitThisMenuNoSound() => exitThisMenu();

        /// <summary>What a row's right-hand side shows.</summary>
        private static void Describe(Cell cell, ButtonMapRow row)
        {
            if (row == null) { cell.Value = Itself; cell.Dim = true; }
            else if (row.ToKey != null) cell.Value = KeyWord + KeyLabel(row.ToKey);
            else if (row.ToButton != PadButton.None) cell.ValueChip = row.ToButton;
            else cell.Value = Nothing;
        }

        private void LayoutTargetPicker()
        {
            _columns = PickerColumns;
            int boxWidth = Math.Min(_panel.Width - S(Padding) * 2, S(1400));
            int cellWidth = (boxWidth - S(Padding) * 2) / PickerColumns;
            int rows = (3 + Buttons.Length + PickerColumns - 1) / PickerColumns;
            int boxHeight = S(Padding) * 2 + S(PickerRowHeight) * (rows + 1);
            _pickerBox = new Rectangle((width - boxWidth) / 2, (height - boxHeight) / 2, boxWidth, boxHeight);

            var choices = new List<Cell>();
            if (_editFirst == PadButton.None)
                choices.Add(new Cell { Label = PickItself, Choose = ChooseRemove });
            else
                choices.Add(new Cell { Label = _editExists ? PickRemove : PickCancel, Choose = ChooseRemove });
            choices.Add(new Cell { Label = PickNothing, Choose = () => ChooseTarget(PadButton.None, null) });
            choices.Add(new Cell { Label = PickKeyboard, Choose = () => Show(Mode.PickKey) });
            foreach (PadButton button in Buttons)
            {
                PadButton target = button;
                choices.Add(new Cell { Chip = target, Choose = () => ChooseTarget(target, null) });
            }
            PlaceGrid(choices, PickerColumns, cellWidth);
        }

        private void LayoutKeyPicker()
        {
            _columns = KeyColumns;
            int boxWidth = Math.Min(_panel.Width - S(Padding) * 2, S(1500));
            int cellWidth = (boxWidth - S(Padding) * 2) / KeyColumns;
            int rows = (KeyChoices.Length + KeyColumns - 1) / KeyColumns;
            int boxHeight = S(Padding) * 2 + S(PickerRowHeight) * (rows + 1);
            _pickerBox = new Rectangle((width - boxWidth) / 2, (height - boxHeight) / 2, boxWidth, boxHeight);

            var choices = new List<Cell>();
            foreach ((string label, string key) in KeyChoices)
            {
                string chosen = key;
                choices.Add(new Cell { Label = label, Choose = () => ChooseTarget(PadButton.None, chosen) });
            }
            PlaceGrid(choices, KeyColumns, cellWidth);
        }

        /// <summary>Lay cells out in rows under the picker's heading line.</summary>
        private void PlaceGrid(List<Cell> choices, int columns, int cellWidth)
        {
            int left = _pickerBox.X + S(Padding);
            int top = _pickerBox.Y + S(Padding) + S(PickerRowHeight);
            for (int i = 0; i < choices.Count; i++)
            {
                choices[i].Bounds = new Rectangle(left + (i % columns) * cellWidth, top + (i / columns) * S(PickerRowHeight), cellWidth - S(Gap) / 2, S(PickerRowHeight) - S(Gap) / 2);
                _cells.Add(choices[i]);
            }
        }

        // ---------- drawing ----------

        public override void draw(SpriteBatch b)
        {
            b.Draw(Game1.fadeToBlackRect, new Rectangle(0, 0, width, height), Color.Black * 0.6f);
            drawTextureBox(b, Game1.menuTexture, BoxSource, _panel.X, _panel.Y, _panel.Width, _panel.Height, Color.White);

            int left = _panel.X + S(Padding);
            Text(b, Title, left, _panel.Y + S(Padding) - S(8), Game1.textColor, 1.3f);
            Text(b, EscapeNote, left, _panel.Y + S(Padding) + S(58), Game1.textColor * 0.7f, 0.7f);

            if (_mode == Mode.Table)
            {
                Text(b, HeldTogether, left, _comboLabelY, Game1.textColor * 0.7f, 0.8f);
                DrawCells(b, showHeld: true);
                return;
            }

            drawTextureBox(b, Game1.menuTexture, BoxSource, _pickerBox.X, _pickerBox.Y, _pickerBox.Width, _pickerBox.Height, Color.White);
            int x = _pickerBox.X + S(Padding);
            int y = _pickerBox.Y + S(Padding);
            if (_mode == Mode.Capture)
            {
                Text(b, CapturePrompt, x, y, Game1.textColor, 1f);
                Text(b, CaptureCancelHint, x, y + S(PickerRowHeight), Game1.textColor * 0.7f, 0.8f);
                int chipX = x;
                foreach (PadButton button in Buttons)
                    if ((ButtonMapService.LastPhysical & button) != 0)
                        chipX = DrawChip(b, button, chipX, y + S(PickerRowHeight) * 2) + S(Gap);
                return;
            }

            if (_editFirst != PadButton.None)
            {
                x = DrawChip(b, _editFirst, x, y) + S(Gap);
                Text(b, "+", x, y, Game1.textColor, 1f);
                x += (int)Measure("+").X + S(Gap);
            }
            x = DrawChip(b, _editButton, x, y) + S(Gap) * 2;
            Text(b, ActsAs, x, y, Game1.textColor * 0.7f, 0.9f);
            DrawCells(b, showHeld: false);
        }

        private void DrawCells(SpriteBatch b, bool showHeld)
        {
            for (int i = 0; i < _cells.Count; i++)
            {
                Cell cell = _cells[i];
                Rectangle r = cell.Bounds;
                bool isButton = cell.Label != null;
                if (isButton)
                    drawTextureBox(b, Game1.mouseCursors, ButtonSource, r.X, r.Y, r.Width, r.Height, i == _selected ? Color.White : Color.White * 0.8f, 4f, false);
                if (i == _selected)
                    b.Draw(Game1.staminaRect, r, SelectedColor);
                else if (showHeld && cell.Chip2 == PadButton.None && cell.Chip != PadButton.None && (ButtonMapService.LastPhysical & cell.Chip) != 0)
                    b.Draw(Game1.staminaRect, r, HeldColor);

                int textY = r.Y + (r.Height - (int)Measure("A").Y) / 2;
                if (isButton)
                {
                    Text(b, cell.Label, r.X + (r.Width - (int)Measure(cell.Label).X) / 2, textY, Game1.textColor, 1f);
                    continue;
                }

                int x = r.X + S(Gap);
                x = DrawChip(b, cell.Chip, x, textY);
                if (cell.Chip2 != PadButton.None)
                {
                    Text(b, "+", x + S(Gap), textY, Game1.textColor, 1f);
                    x = DrawChip(b, cell.Chip2, x + S(Gap) * 2 + (int)Measure("+").X, textY);
                    Text(b, "=", x + S(Gap), textY, Game1.textColor, 1f);
                    x += S(Gap) * 2 + (int)Measure("=").X;
                }
                else if (cell.Value != null || cell.ValueChip != PadButton.None)
                {
                    x = Math.Max(x + S(Gap), r.X + r.Width * 2 / 5);
                }
                if (cell.ValueChip != PadButton.None)
                    DrawChip(b, cell.ValueChip, x, textY);
                else if (cell.Value != null)
                    Text(b, cell.Value, x, textY, cell.Dim ? Game1.textColor * 0.45f : Game1.textColor, 1f);
            }
        }

        /// <summary>A controller button as a dark chip with its name; returns the x just past it.</summary>
        private int DrawChip(SpriteBatch b, PadButton button, int x, int y)
        {
            string name = Name(button);
            Vector2 size = Measure(name);
            var box = new Rectangle(x, y - S(4), (int)size.X + S(ChipPadX) * 2, (int)size.Y + S(8));
            b.Draw(Game1.staminaRect, box, ChipColor);
            Text(b, name, x + S(ChipPadX), y, Color.White, 1f);
            return box.Right;
        }

        private void Text(SpriteBatch b, string text, int x, int y, Color color, float size)
        {
            b.DrawString(Game1.dialogueFont, text, new Vector2(x, y), color, 0f, Vector2.Zero, _scale * size, SpriteEffects.None, 0.9f);
        }
    }
}
