namespace NotClip.Core;

internal enum ClipboardMode
{
    /// <summary>Ctrl+V behaves exactly like the OS default (holding it repeats the paste).</summary>
    Normal = 0,

    /// <summary>Copied items are pasted in the order they were copied, each one leaving after it is pasted.</summary>
    Queue = 1,
}
