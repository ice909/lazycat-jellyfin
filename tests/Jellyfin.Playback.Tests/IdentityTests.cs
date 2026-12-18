using Jellyfin.Playback;
using Xunit;

namespace Jellyfin.Playback.Tests;

public class IdentityTests
{
    [Theory]
    [InlineData("alice", true)]
    [InlineData("ice", true)]
    [InlineData("用户123", true)]
    [InlineData("../bob", false)]
    [InlineData("..", false)]
    [InlineData("", false)]
    public void IdentityCanBeUsedAsOnePathSegment(string user, bool expected)
        => Assert.Equal(expected, LazyCatIdentity.IsValidUser(user));
}
