using System.Diagnostics;
using Avalonia.Threading;

namespace NotClip.UI;

/// <summary>Tiny frame-timer tween for things Avalonia transitions can't animate (window position, staggered entries).</summary>
internal static class Tween
{
    private const int FRAME_MS = 15;

    /// <summary>
    /// Calls <paramref name="step"/> with eased progress 0→1 over <paramref name="duration"/>, after an optional delay.
    /// The starting state is applied immediately. Returns an action that cancels the tween.
    /// </summary>
    public static Action Run(
        TimeSpan duration,
        Func<double, double> ease,
        Action<double> step,
        Action? completed = null,
        TimeSpan delay = default)
    {
        var clock = Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(FRAME_MS) };
        timer.Tick += (_, _) =>
        {
            var elapsed = clock.Elapsed - delay;
            if (elapsed < TimeSpan.Zero)
            {
                return;
            }

            var progress = Math.Min(1, elapsed / duration);
            step(ease(progress));
            if (progress >= 1)
            {
                timer.Stop();
                completed?.Invoke();
            }
        };

        step(ease(0));
        timer.Start();
        return timer.Stop;
    }

    public static double Lerp(double from, double to, double t) => from + (to - from) * t;

    public static double EaseOutCubic(double t) => 1 - Math.Pow(1 - t, 3);

    public static double EaseOutQuint(double t) => 1 - Math.Pow(1 - t, 5);

    public static double EaseInCubic(double t) => t * t * t;
}
