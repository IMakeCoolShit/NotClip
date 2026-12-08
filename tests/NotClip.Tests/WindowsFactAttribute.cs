using Xunit;

namespace NotClip.Tests;

/// <summary>A test of Windows-only code (input hooks, user32): skipped elsewhere, so the suite runs on Linux too.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows only.";
        }
    }
}
