using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Menus;

namespace AndroidConsolizer
{
    /// <summary>The mod entry point.</summary>
    public class ModEntry : Mod
    {
        /*********
        ** Fields
        *********/
        /// <summary>The mod configuration.</summary>
        internal static ModConfig Config;

        /// <summary>The mod's helper instance for global access.</summary>
        internal static IModHelper ModHelper;

        /// <summary>The mod's monitor instance for global access.</summary>
        internal static IMonitor ModMonitor;

        /// <summary>Singleton instance so static patch helpers can poke instance state
        /// (e.g. currentToolbarRow) without resorting to reflection.</summary>
        private static ModEntry _instance;

        /// <summary>Set the active toolbar row from a static patch context. Clamps to
        /// the player's available row count and mirrors to FarmerPatches.CurrentToolbarRow
        /// so the row lock sees the updated value on the next tick.</summary>
        internal static void SetCurrentToolbarRow(int row)
        {
            if (_instance == null) return;
            if (row < 0) row = 0;
            int maxItems = Game1.player?.maxItems?.Value ?? 12;
            int maxRows = maxItems / 12;
            if (maxRows < 1) maxRows = 1;
            if (row >= maxRows) row = maxRows - 1;
            _instance.currentToolbarRow = row;
            Patches.FarmerPatches.CurrentToolbarRow = row;
        }

        /// <summary>The current toolbar row (0, 1, or 2) that the player should be locked to.</summary>
        private int currentToolbarRow = 0;

        /// <summary>Track the last known CurrentToolIndex to detect external changes.</summary>
        private int lastToolIndex = -1;

        /// <summary>Trigger "pressed" state — set true on rising edge above TriggerPressThreshold,
        /// cleared only after TriggerReleaseConfirmTicks consecutive ticks below TriggerReleaseThreshold.
        /// The release-confirmation streak absorbs hall-effect signal dropouts mid-pull, where the
        /// analog value briefly returns to ~0 for 1-3 ticks even while the user is still holding
        /// the trigger physically — without this, each dropout produces a spurious press edge on
        /// the way back up (the "2-slot skip" bug, #54).</summary>
        private bool _leftTriggerPressed = false;
        private bool _rightTriggerPressed = false;
        private int _leftTriggerReleaseStreak = 0;
        private int _rightTriggerReleaseStreak = 0;

        /// <summary>Threshold the trigger value must exceed to count as a press (rising edge).</summary>
        private const float TriggerPressThreshold = 0.5f;

        /// <summary>Threshold the trigger value must fall below to count toward release confirmation.
        /// Lower than press threshold to add hysteresis — values fluttering around 0.5 stay in the
        /// pressed state and don't produce spurious edges.</summary>
        private const float TriggerReleaseThreshold = 0.15f;

        /// <summary>Consecutive ticks below TriggerReleaseThreshold required to confirm a release.
        /// Empirically tuned against G Cloud + Gamesir hall-effect dropouts: worst observed dropout
        /// in a single physical pull was 3 ticks. v3.9.15 lowered this 4 -> 2 (user request) because 4
        /// dropped fast re-pulls — the trigger had to dwell below the release threshold for ~64ms before
        /// the next pull would register ("stuck when changing slots too quickly"). 2 lets fast re-pulls
        /// through at the cost of possibly double-moving on a 2-3 tick analog dropout; bump back toward
        /// 3-4 if spurious double-moves reappear.</summary>
        private const int TriggerReleaseConfirmTicks = 2;

        /// <summary>The slot index we set on the last trigger press. Persists across presses
        /// to serve as the base for the next trigger move. Cleared after grace period expires
        /// with no new trigger input, so other navigation methods can take over.</summary>
        private int _triggerSlotTarget = -1;

        /// <summary>Last rounded (LT,RT) pair logged by the "Triggers raw" verbose diagnostic, so it
        /// logs only on change instead of every held frame (~18 DEBUG writes/sec while a trigger is
        /// held). That per-frame flood stalled slot-change input on Android (choppy after a few
        /// switches). Format "LT|RT" to 1 decimal.</summary>
        private string _lastTrigLog = null;

        /// <summary>#54b: CurrentToolIndex snapshot taken at the START of each tick (before
        /// Game.Update runs vanilla's pressSwitchToolButton). Used as the clean base for the
        /// FIRST trigger press after a row switch, when _triggerSlotTarget has been cleared to
        /// -1 — reading the post-Update index there would include vanilla's own +1 and stack on
        /// ours, producing the +2 "double slot skip". -1 = not yet captured.</summary>
        private int _preUpdateToolIndex = -1;

        /// <summary>3.8.2 Switch Pro toolbar diagnostic: last row-desync state logged, so the
        /// per-tick desync detector emits one line per transition instead of spamming every
        /// tick. -2 = nothing logged yet.</summary>
        private int _lastDiagDesyncRow = -2;

        /// <summary>Toolbar buttons the Switch Pro diagnostic watches (row/item switching).</summary>
        private static readonly SButton[] DiagToolbarButtons =
        {
            SButton.LeftShoulder, SButton.RightShoulder,
            SButton.LeftTrigger, SButton.RightTrigger,
            SButton.DPadUp, SButton.DPadDown, SButton.DPadLeft, SButton.DPadRight,
        };

        /// <summary>3.8.2 diagnostic: emit one INFO line capturing the full toolbar-nav state.
        /// Edge-triggered (button events + row desync only), so it stays low-noise even on by
        /// default. Captures the reporter's mode, what the controller reports for ZL/ZR (analog
        /// axis vs digital button), and the row/index/trigger-flag state — enough to tell H1
        /// (stale currentToolbarRow desync) from H2 (stuck trigger-pressed flag).</summary>
        private void LogToolbarDiag(string evt)
        {
            if (!Config.VerboseLogging) return;
            var player = Game1.player;
            int idx = player?.CurrentToolIndex ?? -1;
            int idxRow = idx >= 0 ? idx / 12 : -1;
            this.Monitor.Log(
                $"[SPDiag] {evt} | bumperMode={Config.UseBumpersInsteadOfTriggers}"
                + $" | LT(a={Patches.GameplayButtonPatches.RawLeftTrigger:F2},d={Patches.GameplayButtonPatches.RawLeftTriggerButton})"
                + $" RT(a={Patches.GameplayButtonPatches.RawRightTrigger:F2},d={Patches.GameplayButtonPatches.RawRightTriggerButton})"
                + $" | row={currentToolbarRow} idx={idx} idxRow={idxRow}"
                + $" | trigTgt={_triggerSlotTarget}"
                + $" | LtP={_leftTriggerPressed}(s{_leftTriggerReleaseStreak}) RtP={_rightTriggerPressed}(s{_rightTriggerReleaseStreak})",
                LogLevel.Info);
        }


        /// <summary>Tick when Start was first pressed during a skippable event (for double-press skip).</summary>
        private int cutsceneSkipFirstPressTick = -1;

        /// <summary>Whether the skip confirmation is pending (waiting for second press).</summary>
        private bool cutsceneSkipPending = false;

        /// <summary>Tick when Start was first pressed during gameplay, for tap-vs-hold detection. -1 if not held.</summary>
        private int _startPressedTick = -1;

        /// <summary>True once a Start hold has crossed the threshold and opened the quest log,
        /// so the matching Release event doesn't also open the game menu.</summary>
        private bool _startHoldHandled = false;

        /// <summary>Previous tick's RawStartPressed value, for polling-based edge detection.
        /// Required because Start is suppressed at GetState level (so the vanilla code path
        /// in Game1.UpdateControlInput can't open GameMenu instantly), which also hides the
        /// press from SMAPI's OnButtonsChanged.</summary>
        private bool _prevRawStartPressedJournal = false;

        /// <summary>Tick threshold to distinguish a tap from a hold on Start (~500ms at 60fps).</summary>
        private const int StartHoldThreshold = 30;

        // Cached reflection for cutscene skip
        private static FieldInfo EventSkippableField;
        private static FieldInfo EventSkippedField;
        private static MethodInfo EventSkipMethod;

        /// <summary>Check if the current event is skippable and cutscene skip is enabled.
        /// Used by GameplayButtonPatches to suppress Start at GetState level.</summary>
        internal static bool IsCurrentEventSkippable()
        {
            if (Config == null || !Config.EnableCutsceneSkip)
                return false;
            var ev = Game1.CurrentEvent;
            if (ev == null || EventSkippableField == null)
                return false;
            try { return (bool)EventSkippableField.GetValue(ev); }
            catch { return false; }
        }

