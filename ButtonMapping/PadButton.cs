using System;

namespace AndroidConsolizer.ButtonMapping
{
    /// <summary>The controller buttons a mapping row can name. No game types, so the rules can be
    /// tested without the game.</summary>
    [Flags]
    public enum PadButton
    {
        None = 0,
        A = 1,
        B = 2,
        X = 4,
        Y = 8,
        LeftShoulder = 16,
        RightShoulder = 32,
        LeftTrigger = 64,
        RightTrigger = 128,
        LeftStick = 256,
        RightStick = 512,
        Start = 1024,
        Back = 2048,
        DPadUp = 4096,
        DPadDown = 8192,
        DPadLeft = 16384,
        DPadRight = 32768
    }
}
