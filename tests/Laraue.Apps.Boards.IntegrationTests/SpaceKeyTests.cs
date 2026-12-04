using Laraue.Apps.Boards.Services;
using Xunit;

namespace Laraue.Apps.Boards.IntegrationTests;

public class SpaceKeyTests
{
    [Theory]
    [InlineData("Acme Studio", "ACM")]
    [InlineData("Ромашка", "ROM")]
    [InlineData("Жук", "ZHU")]
    [InlineData("Йога", "YOG")]
    [InlineData("École", "ECO")]
    [InlineData("3D Studio", "DST")]
    [InlineData("AI", "AIX")]
    [InlineData("Я", "YAX")]
    [InlineData("123 !!!", "DEF")]
    [InlineData("  ", "DEF")]
    [InlineData(null, "DEF")]
    public void FromName_ShouldMakeLatinKey_FromAnyName(string? name, string expected)
    {
        var key = SpaceKey.FromName(name);

        Assert.Equal(expected, key);
        Assert.True(SpaceKey.IsValid(key));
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