        /// <summary>Whether the journal-button (hold Start = QuestLog) handling is active
        /// this tick. Used by GameplayButtonPatches to suppress Start at GetState level
        /// so the game's own UpdateControlInput can't open GameMenu instantly on press.</summary>
        internal static bool IsJournalButtonHandlingActive()
        {
            return Config?.EnableJournalButton == true
                && Game1.activeClickableMenu == null
                && Context.IsPlayerFree;
        }

        /*********
        ** Public methods
        *********/
        /// <summary>The mod entry point.</summary>
        /// <param name="helper">Provides simplified APIs for writing mods.</param>
        public override void Entry(IModHelper helper)
        {
            _instance = this;
            ModHelper = helper;
            ModMonitor = this.Monitor;
            Config = helper.ReadConfig<ModConfig>();
            ButtonMapping.ButtonMapService.Init(helper, this.Monitor);
            ButtonMapping.ButtonMapService.Load(Config);

            // Apply Harmony patches
            var harmony = new Harmony(this.ModManifest.UniqueID);
            Patches.ShopMenuPatches.Apply(harmony, this.Monitor);
            Patches.AnimalQueryMenuPatches.Apply(harmony, this.Monitor);
            Patches.ItemGrabMenuPatches.Apply(harmony, this.Monitor);
            Patches.InventoryPagePatches.Apply(harmony, this.Monitor);
            Patches.FarmerPatches.Apply(harmony, this.Monitor);
            Patches.ToolbarPatches.Apply(harmony, this.Monitor);
            Patches.ShippingBinPatches.Apply(harmony, this.Monitor);
            Patches.GameplayButtonPatches.Apply(harmony, this.Monitor);
            Patches.MappedKeyPatches.Apply(harmony, this.Monitor);
            Patches.ToolUsePatches.Apply(harmony, this.Monitor);
            Patches.FishingRodPatches.Apply(harmony, this.Monitor);
            Patches.SlingshotPatches.Apply(harmony, this.Monitor);
            Patches.SlingshotAimPatches.Apply(harmony, this.Monitor);
            Patches.InventoryManagementPatches.Apply(harmony, this.Monitor);
            Patches.CarpenterMenuPatches.Apply(harmony, this.Monitor);
            Patches.FurniturePlacementPatches.Apply(harmony, this.Monitor);
            Patches.JunimoNoteMenuPatches.Apply(harmony, this.Monitor);
            Patches.GameMenuPatches.Apply(harmony, this.Monitor);
            Patches.OptionsPagePatches.Apply(harmony, this.Monitor);
            Patches.OptionsPageInjectionPatches.Apply(harmony, this.Monitor);
            Patches.DialogueBoxPatches.Apply(harmony, this.Monitor);
            Patches.LoadGameMenuPatches.Apply(harmony, this.Monitor);
            Patches.LetterViewerMenuPatches.Apply(harmony, this.Monitor);
            Patches.GeodeMenuPatches.Apply(harmony, this.Monitor);
            Patches.CraftingPagePatches.Apply(harmony, this.Monitor);
            Patches.MuseumMenuPatches.Apply(harmony, this.Monitor);
            Patches.BootDiagnosticPatches.Apply(harmony, this.Monitor);
            Patches.RightStickCursorPatches.Apply(harmony, this.Monitor);
            Patches.BootDiagnosticPatches.ApplyAdditionalPatches(harmony, this.Monitor);
            Patches.ItemStowPatches.Apply(harmony, this.Monitor);

            // Register events
            helper.Events.GameLoop.GameLaunched += this.OnGameLaunched;
            helper.Events.GameLoop.SaveLoaded += this.OnSaveLoaded;
            helper.Events.Input.ButtonsChanged += this.OnButtonsChanged;
            helper.Events.GameLoop.UpdateTicking += this.OnUpdateTicking;
            helper.Events.GameLoop.UpdateTicked += this.OnUpdateTicked;
            helper.Events.Display.MenuChanged += this.OnMenuChanged;
            helper.Events.Display.RenderedHud += this.OnRenderedHud;

            // Developer test aid: scripted controller presses from sim-input.txt (no file, no effect).
            Patches.InputSimulator.Init(helper, this.Monitor);
            helper.Events.GameLoop.OneSecondUpdateTicked += (_, _) => Patches.InputSimulator.Poll();
            helper.Events.GameLoop.UpdateTicked += (_, _) => Patches.InputSimulator.Tick();
            helper.Events.GameLoop.UpdateTicked += (_, _) => Patches.ItemStowPatches.Tick();

            // Cache reflection for cutscene skip
            EventSkippableField = AccessTools.Field(typeof(Event), "skippable");
            EventSkippedField = AccessTools.Field(typeof(Event), "skipped");
            EventSkipMethod = AccessTools.Method(typeof(Event), "skipEvent");

            this.Monitor.Log("Android Consolizer loaded successfully.", LogLevel.Info);
        }

        /*********
        ** Private methods
        *********/
        /// <summary>Raised after the game is launched.</summary>
        private void OnGameLaunched(object sender, GameLaunchedEventArgs e)
        {
            // Register with Generic Mod Config Menu if available
            this.RegisterConfigMenu();
        }

        /// <summary>Raised after a save is loaded. Forces tool re-equip to fix first-use issue.</summary>
        private void OnSaveLoaded(object sender, StardewModdingAPI.Events.SaveLoadedEventArgs e)
        {
            // Fix: On load, the tool at index 0 isn't fully "equipped" until you cycle through.
            // Force a re-equip by cycling the tool index.
            var player = Game1.player;
            if (player != null)
            {
                int original = player.CurrentToolIndex;
                // Cycle to a different slot and back to force equip
                player.CurrentToolIndex = original == 0 ? 1 : 0;
                player.CurrentToolIndex = original;

                // Also reset our toolbar row tracking
                currentToolbarRow = original / 12;
                lastToolIndex = original;

                this.Monitor.Log($"Save loaded - forced tool re-equip at index {original}, row {currentToolbarRow}", LogLevel.Trace);

            }

            // #77: re-apply zoom + tool-hit-location options that Android doesn't persist across a
            // cold restart (StartupPreferences omits them). Values were saved on Options/GameMenu close.
            Patches.OptionsPagePatches.ApplySavedSettings();
            this.ApplyItemStowing();
        }

        /// <summary>Copies the Item Stowing setting into the game's own option
        /// (<c>Options.stowingMode</c>), which <c>Game1.pressUseToolButton</c> reads through
        /// <c>allowStowing</c>. Android hides the option, so this is the only way to change it there.</summary>
        private void ApplyItemStowing()
        {
            if (Game1.options == null) return;
            if (!Enum.TryParse(Config.ItemStowing, out Options.ItemStowingModes mode))
                mode = Options.ItemStowingModes.Off;
            if (Game1.options.stowingMode == mode) return;
            Game1.options.stowingMode = mode;
            this.Monitor.Log($"Item stowing set to {mode}.", LogLevel.Trace);
        }

        /// <summary>Raised when a menu is opened or closed.</summary>
        /// <summary>#12 right-stick cursor: draw the overworld cursor ourselves (the Android engine
        /// doesn't render an overworld cursor sprite). Auto-hides via timerUntilMouseFade.</summary>
        private void OnRenderedHud(object sender, StardewModdingAPI.Events.RenderedHudEventArgs e)
        {
            Patches.RightStickCursorPatches.DrawCursor(e.SpriteBatch);
        }

