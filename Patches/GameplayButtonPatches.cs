using System;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;

namespace AndroidConsolizer.Patches
{
    /// <summary>
    /// Patches to swap X and Y buttons during gameplay (not menus) based on layout/style.
    ///
    /// This works by patching GamePad.GetState() to return swapped X/Y button values
    /// BEFORE the game reads them, so all game code sees the swapped buttons.
    /// </summary>
    internal static class GameplayButtonPatches
    {
        private static IMonitor Monitor;

        /// <summary>Raw right stick Y cached from GetState before suppression, for ShopMenuPatches navigation.</summary>
        internal static float RawRightStickY;

        /// <summary>Raw right stick X cached from GetState before suppression, for right-stick cursor / ghost math.</summary>
        internal static float RawRightStickX;

        /// <summary>Raw left stick cached from GetState before suppression, for OptionsPagePatches navigation.</summary>
        internal static float RawLeftStickX;
        internal static float RawLeftStickY;

        /// <summary>True this tick when the GAME-facing use-tool button (final Buttons.X after
        /// the X/Y swap) is held. Read by ToolUsePatches' release detection (#25).</summary>
        internal static bool GameUseToolHeld;
        private static bool _prevGameUseToolHeld;

        /// <summary>Rising/falling edges of the GAME-facing use-tool button (final Buttons.X),
        /// computed once per tick alongside GameUseToolHeld. Read by SlingshotAimPatches (#25b) to
        /// drive the slingshot from the physical button instead of the tap-to-move injections.</summary>
        internal static bool GameUseToolPressedEdge;
        internal static bool GameUseToolReleasedEdge;

        /// <summary>Raw trigger values cached from GetState before suppression, for HandleTriggersDirectly.</summary>
        internal static float RawLeftTrigger;
        internal static float RawRightTrigger;

        /// <summary>Raw DIGITAL trigger button flags cached from GetState before suppression.
        /// Diagnostic only (3.8.2 Switch Pro investigation): some controllers report ZL/ZR
        /// as digital Buttons.LeftTrigger/RightTrigger with the analog axis pinned at 0/1,
        /// rather than a smooth analog pull. Captured here so the toolbar diagnostics can
        /// show whether this device feeds the analog axis our state machine depends on.</summary>
        internal static bool RawLeftTriggerButton;
        internal static bool RawRightTriggerButton;

        /// <summary>Cached swapped GamePadState to ensure all GetState() calls within the same tick return identical results.</summary>
        private static GamePadState? _cachedState;
        private static float _cachedRawRightStickY;
        private static float _cachedRawRightStickX;
        private static float _cachedRawLeftStickX;
        private static float _cachedRawLeftStickY;
        private static float _cachedRawLeftTrigger;
        private static float _cachedRawRightTrigger;
        private static bool _cachedRawStartPressed;
        private static int _cachedTick = -1;

        // 3.8.3 button-map diagnostic — previous raw edge states for face/shoulder/trigger
        // buttons, so LogButtonMapDiag fires once per physical press, not every tick.
        private static bool _bmPrevA, _bmPrevB, _bmPrevX, _bmPrevY, _bmPrevLS, _bmPrevRS, _bmPrevLT, _bmPrevRT;

