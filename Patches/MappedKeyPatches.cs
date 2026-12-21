using System;
using System.Collections.Generic;
using AndroidConsolizer.ButtonMapping;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI;

namespace AndroidConsolizer.Patches
{
    /// <summary>Button mapping to a keyboard key: adds the keys the mapping holds to what
    /// Keyboard.GetState returns. The game reads the keyboard there once per tick
    /// (InputState.UpdateStates) and SMAPI builds its own input state from that, so other mods see
    /// an ordinary key press. With no mapped key held the keyboard state is returned untouched.</summary>
    internal static class MappedKeyPatches
    {
        private static IMonitor Monitor;
        private static bool _warned;

        public static void Apply(Harmony harmony, IMonitor monitor)
        {
            Monitor = monitor;
            try
            {
                var getState = typeof(Keyboard).GetMethod(nameof(Keyboard.GetState), Type.EmptyTypes);
                if (getState == null)
                {
                    Monitor.Log("Button mapping: Keyboard.GetState not found, mapped keys will not work.", LogLevel.Warn);
                    return;
                }
                harmony.Patch(getState, postfix: new HarmonyMethod(typeof(MappedKeyPatches), nameof(GetState_Postfix)));
            }
            catch (Exception ex)
            {
                Monitor.Log($"Button mapping: could not patch the keyboard read, mapped keys will not work: {ex.Message}", LogLevel.Warn);
            }
        }

        private static void GetState_Postfix(ref KeyboardState __result)
        {
            if (!ButtonMapService.Active) return;
            try
            {
                // The game reads the keyboard before the controller each tick. Read the controller
                // now (its result is cached for the tick) so a mapped key is not one tick behind.
                GamePad.GetState(PlayerIndex.One);
                IReadOnlyList<Keys> mapped = ButtonMapService.HeldMappedKeys;
                if (mapped.Count == 0) return;

                Keys[] real = __result.GetPressedKeys();
                var all = new Keys[real.Length + mapped.Count];
                real.CopyTo(all, 0);
                for (int i = 0; i < mapped.Count; i++) all[real.Length + i] = mapped[i];
                __result = new KeyboardState(all, __result.CapsLock, __result.NumLock);
            }
            catch (Exception ex)
            {
                if (_warned) return;
                _warned = true;
                Monitor?.Log($"Button mapping: adding a mapped key failed: {ex}", LogLevel.Warn);
            }
        }
    }
}
