using NotClip.Core;
using Xunit;

namespace NotClip.Tests;

public class ShowRequestTests
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(5);

    [Fact]
    public void A_second_copy_asking_reaches_the_watcher()
    {
        using var asked = new ManualResetEventSlim();
        using var watch = ShowRequest.Watch(asked.Set);
        Assert.NotNull(watch);

        ShowRequest.Send();

        Assert.True(asked.Wait(_wait));
    }
}