        /// <summary>3.8.3 diagnostic: on each physical face/shoulder/trigger press, log what
        /// the controller actually sent (RAW, pre-swap) vs what the game ends up seeing (GAME,
        /// post-swap), with the active layout/style and swap decisions. Edge-triggered, always
        /// on for this build. Reveals exactly how a real Switch Pro reports its buttons — the
        /// thing the layout/style remap assumes but was never measured on real hardware.</summary>
        private static void LogButtonMapDiag(GamePadState raw, bool swapAB, bool swapXY, bool inMenu)
        {
            bool a = raw.Buttons.A == ButtonState.Pressed;
            bool b = raw.Buttons.B == ButtonState.Pressed;
            bool x = raw.Buttons.X == ButtonState.Pressed;
            bool y = raw.Buttons.Y == ButtonState.Pressed;
            bool ls = raw.Buttons.LeftShoulder == ButtonState.Pressed;
            bool rs = raw.Buttons.RightShoulder == ButtonState.Pressed;
            bool lt = RawLeftTriggerButton;
            bool rt = RawRightTriggerButton;

            bool edge = (a && !_bmPrevA) || (b && !_bmPrevB) || (x && !_bmPrevX) || (y && !_bmPrevY)
                      || (ls && !_bmPrevLS) || (rs && !_bmPrevRS) || (lt && !_bmPrevLT) || (rt && !_bmPrevRT);

            _bmPrevA = a; _bmPrevB = b; _bmPrevX = x; _bmPrevY = y;
            _bmPrevLS = ls; _bmPrevRS = rs; _bmPrevLT = lt; _bmPrevRT = rt;

            if (!edge || Monitor == null) return;

            bool finalA = swapAB ? b : a;
            bool finalB = swapAB ? a : b;
            bool finalX = swapXY ? y : x;
            bool finalY = swapXY ? x : y;

            Monitor.Log(
                $"[BtnMap] layout={ModEntry.Config?.ControllerLayout} style={ModEntry.Config?.ControlStyle}"
                + $" remap={ModEntry.Config?.EnableButtonRemapping} | swapAB={swapAB} swapXY={swapXY} inMenu={inMenu}"
                + $" | RAW A={a} B={b} X={x} Y={y} LS={ls} RS={rs}"
                + $" LT(a={RawLeftTrigger:F2},d={lt}) RT(a={RawRightTrigger:F2},d={rt})"
                + $" | GAME A={finalA} B={finalB} X={finalX} Y={finalY}",
                LogLevel.Info);
        }

        /// <summary>Suppress logical A in GetState output until the physical button is released.
        /// Set by ItemGrabMenuPatches when A on Close X closes a chest.</summary>
        internal static bool SuppressAUntilRelease;

        /// <summary>True for one tick when Start is newly pressed during a skippable event.
        /// Consumed by ModEntry.OnUpdateTicked for cutscene skip handling.</summary>
        internal static bool StartPressedThisTick;

        /// <summary>Raw Start state cached from GetState before suppression, polled by ModEntry
        /// for press/release edge detection of the journal-button hold-vs-tap logic.
        /// Needed because Start is suppressed at GetState level (Game1.UpdateControlInput
        /// reads GamePad state directly, bypassing SMAPI), so OnButtonsChanged can't see it.</summary>
        internal static bool RawStartPressed;

        /// <summary>Previous tick's raw Start state for edge detection.</summary>
        private static bool _prevStartPressed;

        /// <summary>Diagnostic: previous-call value to detect the Start press edge inside ApplyButtonSuppression.</summary>
        private static bool _prevStartInSuppress;

        /// <summary>When set to a tick number, GetMouseState postfix will report LeftButton
        /// as Pressed for that tick, simulating a screen touch. Used for cutscene skip.</summary>
        internal static int SimulateTouchClickOnTick = -1;

        /// <summary>Guard to prevent 2-param GetState postfix from running when called
        /// from within the 1-param overload (which delegates to 2-param internally).</summary>
        private static bool _inOneParamGetState;

        /// <summary>Invalidate the cached GetState so the next call recomputes.
        /// Must be called after setting Suppress*UntilRelease flags mid-tick,
        /// since the cache may already have the unsuppressed state.</summary>
        internal static void InvalidateCache() { _cachedTick = -1; }

        /// <summary>Whether triggers should be zeroed in GetState to prevent the game's
        /// native toolbar navigation from firing (our code reads RawLeftTrigger/RawRightTrigger instead).
        /// Does NOT check Context.IsPlayerFree — that can flicker during tool animations,
        /// causing the first GetState call of a tick to leak real trigger values to the game.</summary>
        internal static bool ShouldSuppressTriggers()
        {
            return ModEntry.Config != null
                && ModEntry.Config.EnableConsoleToolbar
                && !ModEntry.Config.UseBumpersInsteadOfTriggers
                && Game1.activeClickableMenu == null;
        }

