using System.Reflection;
using System.Runtime.Versioning;
using Avalonia;
using NotClip.Platform;
using NotClip.UI;
using Xunit;

namespace NotClip.Tests;

/// <summary>
/// Pins the Hold-Ctrl gesture's handling of a Ctrl+V the paste hook swallowed, and the hover hand-over: both run in
/// low-level hooks, which ignore injected input, so they are driven here directly.
/// </summary>
public sealed class HookOrderTests
{
    private const uint VK_CONTROL = 0x11;
    private const uint VK_ESCAPE = 0x1B;
    private const BindingFlags PRIVATE = BindingFlags.NonPublic | BindingFlags.Instance;

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void Esc_AfterThePasteHookSwallowedV_ReachesThePicker()
    {
        var trigger = new WindowsScreenTextTrigger(() => true, () => true);
        var deactivated = false;
        trigger.Deactivated += (_, _) => deactivated = true;
        try
        {
            Key(trigger, VK_CONTROL);
            typeof(WindowsScreenTextTrigger).GetField("_active", PRIVATE)!.SetValue(trigger, true); // The hold timer fired.

            SwallowedKeys.Add(); // Ctrl+V: the paste hook (installed ahead of this one) took the V and opened the picker.

            Assert.False(Key(trigger, VK_ESCAPE)); // Esc goes on to the picker, not eaten by a gesture that's over.
            Assert.True(deactivated);
        }
        finally
        {
            trigger.Dispose();
        }
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void Esc_DuringTheGesture_IsStillTheGesturesToCancel()
    {
        var trigger = new WindowsScreenTextTrigger(() => true, () => true);
        try
        {
            Key(trigger, VK_CONTROL);
            typeof(WindowsScreenTextTrigger).GetField("_active", PRIVATE)!.SetValue(trigger, true);

            Assert.True(Key(trigger, VK_ESCAPE));
        }
        finally
        {
            trigger.Dispose();
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1920, 1080)]
    [InlineData(-1920, 300)] // A monitor left of the main one.
    [InlineData(500, -1080)] // A monitor above it.
    [InlineData(-2560, -1440)]
    public void HoverPoint_PackedForTheHookThread_ComesBackTheSame(int x, int y)
    {
        var point = new PixelPoint(x, y);
        Assert.Equal(point, ScreenTextOverlay.Unpack(ScreenTextOverlay.Pack(point)));
    }

    [SupportedOSPlatform("windows")]
    private static bool Key(WindowsScreenTextTrigger trigger, uint key) =>
        (bool)typeof(WindowsScreenTextTrigger).GetMethod("OnKey", PRIVATE)!.Invoke(trigger, [key, true])!;
}