        private void OnMenuChanged(object sender, StardewModdingAPI.Events.MenuChangedEventArgs e)
        {
            // #18: When the museum donation menu closes, restore the SnappyMenus value
            // we forced on while it was open. Guarded inside the patch, so this is a
            // no-op for rearrange-mode MuseumMenu closes (we never forced the flag there).
            if (e.OldMenu is StardewValley.Menus.MuseumMenu)
            {
                Patches.MuseumMenuPatches.RestoreSnappyOnMenuClose();
            }

            // Clean up inventory management state when leaving inventory
            if (e.OldMenu is GameMenu)
            {
                Patches.InventoryManagementPatches.OnMenuClosed();
                Patches.FishingRodPatches.ClearSelection();
                Patches.SlingshotPatches.ClearSelection();
                // OnOptionsPageClosed also persists all serializable vanilla options (#77) when the
                // Options page was used this session — independent of the current tab at close.
                Patches.OptionsPagePatches.OnOptionsPageClosed();
            }

            // Fix snap navigation in ItemGrabMenu (chests, fishing treasure, etc.)
            if (Config.EnableConsoleChests && e.NewMenu is ItemGrabMenu itemGrabMenu)
            {
                Patches.ItemGrabMenuPatches.FixSnapNavigation(itemGrabMenu);
            }

            // Clean up swap-held-item state when leaving chest menu
            if (e.OldMenu is ItemGrabMenu)
            {
                Patches.ItemGrabMenuPatches.OnMenuClosed();
            }

            // Track CarpenterMenu open/close for grace period fix
            if (e.NewMenu is CarpenterMenu)
            {
                Patches.CarpenterMenuPatches.OnMenuOpened();
            }
            if (e.OldMenu is CarpenterMenu)
            {
                Patches.CarpenterMenuPatches.OnMenuClosed();
            }

            // Reset JunimoNoteMenu state
            if (e.OldMenu is JunimoNoteMenu || e.NewMenu is JunimoNoteMenu)
            {
                Patches.JunimoNoteMenuPatches.OnMenuChanged();
            }

            // Reset GeodeMenu state on every transition; on open, force
            // _showTooltip=true so the auto-tooltip kicks in.
            if (e.OldMenu is GeodeMenu || e.NewMenu is GeodeMenu)
            {
                Patches.GeodeMenuPatches.OnMenuChanged();
            }
            if (e.NewMenu is GeodeMenu newGeodeMenu)
            {
                Patches.GeodeMenuPatches.OnGeodeMenuOpened(newGeodeMenu);
            }

            // Notify GameMenuPatches on open
            if (e.NewMenu is GameMenu newGameMenu)
            {
                Patches.GameMenuPatches.OnGameMenuOpened(newGameMenu);
            }
        }

        /// <summary>Raised at start of each tick, BEFORE Game.Update(). Enforces our trigger
        /// slot target so the game's native trigger code can't corrupt the position.</summary>
        private void OnUpdateTicking(object sender, UpdateTickingEventArgs e)
        {
            if (!Context.IsWorldReady) return;
            var player = Game1.player;
            if (player == null) return;

            // #54b: capture the tool index at the start of the tick, before Game.Update
            // runs vanilla's pressSwitchToolButton. This is the clean, uncorrupted base
            // HandleTriggersDirectly falls back to for the first trigger press after a row
            // switch (when _triggerSlotTarget == -1). Snapshot unconditionally — it must be
            // valid even when there's no active trigger target.
            _preUpdateToolIndex = player.CurrentToolIndex;

            // Console Toolbar switched off: drop any trigger target so the slot isn't pinned.
            if (!Config.EnableConsoleToolbar)
            {
                _triggerSlotTarget = -1;
                return;
            }

            if (_triggerSlotTarget < 0) return;

            // Enforce our target position BEFORE Game.Update() runs.
            // This prevents the game's native trigger code from compounding moves.
            if (player.CurrentToolIndex != _triggerSlotTarget)
                player.CurrentToolIndex = _triggerSlotTarget;
        }

        /// <summary>Raised every game tick. Used to enforce toolbar row locking and handle triggers.</summary>
        private void OnUpdateTicked(object sender, UpdateTickedEventArgs e)
        {
            // #25 diagnostic (VerboseLogging-gated): once-per-tick charge-state snapshot while an
            // upgraded Hoe/Watering Can is mid-charge, so the move-while-charging fix can be
            // verified from the log without a playtest.
            Patches.ToolUsePatches.LogChargeStateIfVerbose();

            // #25b diagnostic (VerboseLogging-gated): once-per-tick slingshot control-state snapshot
            // while a Slingshot is equipped, so we can pin where Android breaks aim/movement.
            Patches.SlingshotAimPatches.LogAimStateIfVerbose();

            // #12 right-stick cursor: tell the game the cursor is the active pointer while the
            // right stick moves it, so the engine draws the overworld cursor and aims tools at
            // the cursor tile (Game1 leaves lastCursorMotionWasMouse=false on the right-stick path).
            Patches.RightStickCursorPatches.EnforceTick();

            // #12 diagnostic (VerboseLogging-gated): once-per-tick engine cursor state while the
            // right stick moves in the overworld.
            Patches.RightStickCursorPatches.DiagnosticTick();

            // Cutscene skip: detect Start press via GetState edge detection
            // (SMAPI can't see Start because it's suppressed at GetState level during events)
            if (Config.EnableCutsceneSkip && Patches.GameplayButtonPatches.StartPressedThisTick)
            {
                Patches.GameplayButtonPatches.StartPressedThisTick = false;
                if (Game1.CurrentEvent != null)
                    HandleCutsceneSkip();
            }

            // Start press/release/hold detection — polled from RawStartPressed because Start is
            // suppressed at GetState level (otherwise Game1.UpdateControlInput opens GameMenu the
            // instant Start is pressed, defeating hold-vs-tap detection). The GetState-level
            // suppression also hides the press from SMAPI events, so OnButtonsChanged can't see it.
            if (Config.EnableJournalButton)
            {
                bool rawStart = Patches.GameplayButtonPatches.RawStartPressed;
                bool inGameplay = Game1.activeClickableMenu == null && Context.IsPlayerFree;

                if (rawStart && !_prevRawStartPressedJournal)
                {
                    // Press edge — start the hold timer.
                    if (Config.VerboseLogging)
                        this.Monitor.Log($"[StartHold] PRESS edge — inGameplay={inGameplay}, activeMenu={Game1.activeClickableMenu?.GetType().Name ?? "null"}, IsPlayerFree={Context.IsPlayerFree}, tick={Game1.ticks}", LogLevel.Debug);
                    if (inGameplay)
                    {
                        _startPressedTick = Game1.ticks;
                        _startHoldHandled = false;
                    }
                }
                else if (!rawStart && _prevRawStartPressedJournal)
                {
                    // Release edge — short tap opens GameMenu (vanilla behaviour) if no hold fired.
                    int heldTicks = _startPressedTick >= 0 ? Game1.ticks - _startPressedTick : -1;
                    if (Config.VerboseLogging)
                        this.Monitor.Log($"[StartHold] RELEASE edge — heldTicks={heldTicks}, holdHandled={_startHoldHandled}, inGameplay={inGameplay}, activeMenu={Game1.activeClickableMenu?.GetType().Name ?? "null"}", LogLevel.Debug);
                    if (_startPressedTick >= 0 && !_startHoldHandled && inGameplay)
                    {
                        if (Config.VerboseLogging)
                            this.Monitor.Log("[StartHold] TAP fire — opening GameMenu.", LogLevel.Debug);
                        Game1.activeClickableMenu = new GameMenu();
                    }
                    _startPressedTick = -1;
                    _startHoldHandled = false;
                }
                else if (_startPressedTick >= 0 && !_startHoldHandled
                    && Game1.ticks - _startPressedTick >= StartHoldThreshold
                    && inGameplay)
                {
                    // Hold crossed threshold — open Quest Log.
                    if (Config.VerboseLogging)
                        this.Monitor.Log($"[StartHold] HOLD threshold crossed at heldTicks={Game1.ticks - _startPressedTick} — opening Quest Log.", LogLevel.Debug);
                    _startHoldHandled = true;
                    OpenQuestLog();
                }

                _prevRawStartPressedJournal = rawStart;
            }
            else
            {
                _prevRawStartPressedJournal = false;
                _startPressedTick = -1;
                _startHoldHandled = false;
            }

            // Reset cutscene skip state when event ends or timeout expires
            if (cutsceneSkipPending)
            {
                if (Game1.CurrentEvent == null || Game1.ticks - cutsceneSkipFirstPressTick > 180)
                {
                    cutsceneSkipPending = false;
                    cutsceneSkipFirstPressTick = -1;
                }
            }

            // X/Y swap is now handled by GameplayButtonPatches at the GamePad.GetState level

            // Clear furniture debounce suppress flag when tool button is released (or the
            // debounce is switched off, which this also handles)
            Patches.CarpenterMenuPatches.OnFurnitureUpdateTicked();

            // Update inventory management (maintain held item visual) when in inventory menu
            if (Config.EnableConsoleInventory && Game1.activeClickableMenu is GameMenu gameMenu && gameMenu.currentTab == GameMenu.inventoryTab)
            {
                Patches.InventoryManagementPatches.OnUpdateTicked();
            }

            // Only enforce toolbar fix during gameplay
            if (!Config.EnableConsoleToolbar || Game1.activeClickableMenu != null || !Context.IsPlayerFree)
            {
                // Reset trigger states when not in gameplay
                _leftTriggerPressed = false;
                _rightTriggerPressed = false;
                _leftTriggerReleaseStreak = 0;
                _rightTriggerReleaseStreak = 0;
                return;
            }

            var player = Game1.player;
            if (player == null) return;

            int maxItems = player.MaxItems;
            int maxRows = maxItems / 12;

            // Clamp currentToolbarRow to valid range
            if (currentToolbarRow >= maxRows)
                currentToolbarRow = maxRows - 1;
            if (currentToolbarRow < 0)
                currentToolbarRow = 0;

            // Share row state with the Farmer setter patch
            Patches.FarmerPatches.CurrentToolbarRow = currentToolbarRow;

            int expectedRowStart = currentToolbarRow * 12;
            int expectedRowEnd = expectedRowStart + 11;

            // 3.8.2 diagnostic — detect a stale currentToolbarRow (H1): if the game's own
            // CurrentToolIndex sits in a different row than the mod thinks we're on, something
            // OUTSIDE the mod (e.g. native ZL/ZR trigger handling, which is unsuppressed in
            // bumper mode) moved the row without updating currentToolbarRow. Log once per
            // transition, BEFORE the row-lock below yanks the index back. Captured here means
            // the row-lock is fighting the game every tick.
            if (Config.VerboseLogging)
            {
                int idxRowNow = player.CurrentToolIndex / 12;
                if (idxRowNow != currentToolbarRow)
                {
                    if (_lastDiagDesyncRow != idxRowNow)
                    {
                        LogToolbarDiag($"DESYNC idxRow={idxRowNow}!=row={currentToolbarRow}");
                        _lastDiagDesyncRow = idxRowNow;
                    }
                }
                else
                {
                    _lastDiagDesyncRow = -2; // back in sync — re-arm for the next transition
                }
            }

            // Handle triggers directly via GamePadState
            HandleTriggersDirectly(player, expectedRowStart);

            // Force CurrentToolIndex to stay in the current row
            int currentIndex = player.CurrentToolIndex;
            if (currentIndex < expectedRowStart || currentIndex > expectedRowEnd)
            {
                // Keep the position within row (0-11), but force to current row
                int positionInRow = currentIndex % 12;
                int correctedIndex = expectedRowStart + positionInRow;

                if (Config.VerboseLogging && currentIndex != lastToolIndex)
                {
                    this.Monitor.Log($"Row lock: Index {currentIndex} outside row {currentToolbarRow} ({expectedRowStart}-{expectedRowEnd}), correcting to {correctedIndex}", LogLevel.Debug);
                }

                player.CurrentToolIndex = correctedIndex;
                currentIndex = correctedIndex;
            }

            lastToolIndex = currentIndex;
        }