        /// <summary>Apply Harmony patches.</summary>
        public static void Apply(Harmony harmony, IMonitor monitor)
        {
            Monitor = monitor;

            try
            {
                // Patch GamePad.GetState to swap X/Y buttons at the source
                // This affects ALL code that reads gamepad state, not just specific methods
                var getStateMethod = typeof(GamePad).GetMethod(
                    nameof(GamePad.GetState),
                    new Type[] { typeof(PlayerIndex) }
                );

                if (getStateMethod != null)
                {
                    harmony.Patch(
                        original: getStateMethod,
                        prefix: new HarmonyMethod(typeof(GameplayButtonPatches), nameof(GetState_OneParam_Prefix)),
                        postfix: new HarmonyMethod(typeof(GameplayButtonPatches), nameof(GetState_Postfix))
                    );
                    Monitor.Log("Gameplay button patches applied successfully.", LogLevel.Trace);
                }
                else
                {
                    Monitor.Log("Could not find GamePad.GetState method!", LogLevel.Error);
                }

                // Also patch the 2-param overload: GetState(PlayerIndex, GamePadDeadZone)
                // The game's toolbar code may call this directly, bypassing our 1-param postfix.
                var getStateDeadZone = typeof(GamePad).GetMethod(
                    nameof(GamePad.GetState),
                    new Type[] { typeof(PlayerIndex), typeof(GamePadDeadZone) }
                );
                if (getStateDeadZone != null)
                {
                    harmony.Patch(
                        original: getStateDeadZone,
                        postfix: new HarmonyMethod(typeof(GameplayButtonPatches), nameof(GetState_DeadZone_Postfix))
                    );
                    Monitor.Log("GetState(PlayerIndex, GamePadDeadZone) patch applied.", LogLevel.Trace);
                }
            }
            catch (Exception ex)
            {
                Monitor.Log($"Failed to apply Gameplay button patches: {ex.Message}", LogLevel.Error);
            }
        }

        /// <summary>
        /// Determines if X and Y should be swapped based on LAYOUT only.
        /// X/Y functions are positional: Left=Tool, Top=Craft on all consoles.
        /// Switch layout needs swap because Android maps buttons by position differently.
        /// </summary>
        public static bool ShouldSwapXY()
        {
            if (ModEntry.Config?.EnableButtonRemapping == false)
                return false;

            var layout = ModEntry.Config?.ControllerLayout ?? ControllerLayout.Switch;

            // Swap X/Y only for Switch layout
            // Switch: physical X is top, physical Y is left - need to swap to match game expectations
            // Xbox/PS: physical X is left, physical Y is top - matches game expectations, no swap
            return layout == ControllerLayout.Switch;
        }

        /// <summary>
        /// Determines if A and B should be swapped based on layout vs style mismatch.
        /// </summary>
        public static bool ShouldSwapAB()
        {
            if (ModEntry.Config?.EnableButtonRemapping == false)
                return false;

            var layout = ModEntry.Config?.ControllerLayout ?? ControllerLayout.Switch;
            var style = ModEntry.Config?.ControlStyle ?? ControlStyle.Switch;

            bool isXboxLayout = layout == ControllerLayout.Xbox || layout == ControllerLayout.PlayStation;
            bool isXboxStyle = style == ControlStyle.Xbox;

            // Swap when layout and style don't match
            return isXboxLayout != isXboxStyle;
        }

