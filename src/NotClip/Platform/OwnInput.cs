namespace NotClip.Platform;

/// <summary>
/// Marks the key presses and mouse events NotClip sends itself (the app's Ctrl+C or Ctrl+V, a drag handed to the app),
/// so its own hooks pass over them. Input other programs send (an on-screen keyboard, Voice Access, a mouse's button
/// remapping) is input the person made, and still counts.
/// </summary>
internal static class OwnInput
{
    /// <summary>What NotClip puts in its input's extra information: "NCLP".</summary>
    public const nint MARKER = 0x4E434C50;

    public static bool IsOwn(nint extraInfo) => extraInfo == MARKER;
}
