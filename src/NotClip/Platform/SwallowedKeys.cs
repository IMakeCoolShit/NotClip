namespace NotClip.Platform;

/// <summary>
/// Counts the key presses NotClip's own keyboard hook swallows (the V of a Ctrl+V it takes over). Another hook never
/// sees those presses, so it asks here: without this, holding Ctrl+V would look like Ctrl held on its own.
/// </summary>
internal static class SwallowedKeys
{
    private static int _count;

    public static int Count => Volatile.Read(ref _count);

    public static void Add() => Interlocked.Increment(ref _count);
}