        /// <summary>Apply suppress-until-release logic to the final gamepad state.
        /// For each active suppression flag: if the button is still pressed, zeros it out
        /// in the returned state; if released, clears the flag. This runs on the post-swap
        /// state so it suppresses the LOGICAL button the game sees.</summary>
        private static GamePadState ApplyButtonSuppression(GamePadState state)
        {
            bool suppressA = SuppressAUntilRelease;
            // Suppress Start in two cases:
            //  1. Skippable events: prevent the game's own skip handler from firing.
            //  2. Journal-button gameplay: Game1.UpdateControlInput reads GamePad state directly
            //     and opens GameMenu the instant Start is pressed, defeating our hold-vs-tap
            //     detection in ModEntry. Zero Start at GetState so the game can't see the press;
            //     ModEntry polls RawStartPressed to drive its own press/release/hold logic.
            bool startPressed = state.Buttons.Start == ButtonState.Pressed;
            bool journalActive = ModEntry.IsJournalButtonHandlingActive();
            bool eventSkippable = ModEntry.IsCurrentEventSkippable();
            bool suppressStart = startPressed && (eventSkippable || journalActive);

            // Diagnostic: log once per Start press edge so we can see whether suppression engaged.
            if (startPressed && !_prevStartInSuppress && (ModEntry.Config?.VerboseLogging ?? false))
                Monitor?.Log($"[StartHold] ApplyButtonSuppression press edge — startPressed=true, journalActive={journalActive}, eventSkippable={eventSkippable}, willSuppress={suppressStart}, tick={Game1.ticks}", LogLevel.Debug);
            _prevStartInSuppress = startPressed;

            if (!suppressA && !suppressStart)
                return state;

            // Clear A suppression when button is released
            if (suppressA && state.Buttons.A != ButtonState.Pressed)
            {
                SuppressAUntilRelease = false;
                suppressA = false;
            }

            if (!suppressA && !suppressStart)
                return state;

            var newButtons = new GamePadButtons(
                ((!suppressA && state.Buttons.A == ButtonState.Pressed) ? Buttons.A : 0) |
                ((state.Buttons.B == ButtonState.Pressed) ? Buttons.B : 0) |
                ((state.Buttons.X == ButtonState.Pressed) ? Buttons.X : 0) |
                ((state.Buttons.Y == ButtonState.Pressed) ? Buttons.Y : 0) |
                ((!suppressStart && state.Buttons.Start == ButtonState.Pressed) ? Buttons.Start : 0) |
                ((state.Buttons.Back == ButtonState.Pressed) ? Buttons.Back : 0) |
                ((state.Buttons.LeftStick == ButtonState.Pressed) ? Buttons.LeftStick : 0) |
                ((state.Buttons.RightStick == ButtonState.Pressed) ? Buttons.RightStick : 0) |
                ((state.Buttons.LeftShoulder == ButtonState.Pressed) ? Buttons.LeftShoulder : 0) |
                ((state.Buttons.RightShoulder == ButtonState.Pressed) ? Buttons.RightShoulder : 0) |
                ((state.Buttons.BigButton == ButtonState.Pressed) ? Buttons.BigButton : 0)
            );

            return new GamePadState(
                state.ThumbSticks,
                state.Triggers,
                newButtons,
                state.DPad
            );
        }

        /// <summary>Track the game-facing use-tool button (final Buttons.X) once per tick and,
        /// on its falling edge, close the move-while-charging hold session. Called from each
        /// GetState_Postfix exit after swaps/suppression are applied (#25).</summary>
        private static void FinalizeToolHeldTracking(GamePadState finalState)
        {
            GameUseToolHeld = finalState.IsButtonDown(Buttons.X);
            GameUseToolPressedEdge = GameUseToolHeld && !_prevGameUseToolHeld;
            GameUseToolReleasedEdge = !GameUseToolHeld && _prevGameUseToolHeld;
            if (_prevGameUseToolHeld && !GameUseToolHeld)
                ToolUsePatches.OnUseToolReleased();
            _prevGameUseToolHeld = GameUseToolHeld;
        }

        /// <summary>Prefix for 1-param GetState — sets nesting guard so the 2-param postfix
        /// (called internally by the 1-param overload) knows to skip.</summary>
        private static void GetState_OneParam_Prefix()
        {
            _inOneParamGetState = true;
        }

