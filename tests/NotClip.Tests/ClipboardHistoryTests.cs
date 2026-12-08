using System.Text;
using NotClip.Core;
using Xunit;

namespace NotClip.Tests;

/// <summary>Pins the paste queue's order when a paste fails, and the DIB guard on short clipboard data.</summary>
public sealed class ClipboardHistoryTests
{
    [Fact]
    public void RequeueFront_FailedPaste_IsNextAgain()
    {
        var history = new ClipboardHistory();
        history.Record(Text("username"), enqueue: true);
        history.Record(Text("password"), enqueue: true);

        var taken = history.DequeueNext();
        Assert.NotNull(taken);
        history.RequeueFront(taken);

        Assert.Equal(2, history.QueueCount);
        Assert.Equal("username", history.DequeueNext()?.Snapshot.Text);
        Assert.Equal("password", history.DequeueNext()?.Snapshot.Text);
    }

    [Fact]
    public void RemoveExpired_CopiedAgainSince_IsNotReportedExpired()
    {
        var history = new ClipboardHistory();
        history.Record(Text("token"), enqueue: true);
        Thread.Sleep(20);
        var cutoff = DateTimeOffset.UtcNow;
        Thread.Sleep(20);
        history.Record(Text("token"), enqueue: true);

        var expired = history.RemoveExpired(cutoff);

        Assert.Empty(expired);
        Assert.Equal(1, history.QueueCount);
    }

    [Fact]
    public void RemoveExpired_GoneEverywhere_IsReported()
    {
        var history = new ClipboardHistory();
        history.Record(Text("token"), enqueue: true);

        var expired = history.RemoveExpired(DateTimeOffset.UtcNow.AddMinutes(1));

        Assert.Single(expired);
        Assert.Equal(0, history.QueueCount);
    }

    [Fact]
    public void RemovalGeneration_MovesOnlyWhenTheUserRemoves()
    {
        var history = new ClipboardHistory();
        var before = history.RemovalGeneration;
        history.Record(Text("a"), enqueue: true);
        Assert.Equal(before, history.RemovalGeneration);

        history.Remove(Text("a").Signature);
        Assert.NotEqual(before, history.RemovalGeneration);
    }

    [Fact]
    public void DibToBmpFile_TooShortForAHeader_IsReturnedUnchanged()
    {
        byte[] shortDib = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];

        Assert.Same(shortDib, ClipboardSnapshot.DibToBmpFile(shortDib));
    }

    [Fact]
    public void IsOlderThan_ClockSetBack_StillExpiresByTheSteadyClock()
    {
        var entry = new HistoryEntry(Text("secret"), DateTimeOffset.UtcNow);
        var keepFor = TimeSpan.FromHours(1);

        // Two hours have really passed, but the wall clock was set back to the moment of the copy.
        var now = entry.CopiedAt;
        var nowTick = entry.CopiedTick + (long)TimeSpan.FromHours(2).TotalMilliseconds;

        Assert.True(entry.IsOlderThan(now - keepFor, now, nowTick));
        Assert.False(entry.IsOlderThan(now - keepFor, now, entry.CopiedTick));
    }

    [Fact]
    public void IsOlderThan_AfterSleep_ExpiresByTheWallClock()
    {
        // Linux's steady clock stops while the machine sleeps: two hours asleep move only the wall clock.
        var entry = new HistoryEntry(Text("secret"), DateTimeOffset.UtcNow);
        var now = entry.CopiedAt.AddHours(2);

        Assert.True(entry.IsOlderThan(now - TimeSpan.FromHours(1), now, entry.CopiedTick + 1));
    }

    private static ClipboardSnapshot Text(string text)
    {
        var snapshot = ClipboardSnapshot.Create([new RawClipboardFormat(13, "CF_UNICODETEXT", Encoding.Unicode.GetBytes(text + "\0"))], text, [], null, false, false);
        Assert.NotNull(snapshot);
        return snapshot;
    }
}
