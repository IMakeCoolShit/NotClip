using NotClip.UI;
using Xunit;

namespace NotClip.Tests;

/// <summary>Pins which file paths count as network paths, whose checks would block the UI on a dead share.</summary>
public sealed class FileCategoriesTests
{
    [Theory]
    [InlineData(@"\\server\share\file.txt")]
    [InlineData(@"\\?\UNC\server\share\file.txt")]
    [InlineData("//server/share/file.txt")]
    public void IsRemote_SharePaths_AreRemote(string path)
    {
        Assert.True(FileCategories.IsRemote(path));
    }

    [Theory]
    [InlineData(@"\\?\C:\Users\file.txt")]
    [InlineData(@"\\.\C:\Users\file.txt")]
    [InlineData("/home/user/file.txt")]
    public void IsRemote_LocalPaths_AreLocal(string path)
    {
        Assert.False(FileCategories.IsRemote(path));
    }
}