        /// <summary>
        /// Postfix for GamePad.GetState - modifies the returned state to swap buttons as needed.
        /// A/B swap applies EVERYWHERE (main menu, game menus, gameplay).
        /// X/Y swap applies only during GAMEPLAY (menus use ButtonRemapper for X/Y).
        /// </summary>
        private static void GetState_Postfix(PlayerIndex playerIndex, ref GamePadState __result)
        {
            _inOneParamGetState = false; // Clear nesting guard

            try
            {
                // Only modify for player one
                if (playerIndex != PlayerIndex.One)
                    return;

                // Return cached state if we've already computed it this tick.
                // This prevents intra-frame inconsistency when GetState() is called
                // multiple times per frame, which caused tools to fire once before charging.
                int currentTick = Game1.ticks;
                if (_cachedState.HasValue && _cachedTick == currentTick)
                {
                    __result = _cachedState.Value;
                    RawRightStickY = _cachedRawRightStickY;
                    RawRightStickX = _cachedRawRightStickX;
                    RawLeftStickX = _cachedRawLeftStickX;
                    RawLeftStickY = _cachedRawLeftStickY;
                    RawLeftTrigger = _cachedRawLeftTrigger;
                    RawRightTrigger = _cachedRawRightTrigger;
                    RawStartPressed = _cachedRawStartPressed;
                    return;
                }

                // Developer test aid: a scripted press arrives here, as a physical one would.
                __result = InputSimulator.Apply(__result);

                // The player's own button mapping, before anything below reads or caches the state.
                __result = ButtonMapping.ButtonMapService.Apply(__result);

                // Edge detection for Start during skippable events (before any swaps/suppression)
                StartPressedThisTick = false;
                bool rawStartPressed = __result.Buttons.Start == ButtonState.Pressed;
                if (rawStartPressed && !_prevStartPressed && ModEntry.IsCurrentEventSkippable())
                    StartPressedThisTick = true;
                _prevStartPressed = rawStartPressed;
                RawStartPressed = rawStartPressed;

                // Cache raw right stick X/Y before any suppression (ShopMenu scroll reads Y; right-stick cursor reads both)
                RawRightStickY = __result.ThumbSticks.Right.Y;
                RawRightStickX = __result.ThumbSticks.Right.X;

                // Cache raw left stick before suppression, so OptionsPagePatches can use it
                RawLeftStickX = __result.ThumbSticks.Left.X;
                RawLeftStickY = __result.ThumbSticks.Left.Y;

                // Cache the digital trigger button flags before any suppression rebuilds the
                // Buttons field. Some controllers (Nintendo Switch Pro ZL/ZR) are TRUE digital
                // triggers: the analog axis stays pinned at 0 and only this flag flips.
                RawLeftTriggerButton = __result.IsButtonDown(Buttons.LeftTrigger);
                RawRightTriggerButton = __result.IsButtonDown(Buttons.RightTrigger);

                // Cache the EFFECTIVE raw trigger values for HandleTriggersDirectly. Fold the
                // digital flag in as a full pull (1.0) so digital-only triggers drive the mod's
                // own slot-navigation state machine (which reads these). Without this fold, a
                // Switch Pro reads 0.0 here, HandleTriggersDirectly no-ops, the game's native
                // pressSwitchToolButton handles the digital trigger instead, and item-switching
                // breaks after a row swap (the bumper-armed _triggerSlotTarget lock never clears
                // because the trigger emits no SMAPI event). See TODO #72.
                RawLeftTrigger = Math.Max(__result.Triggers.Left, RawLeftTriggerButton ? 1f : 0f);
                RawRightTrigger = Math.Max(__result.Triggers.Right, RawRightTriggerButton ? 1f : 0f);

                // Zero out right thumbstick when ShopMenu is on buy tab.
                // This prevents vanilla (and Game1's scroll-wheel conversion) from scrolling
                // currentItemIndex via right stick; our own navigation reads RawRightStickY.
                if (ShopMenuPatches.ShouldSuppressRightStick() && __result.ThumbSticks.Right != Vector2.Zero)
                {
                    __result = new GamePadState(
                        new GamePadThumbSticks(__result.ThumbSticks.Left, Vector2.Zero),
                        __result.Triggers,
                        __result.Buttons,
                        __result.DPad
                    );
                }

                // Zero out right thumbstick Y on social tab so Game1.updateActiveMenu()
                // doesn't fire receiveScrollWheelAction (smooth scroll). Our SocialUpdate_Prefix
                // polls RawRightStickY directly for 3-slot discrete navigation.
                if (GameMenuPatches.ShouldSuppressRightStickForSocial() && __result.ThumbSticks.Right.Y != 0f)
                {
                    __result = new GamePadState(
                        new GamePadThumbSticks(__result.ThumbSticks.Left,
                            new Vector2(__result.ThumbSticks.Right.X, 0f)),
                        __result.Triggers,
                        __result.Buttons,
                        __result.DPad
                    );
                }

                // Right-stick overworld cursor (v4.0 #12). When the cursor is ENABLED, let the
                // engine move the mouse from the right stick (Game1.UpdateControlInput:13303-13334)
                // — that's the console cursor, drawn + faded natively (drawMouseCursor). Zero the
                // overworld right stick when EITHER the cursor is disabled OR a slingshot is the
                // active tool (console: slingshot aim is the LEFT stick; right stick does nothing —
                // AC #25b), so the cursor never fights slingshot aim. Menus unaffected (the
                // activeClickableMenu == null gate).
                bool slingshotEquipped = Game1.player?.CurrentTool is StardewValley.Tools.Slingshot;
                if ((ModEntry.Config?.EnableRightStickCursor == false || slingshotEquipped)
                    && Game1.activeClickableMenu == null
                    && __result.ThumbSticks.Right != Vector2.Zero)
                {
                    __result = new GamePadState(
                        new GamePadThumbSticks(__result.ThumbSticks.Left, Vector2.Zero),
                        __result.Triggers,
                        __result.Buttons,
                        __result.DPad
                    );
                }

                // Zero out left thumbstick on Options tab so the cursor doesn't free-roam.
                // D-pad handles option-to-option navigation; left stick would just move
                // the cursor off the options list and out of bounds.
                if (OptionsPagePatches.ShouldSuppressLeftStick()
                    && __result.ThumbSticks.Left != Vector2.Zero)
                {
                    __result = new GamePadState(
                        new GamePadThumbSticks(Vector2.Zero, __result.ThumbSticks.Right),
                        __result.Triggers,
                        __result.Buttons,
                        __result.DPad
                    );
                }

                // Zero out triggers during gameplay when our toolbar handles slot navigation.
                // This prevents the game's own trigger-based toolbar code from also moving slots.
                // Must zero BOTH analog values AND digital trigger buttons (Buttons.LeftTrigger/
                // RightTrigger) since the GamePadState constructor preserves buttons as-is.
                // Our HandleTriggersDirectly() reads RawLeftTrigger/RawRightTrigger instead.
                // The digital-flag terms catch Switch Pro-style triggers (analog axis flatlined
                // at 0): without them the rebuild below never runs for a digital trigger, the
                // flag leaks to the game's pressSwitchToolButton, and item-switching breaks.
                if (ShouldSuppressTriggers() && (__result.Triggers.Left > 0f || __result.Triggers.Right > 0f
                    || RawLeftTriggerButton || RawRightTriggerButton))
                {
                    var btns = __result.Buttons;
                    var cleanButtons = new GamePadButtons(
                        ((btns.A == ButtonState.Pressed) ? Buttons.A : 0) |
                        ((btns.B == ButtonState.Pressed) ? Buttons.B : 0) |
                        ((btns.X == ButtonState.Pressed) ? Buttons.X : 0) |
                        ((btns.Y == ButtonState.Pressed) ? Buttons.Y : 0) |
                        ((btns.Start == ButtonState.Pressed) ? Buttons.Start : 0) |
                        ((btns.Back == ButtonState.Pressed) ? Buttons.Back : 0) |
                        ((btns.LeftStick == ButtonState.Pressed) ? Buttons.LeftStick : 0) |
                        ((btns.RightStick == ButtonState.Pressed) ? Buttons.RightStick : 0) |
                        ((btns.LeftShoulder == ButtonState.Pressed) ? Buttons.LeftShoulder : 0) |
                        ((btns.RightShoulder == ButtonState.Pressed) ? Buttons.RightShoulder : 0) |
                        ((btns.BigButton == ButtonState.Pressed) ? Buttons.BigButton : 0)
                        // Intentionally omitting Buttons.LeftTrigger and Buttons.RightTrigger
                    );
                    __result = new GamePadState(
                        __result.ThumbSticks,
                        new GamePadTriggers(0f, 0f),
                        cleanButtons,
                        __result.DPad
                    );
                }

                // A/B swap applies everywhere (main menu, game menus, gameplay)
                bool swapAB = ShouldSwapAB();

                // X/Y swap: Switch swaps during gameplay, Xbox/PS swaps in menus.
                // BobberBar counts as gameplay (fishing mini-game uses gameplay buttons).
                bool swapXY;
                if (ModEntry.Config?.EnableButtonRemapping == false)
                    swapXY = false;
                else
                {
                    var layout = ModEntry.Config?.ControllerLayout ?? ControllerLayout.Switch;
                    bool inMenu = Game1.activeClickableMenu != null && !(Game1.activeClickableMenu is BobberBar);
                    if (layout == ControllerLayout.Switch)
                        swapXY = !inMenu;  // Switch: swap during gameplay only (menus use raw X/Y)
                    else
                        swapXY = inMenu;   // Xbox/PS: swap in menus only (gameplay uses raw X/Y)
                }

                // 3.8.3 diagnostic (gated behind Verbose Logging): capture raw->game button
                // mapping on each physical press, BEFORE the early-out below so it logs even
                // when no swap happens. Kept for the future Custom Keymapper work (TODO #72).
                if (ModEntry.Config?.VerboseLogging == true)
                    LogButtonMapDiag(__result, swapAB, swapXY, Game1.activeClickableMenu != null);

                // Nothing to do if no swapping needed
                if (!swapXY && !swapAB)
                {
                    __result = ApplyButtonSuppression(__result);
                    _cachedState = __result;
                    FinalizeToolHeldTracking(__result);
                    _cachedRawRightStickY = RawRightStickY;
                _cachedRawRightStickX = RawRightStickX;
                    _cachedRawLeftStickX = RawLeftStickX;
                    _cachedRawLeftStickY = RawLeftStickY;
                    _cachedRawLeftTrigger = RawLeftTrigger;
                    _cachedRawRightTrigger = RawRightTrigger;
                    _cachedRawStartPressed = RawStartPressed;
                    _cachedTick = currentTick;
                    return;
                }

                // Get the original button states
                bool originalA = __result.Buttons.A == ButtonState.Pressed;
                bool originalB = __result.Buttons.B == ButtonState.Pressed;
                bool originalX = __result.Buttons.X == ButtonState.Pressed;
                bool originalY = __result.Buttons.Y == ButtonState.Pressed;

                // Determine final button states after swapping
                bool finalA = swapAB ? originalB : originalA;
                bool finalB = swapAB ? originalA : originalB;
                bool finalX = swapXY ? originalY : originalX;
                bool finalY = swapXY ? originalX : originalY;

                // Only reconstruct if something actually changed
                if (finalA == originalA && finalB == originalB && finalX == originalX && finalY == originalY)
                {
                    __result = ApplyButtonSuppression(__result);
                    _cachedState = __result;
                    FinalizeToolHeldTracking(__result);
                    _cachedRawRightStickY = RawRightStickY;
                _cachedRawRightStickX = RawRightStickX;
                    _cachedRawLeftStickX = RawLeftStickX;
                    _cachedRawLeftStickY = RawLeftStickY;
                    _cachedRawLeftTrigger = RawLeftTrigger;
                    _cachedRawRightTrigger = RawRightTrigger;
                    _cachedRawStartPressed = RawStartPressed;
                    _cachedTick = currentTick;
                    return;
                }

                // Create new GamePadState with swapped buttons
                var newButtons = new GamePadButtons(
                    (finalA ? Buttons.A : 0) |
                    (finalB ? Buttons.B : 0) |
                    (finalX ? Buttons.X : 0) |
                    (finalY ? Buttons.Y : 0) |
                    ((__result.Buttons.Start == ButtonState.Pressed) ? Buttons.Start : 0) |
                    ((__result.Buttons.Back == ButtonState.Pressed) ? Buttons.Back : 0) |
                    ((__result.Buttons.LeftStick == ButtonState.Pressed) ? Buttons.LeftStick : 0) |
                    ((__result.Buttons.RightStick == ButtonState.Pressed) ? Buttons.RightStick : 0) |
                    ((__result.Buttons.LeftShoulder == ButtonState.Pressed) ? Buttons.LeftShoulder : 0) |
                    ((__result.Buttons.RightShoulder == ButtonState.Pressed) ? Buttons.RightShoulder : 0) |
                    ((__result.Buttons.BigButton == ButtonState.Pressed) ? Buttons.BigButton : 0)
                );

                __result = new GamePadState(
                    __result.ThumbSticks,
                    __result.Triggers,
                    newButtons,
                    __result.DPad
                );

                __result = ApplyButtonSuppression(__result);
                _cachedState = __result;
                FinalizeToolHeldTracking(__result);
                _cachedRawRightStickY = RawRightStickY;
                _cachedRawRightStickX = RawRightStickX;
                _cachedRawLeftStickX = RawLeftStickX;
                _cachedRawLeftStickY = RawLeftStickY;
                _cachedRawLeftTrigger = RawLeftTrigger;
                _cachedRawRightTrigger = RawRightTrigger;
                _cachedTick = currentTick;
            }
            catch
            {
                // Silently ignore errors to not spam logs every frame
            }
        }

        /// <summary>Postfix for GetState(PlayerIndex, GamePadDeadZone) — the 2-param overload.
        /// Only runs when called DIRECTLY (not nested from the 1-param overload).
        /// Zeroes triggers and applies button swaps/suppression so the game's native toolbar
        /// code can't move slots through this alternate code path.</summary>
        private static void GetState_DeadZone_Postfix(PlayerIndex playerIndex, ref GamePadState __result)
        {
            // Skip if nested inside 1-param GetState (which handles everything already)
            if (_inOneParamGetState)
                return;

            // Delegate to the same processing as the 1-param postfix
            GetState_Postfix(playerIndex, ref __result);
        }
    }
}
