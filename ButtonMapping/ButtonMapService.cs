using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI;
using StardewValley;

namespace AndroidConsolizer.ButtonMapping
{
    /// <summary>The player's button mapping, applied where the game reads the controller so every
    /// other feature sees the mapped controller as the real one. With no rows, or the setting off,
    /// the state passes through untouched.</summary>
    internal static class ButtonMapService
    {
        private const string SwitchedOffMessage = "Button mapping switched off.";

        private static IMonitor _monitor;
        private static IModHelper _helper;
        private static ButtonMapResolver _resolver = new ButtonMapResolver(null);
        private static readonly EscapeHold Escape = new EscapeHold();
        private static readonly List<string> KeyNames = new List<string>();
        private static readonly List<Keys> Held = new List<Keys>();

        /// <summary>The keyboard keys the mapping holds this tick.</summary>
        internal static IReadOnlyList<Keys> HeldMappedKeys => Held;

        /// <summary>While true the controller passes through unmapped, so the mapping screen can
        /// record what the controller really sends.</summary>
        internal static bool Listening;

        /// <summary>The buttons physically held at the last controller read, before any mapping.
        /// Only kept current while <see cref="Listening"/> or while rows are applied.</summary>
        internal static PadButton LastPhysical;

        /// <summary>Write the settings file and take up the rows now in the settings.</summary>
        internal static void Save()
        {
            try
            {
                _helper?.WriteConfig(ModEntry.Config);
            }
            catch (Exception ex)
            {
                _monitor?.Log($"Button mapping could not be saved: {ex.Message}", LogLevel.Warn);
            }
            Load(ModEntry.Config);
        }

        internal static void Init(IModHelper helper, IMonitor monitor)
        {
            _helper = helper;
            _monitor = monitor;
        }

        /// <summary>Read the rows from the settings. A row that does not parse is skipped with one
        /// warning that names it; the rest still load.</summary>
        internal static void Load(ModConfig config)
        {
            var rows = new List<ButtonMapRow>();
            if (config?.ButtonMappings != null)
            {
                foreach (ButtonMapEntry entry in config.ButtonMappings)
                {
                    if (entry == null) continue;
                    if (!ButtonMapParser.TryParse(entry.From, entry.To, out ButtonMapRow row, out string error))
                        _monitor?.Log($"Button mapping '{entry.From}' -> '{entry.To}' skipped: {error}.", LogLevel.Warn);
                    else if (row.ToKey != null && !Enum.TryParse(row.ToKey, ignoreCase: true, out Keys _))
                        _monitor?.Log($"Button mapping '{entry.From}' -> '{entry.To}' skipped: '{row.ToKey}' is not a keyboard key.", LogLevel.Warn);
                    else
                        rows.Add(row);
                }
            }
            _resolver = new ButtonMapResolver(rows);
            Held.Clear();
        }

        /// <summary>Called once per tick with the controller as it arrived.</summary>
        internal static GamePadState Apply(GamePadState state)
        {
            if (Listening && !(Game1.activeClickableMenu is Menus.ButtonMappingMenu))
                Listening = false;      // the screen went away without closing itself
            if (Listening)
            {
                LastPhysical = PadStateConverter.Read(state);
                if (Held.Count > 0) Held.Clear();
                return state;
            }
            if (_resolver.IsEmpty || ModEntry.Config?.EnableButtonMapping != true)
            {
                if (Held.Count > 0) Held.Clear();
                return state;
            }

            PadButton physical = PadStateConverter.Read(state);
            LastPhysical = physical;
            if (Escape.Update(physical))
            {
                SwitchOff();
                return state;
            }

            PadButton output = _resolver.Resolve(physical, KeyNames);
            Held.Clear();
            foreach (string name in KeyNames)
                if (Enum.TryParse(name, ignoreCase: true, out Keys key))
                    Held.Add(key);
            return output == physical ? state : PadStateConverter.Write(state, physical, output);
        }

        /// <summary>The way out: the rows are kept, the setting goes off and is saved.</summary>
        private static void SwitchOff()
        {
            ModEntry.Config.EnableButtonMapping = false;
            _resolver.Reset();
            Held.Clear();
            try
            {
                _helper?.WriteConfig(ModEntry.Config);
            }
            catch (Exception ex)
            {
                _monitor?.Log($"Button mapping was switched off but the setting could not be saved: {ex.Message}", LogLevel.Warn);
            }
            _monitor?.Log("Button mapping switched off: Start and Back were held together.", LogLevel.Info);
            if (Game1.hasLoadedGame)
                Game1.addHUDMessage(new HUDMessage(SwitchedOffMessage, HUDMessage.error_type));
        }
    }
}
