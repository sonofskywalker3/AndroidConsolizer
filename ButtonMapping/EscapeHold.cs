namespace AndroidConsolizer.ButtonMapping
{
    /// <summary>The way out of a bad mapping: Start and Back held together, read from the physical
    /// buttons before any mapping, for five seconds.</summary>
    public sealed class EscapeHold
    {
        /// <summary>Five seconds at the game's 60 ticks a second.</summary>
        public const int HoldTicks = 300;

        private const PadButton Both = PadButton.Start | PadButton.Back;
        private int _held;

        /// <summary>Call once per tick. True exactly once, on the tick both have been held for
        /// <see cref="HoldTicks"/> in a row; they must be released before it can fire again.</summary>
        public bool Update(PadButton physical)
        {
            if ((physical & Both) != Both)
            {
                _held = 0;
                return false;
            }
            if (_held > HoldTicks) return false;
            _held++;
            return _held == HoldTicks;
        }
    }
}
