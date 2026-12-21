namespace AndroidConsolizer.ButtonMapping
{
    /// <summary>One mapping: a button, or two buttons held together, and what it acts as.</summary>
    /// <param name="First">The button held first in a combination; None for a single-button row.</param>
    /// <param name="Button">The button pressed (the second one in a combination).</param>
    /// <param name="ToButton">The button it acts as; None when the target is a key or nothing.</param>
    /// <param name="ToKey">The keyboard key it acts as ("M"); null when the target is a button or nothing.</param>
    public sealed record ButtonMapRow(PadButton First, PadButton Button, PadButton ToButton, string ToKey)
    {
        public bool IsCombination => First != PadButton.None;
    }
}