        /// <summary>Handle trigger input directly via GamePadState for slot navigation.</summary>
        private void HandleTriggersDirectly(Farmer player, int rowStart)
        {
            // Skip if using D-pad for toolbar navigation
            if (Config.UseBumpersInsteadOfTriggers)
                return;

            // Read raw trigger values cached by GetState_Postfix before it zeroes them.
            // Triggers are zeroed at GetState level to block the game's own toolbar navigation.
            float leftTrigger = Patches.GameplayButtonPatches.RawLeftTrigger;
            float rightTrigger = Patches.GameplayButtonPatches.RawRightTrigger;

            // Debug: log raw trigger values, throttled to changes only. Logging every held frame
            // floods ~18 DEBUG writes/sec while a trigger is held (analog ramp spans many frames),
            // which stalls slot-change input on Android — dedupe on the rounded value.
            if (Config.VerboseLogging && (leftTrigger > 0.01f || rightTrigger > 0.01f))
            {
                string trigKey = $"{leftTrigger:F1}|{rightTrigger:F1}";
                if (trigKey != _lastTrigLog)
                {
                    _lastTrigLog = trigKey;
                    this.Monitor.Log($"Triggers raw: LT={leftTrigger:F2}, RT={rightTrigger:F2}", LogLevel.Debug);
                }
            }

            // Use _triggerSlotTarget as base — it persists our last trigger-set position
            // and is immune to the game's corruption. OnUpdateTicking enforces it before
            // Game.Update each tick, so the game can never compound moves.
            // #54b: when _triggerSlotTarget is cleared (first press after a row switch), use
            // the start-of-tick snapshot, NOT player.CurrentToolIndex — the latter has already
            // been moved by vanilla's pressSwitchToolButton this tick, which would stack on our
            // own move and skip two slots.
            int baseIndex = _triggerSlotTarget >= 0 ? _triggerSlotTarget
                : (_preUpdateToolIndex >= 0 ? _preUpdateToolIndex : player.CurrentToolIndex);
            int positionInRow = baseIndex % 12;

            // LEFT TRIGGER state machine
            if (leftTrigger > TriggerPressThreshold)
            {
                if (!_leftTriggerPressed)
                {
                    _leftTriggerPressed = true;
                    int newPosition = positionInRow - 1;
                    if (newPosition < 0) newPosition = 11; // Wrap to end of row
                    int newIndex = rowStart + newPosition;
                    player.CurrentToolIndex = newIndex;
                    _triggerSlotTarget = newIndex;
                    Game1.playSound("shwip");
                    if (Config.VerboseLogging)
                        this.Monitor.Log($"LT (direct): Position {positionInRow} -> {newPosition}, Index {baseIndex} -> {newIndex}", LogLevel.Debug);
                }
                _leftTriggerReleaseStreak = 0;
            }
            else if (leftTrigger < TriggerReleaseThreshold)
            {
                if (_leftTriggerPressed)
                {
                    _leftTriggerReleaseStreak++;
                    if (_leftTriggerReleaseStreak >= TriggerReleaseConfirmTicks)
                    {
                        _leftTriggerPressed = false;
                        _leftTriggerReleaseStreak = 0;
                    }
                }
            }
            // else: between thresholds — hysteresis band, keep current state, don't accumulate streak

            // Recompute base AFTER LT may have moved it, so RT-same-tick uses the new position.
            baseIndex = _triggerSlotTarget >= 0 ? _triggerSlotTarget
                : (_preUpdateToolIndex >= 0 ? _preUpdateToolIndex : player.CurrentToolIndex);
            positionInRow = baseIndex % 12;

            // RIGHT TRIGGER state machine
            if (rightTrigger > TriggerPressThreshold)
            {
                if (!_rightTriggerPressed)
                {
                    _rightTriggerPressed = true;
                    int newPosition = positionInRow + 1;
                    if (newPosition > 11) newPosition = 0; // Wrap to start of row
                    int newIndex = rowStart + newPosition;
                    player.CurrentToolIndex = newIndex;
                    _triggerSlotTarget = newIndex;
                    Game1.playSound("shwip");
                    if (Config.VerboseLogging)
                        this.Monitor.Log($"RT (direct): Position {positionInRow} -> {newPosition}, Index {baseIndex} -> {newIndex}", LogLevel.Debug);
                }
                _rightTriggerReleaseStreak = 0;
            }
            else if (rightTrigger < TriggerReleaseThreshold)
            {
                if (_rightTriggerPressed)
                {
                    _rightTriggerReleaseStreak++;
                    if (_rightTriggerReleaseStreak >= TriggerReleaseConfirmTicks)
                    {
                        _rightTriggerPressed = false;
                        _rightTriggerReleaseStreak = 0;
                    }
                }
            }

            // Post-Update correction: undo any game moves this tick
            if (_triggerSlotTarget >= 0 && player.CurrentToolIndex != _triggerSlotTarget)
            {
                if (Config.VerboseLogging)
                    this.Monitor.Log($"Slot correction: game moved to {player.CurrentToolIndex}, correcting to {_triggerSlotTarget}", LogLevel.Debug);
                player.CurrentToolIndex = _triggerSlotTarget;
            }
        }

