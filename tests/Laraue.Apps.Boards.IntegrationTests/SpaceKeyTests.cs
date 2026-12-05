using Laraue.Apps.Boards.Services;
using Xunit;

namespace Laraue.Apps.Boards.IntegrationTests;

public class SpaceKeyTests
{
    [Theory]
    [InlineData("Acme Studio", "ACM")]
    [InlineData("3D Studio", "DST")]
    [InlineData("a-b c", "ABC")]
    [InlineData("École", "COL")]
    public void Suggest_ShouldTakeFirstThreeLatinLetters(string name, string expected)
    {
        var key = SpaceKey.Suggest(name);

        Assert.Equal(expected, key);
        Assert.True(SpaceKey.IsValid(key));
    }

    [Theory]
    [InlineData("Ромашка")]
    [InlineData("AI")]
    [InlineData("123 !!!")]
    [InlineData("  ")]
    [InlineData(null)]
    public void Suggest_ShouldSuggestNothing_WhenNameHasFewerThanThreeLatinLetters(string? name)
    {
        Assert.Null(SpaceKey.Suggest(name));
    }

    [Theory]
    [InlineData("ABC", true)]
    [InlineData("abc", true)]
    [InlineData("AB", false)]
    [InlineData("ABCD", false)]
    [InlineData("AB1", false)]
    [InlineData("АБВ", false)]
    [InlineData("ÉCO", false)]
    [InlineData(null, false)]
    public void IsValid_ShouldAcceptOnlyThreeLatinLetters(string? key, bool expected)
    {
        Assert.Equal(expected, SpaceKey.IsValid(key));
    }
}
