namespace NotClip.Platform;

/// <summary>Used where global key interception is unavailable; only Normal mode works.</summary>
internal sealed class NullPasteInterceptor : IPasteInterceptor
{
    public event EventHandler<PasteKeyEventArgs>? PastePressed { add { } remove { } }

    public event EventHandler? PasteReleased { add { } remove { } }

    public bool IsSupported => false;

    public bool InterceptEnabled { get; set; }

    public void Start()
    {
    }

    public nint LastAppWindow => 0;

    public Task<bool> SendPasteAsync(nint targetWindow) => Task.FromResult(false);

    public void ForceForeground(nint windowHandle)
    {
    }

    public void Dispose()
    {
    }
}