        /// <summary>Raised when buttons are pressed or released.</summary>
        private void OnButtonsChanged(object sender, ButtonsChangedEventArgs e)
        {
            // Log all button changes for debugging
            if (Config.VerboseLogging && e.Pressed.Any())
            {
                this.Monitor.Log($"Buttons pressed: {string.Join(", ", e.Pressed)}", LogLevel.Debug);
            }

            // 3.8.2 Switch Pro toolbar diagnostic — edge-triggered, always on for this build.
            // Fire on press OR release of any row/item-switch button while in gameplay, so the
            // log shows exactly what ZL/ZR and L/R report and the state around a row switch.
            if (Config.VerboseLogging && Config.EnableConsoleToolbar
                && Game1.activeClickableMenu == null && Context.IsPlayerFree)
            {
                foreach (var btn in DiagToolbarButtons)
                {
                    if (e.Pressed.Contains(btn)) LogToolbarDiag("PRESS  " + btn);
                    if (e.Released.Contains(btn)) LogToolbarDiag("RELEASE " + btn);
                }
            }

            // Clear trigger slot enforcement when bumpers or D-pad are used for navigation,
            // so those methods can freely change the toolbar slot.
            if (_triggerSlotTarget >= 0 &&
                (e.Pressed.Contains(SButton.LeftShoulder) || e.Pressed.Contains(SButton.RightShoulder) ||
                 e.Pressed.Contains(SButton.DPadLeft) || e.Pressed.Contains(SButton.DPadRight)))
            {
                _triggerSlotTarget = -1;
            }

            // Handle inventory menu buttons (sort, bait/tackle)
            if (Game1.activeClickableMenu is GameMenu gameMenu && gameMenu.currentTab == GameMenu.inventoryTab)
            {
                // Note: Y button hold-repeat is handled via polling in InventoryManagementPatches.OnUpdateTicked

                foreach (var button in e.Pressed)
                {
                    // CRITICAL: Always suppress raw ControllerX in inventory to prevent Android deletion bug
                    if (button == SButton.ControllerX && Config.EnableConsoleChests)
                    {
                        if (Config.VerboseLogging)
                            this.Monitor.Log($"Suppressing raw X button in inventory to prevent deletion", LogLevel.Debug);
                        this.Helper.Input.Suppress(button);
                    }

                    SButton remapped = ButtonRemapper.Remap(button);

                    // A button (after remapping) = Console-style inventory management
                    if (remapped == SButton.ControllerA)
                    {
                        // Try console-style inventory management first
                        if (Config.EnableConsoleInventory)
                        {
                            if (Patches.InventoryManagementPatches.HandleAButton(gameMenu, this.Monitor))
                            {
                                this.Helper.Input.Suppress(button);
                                continue; // Handled by inventory management
                            }
                        }

                        // Fall back to fishing rod bait / slingshot ammo tracking
                        if (Config.EnableConsoleInventory)
                        {
                            Patches.FishingRodPatches.OnAButtonPressed(gameMenu, this.Monitor);
                            Patches.SlingshotPatches.OnAButtonPressed(gameMenu, this.Monitor);
                            // Don't suppress - let normal A behavior continue
                        }
                    }

                    // Y button (after remapping) = Fishing rod bait/tackle management
                    // Note: Single-stack pickup is handled via polling in InventoryManagementPatches.OnUpdateTicked
                    if (remapped == SButton.ControllerY)
                    {
                        // Try fishing rod bait/tackle management first
                        if (Config.EnableConsoleInventory)
                        {
                            if (Patches.FishingRodPatches.TryHandleBaitTackle(gameMenu, this.Helper, this.Monitor))
                            {
                                this.Helper.Input.Suppress(button);
                                continue; // Handled by fishing rod
                            }
                        }

                        // Try slingshot ammo management
                        if (Config.EnableConsoleInventory)
                        {
                            if (Patches.SlingshotPatches.TryHandleAmmo(gameMenu, this.Helper, this.Monitor))
                            {
                                this.Helper.Input.Suppress(button);
                                continue; // Handled by slingshot
                            }
                        }
                        // Single-stack pickup is handled via polling in OnUpdateTicked
                    }

                    // X button (after remapping) = Sort inventory
                    if (remapped == SButton.ControllerX && Config.EnableConsoleChests)
                    {
                        if (Config.VerboseLogging)
                            this.Monitor.Log($"Intercepting {button} (remapped to X) in inventory - sorting", LogLevel.Debug);
                        this.Helper.Input.Suppress(button);
                        Patches.InventoryPagePatches.SortPlayerInventory();
                    }
                }
            }

            // Shop quantity adjustment with bumpers (when triggers don't work)
            if (Config.EnableConsoleShops && Config.UseBumpersInsteadOfTriggers && Game1.activeClickableMenu is ShopMenu shopMenu)
            {
                HandleShopBumperQuantity(e, shopMenu);
            }

            // Shop quantity adjustment in non-bumper mode: LB/RB = +/-10
            if (Config.EnableConsoleShops && !Config.UseBumpersInsteadOfTriggers && Game1.activeClickableMenu is ShopMenu shopMenuNonBumper)
            {
                HandleShopQuantityNonBumper(e, shopMenuNonBumper);
            }

            // Cutscene skip and Start tap-vs-hold are both handled in OnUpdateTicked via
            // GetState edge detection (Start is suppressed at GetState level so the game
            // can't open GameMenu instantly, which also hides the press from SMAPI events).

            // Toolbar navigation fix - only when NOT in a menu (during gameplay)
            if (Config.EnableConsoleToolbar && Game1.activeClickableMenu == null && Context.IsPlayerFree)
            {
                HandleToolbarNavigation(e);
            }
        }

        /// <summary>Opens the Quest Log menu, handling Android's different constructor signature.</summary>
        private void OpenQuestLog()
        {
            try
            {
                // Android QuestLog requires an int parameter (page index), PC version has parameterless constructor
                // Use reflection to handle both cases
                var questLogType = typeof(QuestLog);
                var ctorWithInt = questLogType.GetConstructor(new[] { typeof(int) });

                if (ctorWithInt != null)
                {
                    Game1.activeClickableMenu = (IClickableMenu)ctorWithInt.Invoke(new object[] { 0 });
                }
                else
                {
                    Game1.activeClickableMenu = (IClickableMenu)Activator.CreateInstance(questLogType);
                }
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"Failed to open Quest Log: {ex.Message}", LogLevel.Error);
            }
        }

