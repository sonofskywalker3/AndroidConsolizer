using System;
using System.Collections.Generic;

namespace AndroidConsolizer.ButtonMapping
{
    /// <summary>Reads and writes mapping rows as the text kept in config.json:
    /// from "LeftShoulder" or "LeftStick+A"; to "None", a button name, or "Key:M".</summary>
    public static class ButtonMapParser
    {
        private const string NothingName = "None";
        private const string KeyPrefix = "Key:";
        private const char CombinationSeparator = '+';
        private const int MaxCombinationButtons = 2;

        public static bool TryParse(string from, string to, out ButtonMapRow row, out string error)
        {
            row = null;
            if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
            {
                error = "a mapping needs both a 'From' and a 'To'";
                return false;
            }

            string[] parts = from.Split(CombinationSeparator);
            if (parts.Length > MaxCombinationButtons)
            {
                error = $"'{from}' names more than two buttons";
                return false;
            }

            PadButton first = PadButton.None;
            if (parts.Length == MaxCombinationButtons && !TryParseButton(parts[0], out first))
            {
                error = $"'{parts[0].Trim()}' is not a button";
                return false;
            }
            string pressed = parts[parts.Length - 1];
            if (!TryParseButton(pressed, out PadButton button))
            {
                error = $"'{pressed.Trim()}' is not a button";
                return false;
            }
            if (first == button)
            {
                error = $"'{from}' uses the same button twice";
                return false;
            }

            string target = to.Trim();
            PadButton toButton = PadButton.None;
            string toKey = null;
            if (target.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase))
            {
                toKey = target.Substring(KeyPrefix.Length).Trim();
                if (toKey.Length == 0)
                {
                    error = $"'{to}' names no key";
                    return false;
                }
            }
            else if (!target.Equals(NothingName, StringComparison.OrdinalIgnoreCase) && !TryParseButton(target, out toButton))
            {
                error = $"'{target}' is not a button, a key or None";
                return false;
            }

            row = new ButtonMapRow(first, button, toButton, toKey);
            error = null;
            return true;
        }

        public static string FormatFrom(ButtonMapRow row)
            => row.IsCombination ? $"{row.First}{CombinationSeparator}{row.Button}" : row.Button.ToString();

        public static string FormatTo(ButtonMapRow row)
            => row.ToKey != null ? KeyPrefix + row.ToKey
             : row.ToButton != PadButton.None ? row.ToButton.ToString()
             : NothingName;

        /// <summary>Later rows replace earlier rows with the same "from"; the order is otherwise kept.</summary>
        public static List<ButtonMapRow> Normalize(IEnumerable<ButtonMapRow> rows)
        {
            var kept = new List<ButtonMapRow>();
            if (rows == null) return kept;
            foreach (ButtonMapRow row in rows)
            {
                if (row == null) continue;
                int same = kept.FindIndex(r => r.First == row.First && r.Button == row.Button);
                if (same >= 0) kept.RemoveAt(same);
                kept.Add(row);
            }
            return kept;
        }

        /// <summary>One named button: not None, not a number, not several flags at once.</summary>
        private static bool TryParseButton(string name, out PadButton button)
        {
            button = PadButton.None;
            string trimmed = name?.Trim();
            if (string.IsNullOrEmpty(trimmed) || char.IsDigit(trimmed[0]) || trimmed[0] == '-' || trimmed.Contains(","))
                return false;
            return Enum.TryParse(trimmed, ignoreCase: true, out button)
                   && button != PadButton.None
                   && Enum.IsDefined(typeof(PadButton), button);
        }
    }
}
