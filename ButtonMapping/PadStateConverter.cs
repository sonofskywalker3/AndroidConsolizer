using Microsoft.Xna.Framework.Input;

namespace AndroidConsolizer.ButtonMapping
{
    /// <summary>Between the game's controller state and the <see cref="PadButton"/> set the mapping
    /// rules work on. Sticks are never touched.</summary>
    internal static class PadStateConverter
    {
        /// <summary>A trigger pulled at least this far counts as pressed, as does one whose digital
        /// flag is set (some controllers have digital-only triggers whose analog value stays 0).</summary>
        private const float TriggerDownThreshold = 0.5f;
        private const float TriggerFull = 1f;
        private const float TriggerOff = 0f;

        private static readonly (PadButton Pad, Buttons Xna)[] Plain =
        {
            (PadButton.A, Buttons.A), (PadButton.B, Buttons.B), (PadButton.X, Buttons.X), (PadButton.Y, Buttons.Y),
            (PadButton.LeftShoulder, Buttons.LeftShoulder), (PadButton.RightShoulder, Buttons.RightShoulder),
            (PadButton.LeftStick, Buttons.LeftStick), (PadButton.RightStick, Buttons.RightStick),
            (PadButton.Start, Buttons.Start), (PadButton.Back, Buttons.Back),
            (PadButton.LeftTrigger, Buttons.LeftTrigger), (PadButton.RightTrigger, Buttons.RightTrigger),
        };

        /// <summary>The buttons physically held in <paramref name="state"/>.</summary>
        public static PadButton Read(GamePadState state)
        {
            PadButton held = PadButton.None;
            GamePadButtons b = state.Buttons;
            if (b.A == ButtonState.Pressed) held |= PadButton.A;
            if (b.B == ButtonState.Pressed) held |= PadButton.B;
            if (b.X == ButtonState.Pressed) held |= PadButton.X;
            if (b.Y == ButtonState.Pressed) held |= PadButton.Y;
            if (b.LeftShoulder == ButtonState.Pressed) held |= PadButton.LeftShoulder;
            if (b.RightShoulder == ButtonState.Pressed) held |= PadButton.RightShoulder;
            if (b.LeftStick == ButtonState.Pressed) held |= PadButton.LeftStick;
            if (b.RightStick == ButtonState.Pressed) held |= PadButton.RightStick;
            if (b.Start == ButtonState.Pressed) held |= PadButton.Start;
            if (b.Back == ButtonState.Pressed) held |= PadButton.Back;
            if (state.DPad.Up == ButtonState.Pressed) held |= PadButton.DPadUp;
            if (state.DPad.Down == ButtonState.Pressed) held |= PadButton.DPadDown;
            if (state.DPad.Left == ButtonState.Pressed) held |= PadButton.DPadLeft;
            if (state.DPad.Right == ButtonState.Pressed) held |= PadButton.DPadRight;
            if (state.Triggers.Left >= TriggerDownThreshold || state.IsButtonDown(Buttons.LeftTrigger)) held |= PadButton.LeftTrigger;
            if (state.Triggers.Right >= TriggerDownThreshold || state.IsButtonDown(Buttons.RightTrigger)) held |= PadButton.RightTrigger;
            return held;
        }

        /// <summary>The state the game should see: <paramref name="original"/> with its buttons, D-pad
        /// and triggers replaced by <paramref name="output"/>. A trigger that is held and still a
        /// trigger keeps its real pull; one another button now acts as is fully pulled; one mapped
        /// away reads zero.</summary>
        public static GamePadState Write(GamePadState original, PadButton physical, PadButton output)
        {
            Buttons flags = original.Buttons.BigButton == ButtonState.Pressed ? Buttons.BigButton : 0;
            foreach ((PadButton pad, Buttons xna) in Plain)
                if ((output & pad) != 0) flags |= xna;

            var dpad = new GamePadDPad(
                Pressed(output, PadButton.DPadUp), Pressed(output, PadButton.DPadDown),
                Pressed(output, PadButton.DPadLeft), Pressed(output, PadButton.DPadRight));
            var triggers = new GamePadTriggers(
                Trigger(original.Triggers.Left, physical, output, PadButton.LeftTrigger),
                Trigger(original.Triggers.Right, physical, output, PadButton.RightTrigger));

            return new GamePadState(original.ThumbSticks, triggers, new GamePadButtons(flags), dpad);
        }

        private static ButtonState Pressed(PadButton set, PadButton button)
            => (set & button) != 0 ? ButtonState.Pressed : ButtonState.Released;

        private static float Trigger(float real, PadButton physical, PadButton output, PadButton trigger)
        {
            bool held = (physical & trigger) != 0;
            bool wanted = (output & trigger) != 0;
            if (wanted) return held ? real : TriggerFull;
            return held ? TriggerOff : real;
        }
    }
}