        /// <summary>Handle cutscene skip with Start button.
        /// First press: simulate a screen touch so the game shows its native skip icon.
        /// Second press within 3 seconds: skip the event directly.</summary>
        private void HandleCutsceneSkip()
        {
            try
            {
                var currentEvent = Game1.CurrentEvent;
                if (currentEvent == null || EventSkippableField == null)
                    return;

                bool isSkippable = (bool)EventSkippableField.GetValue(currentEvent);
                if (!isSkippable)
                    return;

                int currentTick = Game1.ticks;
                int ticksSinceFirstPress = currentTick - cutsceneSkipFirstPressTick;
                const int skipWindowTicks = 180; // 3 seconds at 60fps

                if (cutsceneSkipPending && ticksSinceFirstPress <= skipWindowTicks)
                {
                    // Second press within window — skip the event
                    EventSkippedField?.SetValue(currentEvent, true);
                    EventSkipMethod?.Invoke(currentEvent, null);

                    this.Monitor.Log("Cutscene skipped (Start pressed twice)", LogLevel.Info);
                    cutsceneSkipPending = false;
                    cutsceneSkipFirstPressTick = -1;
                }
                else
                {
                    // First press — simulate a screen touch so the game shows its native skip icon.
                    // GetMouseState postfix will report LeftButton as Pressed for this tick.
                    Patches.GameplayButtonPatches.SimulateTouchClickOnTick = currentTick;
                    cutsceneSkipFirstPressTick = currentTick;
                    cutsceneSkipPending = true;

                    this.Monitor.Log("Cutscene skip: simulated touch to show skip icon, press Start again to confirm", LogLevel.Info);
                }
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"Error in cutscene skip: {ex.Message}", LogLevel.Error);
            }
        }

        /// <summary>Handle shop quantity adjustment with bumpers when triggers aren't available.</summary>
        private void HandleShopBumperQuantity(ButtonsChangedEventArgs e, ShopMenu shopMenu)
        {
            // In bumper mode: LB/RB = +/-1
            // LB - Decrease quantity by 1
            if (e.Pressed.Contains(SButton.LeftShoulder))
            {
                this.Helper.Input.Suppress(SButton.LeftShoulder);
                Patches.ShopMenuPatches.AdjustQuantity(shopMenu, -1);
                Patches.ShopMenuPatches.StartLBHold();
            }

            // RB - Increase quantity by 1
            if (e.Pressed.Contains(SButton.RightShoulder))
            {
                this.Helper.Input.Suppress(SButton.RightShoulder);
                Patches.ShopMenuPatches.AdjustQuantity(shopMenu, 1);
                Patches.ShopMenuPatches.StartRBHold();
            }
        }

        /// <summary>Handle shop quantity adjustment in non-bumper mode: LB/RB = +/-10.</summary>
        private void HandleShopQuantityNonBumper(ButtonsChangedEventArgs e, ShopMenu shopMenu)
        {
            // In non-bumper mode: LB/RB = +/-10
            // LB - Decrease quantity by 10
            if (e.Pressed.Contains(SButton.LeftShoulder))
            {
                this.Helper.Input.Suppress(SButton.LeftShoulder);
                Patches.ShopMenuPatches.AdjustQuantity(shopMenu, -10);
                Patches.ShopMenuPatches.StartLBHold();
            }

            // RB - Increase quantity by 10
            if (e.Pressed.Contains(SButton.RightShoulder))
            {
                this.Helper.Input.Suppress(SButton.RightShoulder);
                Patches.ShopMenuPatches.AdjustQuantity(shopMenu, 10);
                Patches.ShopMenuPatches.StartRBHold();
            }
        }

        /// <summary>Handle toolbar navigation with LB/RB for row switching and LT/RT for slot movement.</summary>
        private void HandleToolbarNavigation(ButtonsChangedEventArgs e)
        {
            var player = Game1.player;
            if (player == null) return;

            // Debug: Log D-pad mode status when D-pad is pressed
            if (Config.VerboseLogging && (e.Pressed.Contains(SButton.DPadUp) || e.Pressed.Contains(SButton.DPadDown) ||
                e.Pressed.Contains(SButton.DPadLeft) || e.Pressed.Contains(SButton.DPadRight)))
            {
                this.Monitor.Log($"D-Pad pressed. UseBumpersInsteadOfTriggers = {Config.UseBumpersInsteadOfTriggers}", LogLevel.Debug);
            }

            int currentIndex = player.CurrentToolIndex;
            int maxItems = player.MaxItems;
            int maxRows = maxItems / 12;
            int currentRow = currentIndex / 12;
            int positionInRow = currentIndex % 12;

            // Check if using D-pad for toolbar navigation
            if (Config.UseBumpersInsteadOfTriggers)
            {
                // D-pad Up - Previous row
                if (e.Pressed.Contains(SButton.DPadUp))
                {
                    this.Helper.Input.Suppress(SButton.DPadUp);
                    int newRow = currentToolbarRow - 1;
                    if (newRow < 0) newRow = maxRows - 1;
                    currentToolbarRow = newRow;
                    int newIndex = (newRow * 12) + positionInRow;
                    player.CurrentToolIndex = newIndex;
                    Game1.playSound("shwip");
                    if (Config.VerboseLogging)
                        this.Monitor.Log($"DPad Up: Row {currentRow} -> {newRow}, Index {currentIndex} -> {newIndex}", LogLevel.Debug);
                }

                // D-pad Down - Next row
                if (e.Pressed.Contains(SButton.DPadDown))
                {
                    this.Helper.Input.Suppress(SButton.DPadDown);
                    int newRow = currentToolbarRow + 1;
                    if (newRow >= maxRows) newRow = 0;
                    currentToolbarRow = newRow;
                    int newIndex = (newRow * 12) + positionInRow;
                    player.CurrentToolIndex = newIndex;
                    Game1.playSound("shwip");
                    if (Config.VerboseLogging)
                        this.Monitor.Log($"DPad Down: Row {currentRow} -> {newRow}, Index {currentIndex} -> {newIndex}", LogLevel.Debug);
                }

                // LB / D-pad Left - Move left in current row
                if (e.Pressed.Contains(SButton.LeftShoulder) || e.Pressed.Contains(SButton.DPadLeft))
                {
                    if (e.Pressed.Contains(SButton.LeftShoulder))
                        this.Helper.Input.Suppress(SButton.LeftShoulder);
                    if (e.Pressed.Contains(SButton.DPadLeft))
                        this.Helper.Input.Suppress(SButton.DPadLeft);
                    int newPosition = positionInRow - 1;
                    if (newPosition < 0) newPosition = 11;
                    int newIndex = (currentRow * 12) + newPosition;
                    player.CurrentToolIndex = newIndex;
                    Game1.playSound("shwip");
                    if (Config.VerboseLogging)
                        this.Monitor.Log($"Left: Position {positionInRow} -> {newPosition}, Index {currentIndex} -> {newIndex}", LogLevel.Debug);
                }

                // RB / D-pad Right - Move right in current row
                if (e.Pressed.Contains(SButton.RightShoulder) || e.Pressed.Contains(SButton.DPadRight))
                {
                    if (e.Pressed.Contains(SButton.RightShoulder))
                        this.Helper.Input.Suppress(SButton.RightShoulder);
                    if (e.Pressed.Contains(SButton.DPadRight))
                        this.Helper.Input.Suppress(SButton.DPadRight);
                    int newPosition = positionInRow + 1;
                    if (newPosition > 11) newPosition = 0;
                    int newIndex = (currentRow * 12) + newPosition;
                    player.CurrentToolIndex = newIndex;
                    Game1.playSound("shwip");
                    if (Config.VerboseLogging)
                        this.Monitor.Log($"Right: Position {positionInRow} -> {newPosition}, Index {currentIndex} -> {newIndex}", LogLevel.Debug);
                }
            }
            else
            {
                // Standard navigation: LB/RB for rows, LT/RT for slots
                // LB - Previous row
                if (e.Pressed.Contains(SButton.LeftShoulder))
                {
                    this.Helper.Input.Suppress(SButton.LeftShoulder);
                    int newRow = currentToolbarRow - 1;
                    if (newRow < 0) newRow = maxRows - 1;
                    currentToolbarRow = newRow;
                    int newIndex = (newRow * 12) + positionInRow;
                    player.CurrentToolIndex = newIndex;
                    // #54b: re-arm trigger enforcement on the new row's slot. OnButtonsChanged
                    // cleared _triggerSlotTarget to -1 just before this; leaving it -1 means the
                    // FIRST trigger press after the row switch isn't enforced pre-Update, so
                    // vanilla pressSwitchToolButton moves the index and HandleTriggersDirectly
                    // then adds another move => +2. Holding the target here keeps OnUpdateTicking
                    // enforcing the position so vanilla can't corrupt it.
                    _triggerSlotTarget = newIndex;
                    Game1.playSound("shwip");
                    if (Config.VerboseLogging)
                        this.Monitor.Log($"LB: Row {currentRow} -> {newRow}, Index {currentIndex} -> {newIndex}", LogLevel.Debug);
                }

                // RB - Next row
                if (e.Pressed.Contains(SButton.RightShoulder))
                {
                    this.Helper.Input.Suppress(SButton.RightShoulder);
                    int newRow = currentToolbarRow + 1;
                    if (newRow >= maxRows) newRow = 0;
                    currentToolbarRow = newRow;
                    int newIndex = (newRow * 12) + positionInRow;
                    player.CurrentToolIndex = newIndex;
                    // #54b: re-arm trigger enforcement on the new row's slot (see LB block above).
                    _triggerSlotTarget = newIndex;
                    Game1.playSound("shwip");
                    if (Config.VerboseLogging)
                        this.Monitor.Log($"RB: Row {currentRow} -> {newRow}, Index {currentIndex} -> {newIndex}", LogLevel.Debug);
                }

                // LT/RT slot navigation is handled by HandleTriggersDirectly() in OnUpdateTicked
                // with proper release-gated edge detection. Here we only suppress the SMAPI events
                // so they don't leak through to the game's own trigger handling.
                if (e.Pressed.Contains(SButton.LeftTrigger))
                    this.Helper.Input.Suppress(SButton.LeftTrigger);
                if (e.Pressed.Contains(SButton.RightTrigger))
                    this.Helper.Input.Suppress(SButton.RightTrigger);
            }
        }

        /// <summary>Generate the controls display text based on current layout and style.</summary>
        private string GetControlsDisplay()
        {
            if (Config?.EnableButtonRemapping == false)
            {
                return "Button remapping is disabled.\nAll buttons use Android default mapping.\n" +
                       "(Enable Button Remapping above to customize)";
            }

            var layout = Config?.ControllerLayout ?? ControllerLayout.Switch;
            var style = Config?.ControlStyle ?? ControlStyle.Switch;

            // Determine button labels based on layout
            string aLabel, bLabel, xLabel, yLabel;

            if (layout == ControllerLayout.PlayStation)
            {
                aLabel = "Cross"; bLabel = "Circle"; xLabel = "Square"; yLabel = "Triangle";
            }
            else
            {
                aLabel = "A"; bLabel = "B"; xLabel = "X"; yLabel = "Y";
            }

            // A/B swap is based on layout vs style mismatch
            bool isXboxLayout = layout == ControllerLayout.Xbox || layout == ControllerLayout.PlayStation;
            bool isXboxStyle = style == ControlStyle.Xbox;
            bool swapAB = isXboxLayout != isXboxStyle;

            // Determine what A and B do based on style
            string aGameplay, bGameplay, aMenu, bMenu;

            if (swapAB)
            {
                aGameplay = "Cancel / Open Inventory";
                bGameplay = "Confirm / Talk / Pickup";
                aMenu = "Back / Close Menu";
                bMenu = "Confirm / Purchase / Ship Stack";
            }
            else
            {
                aGameplay = "Confirm / Talk / Pickup";
                bGameplay = "Cancel / Open Inventory";
                aMenu = "Confirm / Purchase / Ship Stack";
                bMenu = "Back / Close Menu";
            }

            // X/Y functions are ALWAYS positional based on layout:
            // Left button = Use Tool (gameplay), Add to Stacks (menu)
            // Top button = Crafting Menu (gameplay), Sort Inventory (menu)
            string xGameplay, yGameplay, xMenu, yMenu;

            if (layout == ControllerLayout.Switch)
            {
                // Switch: X is top, Y is left
                xGameplay = "Open Crafting Menu";
                yGameplay = "Use Tool";
                xMenu = "Sort Inventory";
                yMenu = "Add to Stacks / Ship One";
            }
            else
            {
                // Xbox/PS: X is left, Y is top
                xGameplay = "Use Tool";
                yGameplay = "Open Crafting Menu";
                xMenu = "Add to Stacks / Ship One";
                yMenu = "Sort Inventory";
            }

            // Toolbar controls depend on D-pad mode
            string toolbarControls;
            if (Config?.UseBumpersInsteadOfTriggers == true)
            {
                toolbarControls = "--- TOOLBAR (D-Pad Mode) ---\n" +
                                  "D-Pad Up/Down - Switch Rows\n" +
                                  "LB/RB/D-Pad L/R - Move Left/Right";
            }
            else
            {
                toolbarControls = "--- TOOLBAR ---\n" +
                                  "LB/RB - Switch Rows\n" +
                                  "LT/RT - Move Left/Right";
            }

            // Start button function
            string startGameplay = Config?.EnableJournalButton == true
                ? "Open Inventory (tap) / Open Journal (hold)"
                : "Open Inventory";

            // Format with consistent ABXY order for both sections
            return $"--- GAMEPLAY ---\n" +
                   $"{aLabel} - {aGameplay}\n" +
                   $"{bLabel} - {bGameplay}\n" +
                   $"{xLabel} - {xGameplay}\n" +
                   $"{yLabel} - {yGameplay}\n" +
                   $"Start - {startGameplay}\n\n" +
                   $"--- MENUS ---\n" +
                   $"{aLabel} - {aMenu}\n" +
                   $"{bLabel} - {bMenu}\n" +
                   $"{xLabel} - {xMenu}\n" +
                   $"{yLabel} - {yMenu}\n\n" +
                   toolbarControls;
        }

        /// <summary>Register the config menu with GMCM.</summary>
        private void RegisterConfigMenu()
        {
            // Get Generic Mod Config Menu's API
            var configMenu = this.Helper.ModRegistry.GetApi<IGenericModConfigMenuApi>("spacechase0.GenericModConfigMenu");
            if (configMenu is null)
            {
                this.Monitor.Log("Generic Mod Config Menu not found - config will only be available via config.json", LogLevel.Info);
                return;
            }

            // Register mod
            configMenu.Register(
                mod: this.ModManifest,
                reset: () =>
                {
                    Config = new ModConfig();
                    ButtonMapping.ButtonMapService.Load(Config);
                },
                save: () =>
                {
                    this.Helper.WriteConfig(Config);
                    ButtonMapping.ButtonMapService.Load(Config);
                    this.ApplyItemStowing();
                }
            );

            // Version Display - AT TOP
            configMenu.AddSectionTitle(
                mod: this.ModManifest,
                text: () => $"Android Consolizer v{this.ModManifest.Version}"
            );

            // Controller Settings
            configMenu.AddSectionTitle(
                mod: this.ModManifest,
                text: () => "Controller Settings"
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Button Remapping",
                tooltip: () => "Remap A/B and X/Y buttons based on your controller layout and control style.\nWhen disabled, all buttons pass through unmodified (Android default mapping).",
                getValue: () => Config.EnableButtonRemapping,
                setValue: value => Config.EnableButtonRemapping = value
            );

            configMenu.AddTextOption(
                mod: this.ModManifest,
                name: () => "Controller Layout",
                tooltip: () => "The physical button layout of your controller. Requires Button Remapping.\n" +
                              "Switch/Odin: A=right, B=bottom, X=top, Y=left\n" +
                              "Xbox: A=bottom, B=right, X=left, Y=top\n" +
                              "PlayStation: Same as Xbox (Cross=A, Circle=B, Square=X, Triangle=Y)",
                getValue: () => Config.ControllerLayout.ToString(),
                setValue: value => Config.ControllerLayout = Enum.Parse<ControllerLayout>(value),
                allowedValues: new[] { "Switch", "Xbox", "PlayStation" },
                formatAllowedValue: value => value switch
                {
                    "Switch" => "Switch",
                    "Xbox" => "Xbox",
                    "PlayStation" => "PlayStation",
                    _ => value
                }
            );

            configMenu.AddTextOption(
                mod: this.ModManifest,
                name: () => "Control Style",
                tooltip: () => "Which console's control scheme you want. Requires Button Remapping.\n" +
                              "Switch: Right=confirm, Bottom=cancel\n" +
                              "Xbox/PS: Bottom=confirm, Right=cancel",
                getValue: () => Config.ControlStyle.ToString(),
                setValue: value => Config.ControlStyle = Enum.Parse<ControlStyle>(value),
                allowedValues: new[] { "Switch", "Xbox" },
                formatAllowedValue: value => value switch
                {
                    "Switch" => "Switch style",
                    "Xbox" => "Xbox/PS style",
                    _ => value
                }
            );

            // Button Controls Display (dynamic based on layout/style)
            configMenu.AddSectionTitle(
                mod: this.ModManifest,
                text: () => "Your Controls"
            );

            configMenu.AddParagraph(
                mod: this.ModManifest,
                text: () => "(Save and reopen this menu to see updated controls)"
            );

            configMenu.AddParagraph(
                mod: this.ModManifest,
                text: () => GetControlsDisplay()
            );

            // Feature Toggles
            configMenu.AddSectionTitle(
                mod: this.ModManifest,
                text: () => "Feature Toggles"
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Console Chests",
                tooltip: () => "Sort (X), fill stacks (Y), sidebar navigation, color picker, and A/Y item transfer in chests.",
                getValue: () => Config.EnableConsoleChests,
                setValue: value => Config.EnableConsoleChests = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Console Shops",
                tooltip: () => "A button purchases items, LT/RT quantity selector, sell tab with A/Y, right stick scroll.",
                getValue: () => Config.EnableConsoleShops,
                setValue: value => Config.EnableConsoleShops = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Console Animal Menu",
                tooltip: () => "Marnie's animal sell/move dialog: highlights a button on open and lets A confirm a sale (so animals can be sold with the controller).",
                getValue: () => Config.EnableConsoleAnimalMenu,
                setValue: value => Config.EnableConsoleAnimalMenu = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Console Toolbar",
                tooltip: () => "12-slot fixed toolbar. LB/RB switches rows, LT/RT moves left/right within row.",
                getValue: () => Config.EnableConsoleToolbar,
                setValue: value => Config.EnableConsoleToolbar = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Pickup to Active Row",
                tooltip: () => "Send new inventory items to the active toolbar row when there's space. " +
                              "Forage, drops, gifts, and shop purchases never change your selected tool. " +
                              "Furniture (bed, chair, etc.) gets auto-selected after pickup so you can re-place it.",
                getValue: () => Config.EnablePickupToActiveRow,
                setValue: value => Config.EnablePickupToActiveRow = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Console Inventory",
                tooltip: () => "A picks up/places items, Y picks up one from stack, Y on fishing rod attaches/detaches bait and tackle.",
                getValue: () => Config.EnableConsoleInventory,
                setValue: value => Config.EnableConsoleInventory = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Console Shipping",
                tooltip: () => "A ships full stack, Y ships one item from the shipping bin.",
                getValue: () => Config.EnableConsoleShipping,
                setValue: value => Config.EnableConsoleShipping = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Enable Right-Stick Cursor",
                tooltip: () => "Right stick moves an on-screen cursor that aims your tools, matching Switch. " +
                              "Auto-hides after a few seconds of no input, reverting tools to the tile you're facing. " +
                              "Turn off to keep the right stick from moving the cursor (no drift).",
                getValue: () => Config.EnableRightStickCursor,
                setValue: value => Config.EnableRightStickCursor = value
            );

            // Standalone Features
            configMenu.AddSectionTitle(
                mod: this.ModManifest,
                text: () => "Standalone Features"
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Hold Start Opens Journal",
                tooltip: () => "Tap Start opens the inventory/menu (vanilla behaviour). " +
                              "Hold Start for ~half a second to open the Quest Log/Journal. " +
                              "Disable to restore vanilla Start (no journal shortcut).",
                getValue: () => Config.EnableJournalButton,
                setValue: value => Config.EnableJournalButton = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Start Skips Cutscenes",
                tooltip: () => "Press Start twice during a skippable cutscene to skip it.",
                getValue: () => Config.EnableCutsceneSkip,
                setValue: value => Config.EnableCutsceneSkip = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Carpenter Menu Fix",
                tooltip: () => "Prevents Robin's building menu from instantly closing when opened with A button.",
                getValue: () => Config.EnableCarpenterMenuFix,
                setValue: value => Config.EnableCarpenterMenuFix = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Furniture Debounce",
                tooltip: () => "Prevents Y button from rapidly toggling furniture between placed and picked up. Adds ~500ms cooldown between interactions.",
                getValue: () => Config.EnableFurnitureDebounce,
                setValue: value => Config.EnableFurnitureDebounce = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Console Geode Menu",
                tooltip: () => "Two-press A on Clint's geode menu: first A places the geode visibly on the anvil, second A starts the crack. B with a queued geode cancels the placement. Disable to restore vanilla one-press X behaviour.",
                getValue: () => Config.EnableConsoleGeodeMenu,
                setValue: value => Config.EnableConsoleGeodeMenu = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Console Furniture Placement",
                tooltip: () => "Replace the misleading multi-tile green map (which marks where the furniture's top-left corner can land) with a single ghost rectangle showing exactly where the furniture will be placed. Matches console behavior.",
                getValue: () => Config.EnableConsoleFurniturePlacement,
                setValue: value => Config.EnableConsoleFurniturePlacement = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Console Craftable Placement",
                tooltip: () => "Replace the cluttered multi-tile green map shown when holding a placeable craftable (machines, kegs, sprinklers, etc.) with a single ghost rectangle at the tile it will actually land on. Matches console behavior.",
                getValue: () => Config.EnableConsoleCraftablePlacement,
                setValue: value => Config.EnableConsoleCraftablePlacement = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Hold A to Craft",
                tooltip: () => "Hold the A button on the crafting/cooking menu to craft continuously, like buying/selling in shops. Stops automatically when you run out of ingredients or inventory space.",
                getValue: () => Config.EnableHoldToCraft,
                setValue: value => Config.EnableHoldToCraft = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Museum Donation (Controller)",
                tooltip: () => "Use the controller to donate at the museum: snap-select an item, move across the museum grid with the D-pad, and place with A. Disable to restore vanilla touch-only donation.",
                getValue: () => Config.EnableMuseumDonationController,
                setValue: value => Config.EnableMuseumDonationController = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Console Menus",
                tooltip: () => "Fix controller navigation on GameMenu tabs that lack it (Social, Animals, Crafting, Collections, Options, Mod Config).",
                getValue: () => Config.EnableGameMenuNavigation,
                setValue: value => Config.EnableGameMenuNavigation = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Charge Tools While Moving",
                tooltip: () => "Hold an upgraded (Copper+) Hoe or Watering Can while walking to charge its area effect (like console), instead of rapid single uses. Release fires the charged area; a quick tap is still one use. Basic tools, Pickaxe and Axe are unaffected.",
                getValue: () => Config.EnableMoveWhileCharging,
                setValue: value => Config.EnableMoveWhileCharging = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Console Slingshot Aim",
                tooltip: () => "Drive the slingshot from the physical tool button (like console): hold to draw and aim with the left stick, release to fire once, and move normally when not aiming. Fixes Android's tap-to-move hijack where stick motion fires it, holding auto-fires, and movement is blocked.",
                getValue: () => Config.EnableSlingshotAim,
                setValue: value => Config.EnableSlingshotAim = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Console Drop Blocker",
                tooltip: () => "Stop yourself from instantly re-grabbing an item you just dropped (like console). Tags your deliberate drops so the game's own ~1.2s pickup delay engages. Doesn't affect monster loot, harvest, or other drops.",
                getValue: () => Config.EnableConsoleDropBlocker,
                setValue: value => Config.EnableConsoleDropBlocker = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Console Dialogue Cursor",
                tooltip: () => "Show the selected option in question boxes (sleep Yes/No, NPC yes/no, festival choices) the console way: a red outline plus the finger cursor at its corner, instead of Android's yellow highlight. Controller only; touch keeps the yellow box.",
                getValue: () => Config.EnableConsoleDialogueCursor,
                setValue: value => Config.EnableConsoleDialogueCursor = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Free Cursor on Settings",
                tooltip: () => "Use the vanilla free-roaming cursor instead of snap navigation on the Options page and Mod Config page. Requires Console Menus to be enabled.",
                getValue: () => Config.FreeCursorOnSettings,
                setValue: value => Config.FreeCursorOnSettings = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Hide Touch Options (Controller)",
                tooltip: () => "Hide the touch-only options (virtual-joystick Controls, on-screen controls toggle, invisible-button width, pinch-zoom, Adjust Joypad Controls) from the in-game Options page when a controller is connected. They don't apply to a physical controller.",
                getValue: () => Config.HideTouchOptionsWithController,
                setValue: value => Config.HideTouchOptionsWithController = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Use Bumpers Instead of Triggers",
                tooltip: () => "For controllers where triggers aren't detected (e.g., Xbox via Bluetooth).\n" +
                              "Toolbar: D-Pad Up/Down switches rows, LB/RB moves within row.\n" +
                              "Shops: LB/RB adjusts purchase quantity.",
                getValue: () => Config.UseBumpersInsteadOfTriggers,
                setValue: value => Config.UseBumpersInsteadOfTriggers = value
            );

            configMenu.AddTextOption(
                mod: this.ModManifest,
                name: () => "Item Stowing",
                tooltip: () => "The game's Item Stowing option, which Android's settings page hides.\n" +
                              "When on, pressing the use-tool button while holding an item you can't place there puts it away; press again to take it back out.\n" +
                              "Gamepad only: works only while you play with a controller.",
                getValue: () => Config.ItemStowing,
                setValue: value => Config.ItemStowing = value,
                allowedValues: new[] { "Off", "GamepadOnly", "Both" },
                formatAllowedValue: value => value switch
                {
                    "GamepadOnly" => "Gamepad only",
                    "Both" => "On",
                    _ => "Off"
                }
            );

            // Debug
            configMenu.AddSectionTitle(
                mod: this.ModManifest,
                text: () => "Debug"
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Verbose Logging",
                tooltip: () => "Log detailed information for debugging.",
                getValue: () => Config.VerboseLogging,
                setValue: value => Config.VerboseLogging = value
            );
        }
    }

    /// <summary>Interface for Generic Mod Config Menu API.</summary>
    public interface IGenericModConfigMenuApi
    {
        void Register(IManifest mod, Action reset, Action save, bool titleScreenOnly = false);
        void AddSectionTitle(IManifest mod, Func<string> text, Func<string> tooltip = null);
        void AddParagraph(IManifest mod, Func<string> text);
        void AddBoolOption(IManifest mod, Func<bool> getValue, Action<bool> setValue, Func<string> name, Func<string> tooltip = null, string fieldId = null);
        void AddKeybind(IManifest mod, Func<SButton> getValue, Action<SButton> setValue, Func<string> name, Func<string> tooltip = null, string fieldId = null);
        void AddTextOption(IManifest mod, Func<string> getValue, Action<string> setValue, Func<string> name, Func<string> tooltip = null, string[] allowedValues = null, Func<string, string> formatAllowedValue = null, string fieldId = null);
    }
}
