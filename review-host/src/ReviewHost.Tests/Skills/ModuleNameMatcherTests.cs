using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

public class ModuleNameMatcherTests
{
    [Theory]
    [InlineData("import { x } from './acme-orders-web';", true)]
    [InlineData("import { x } from './ACME-Orders-WEB';", true)]
    [InlineData("import { x } from './acme-orders';", false)]
    [InlineData("", false)]
    public void FindsANameAnywhereInTheTextIgnoringCase(string text, bool expected)
    {
        var matcher = new ModuleNameMatcher(new[] { "acme-orders-web", "Checkout" });

        Assert.Equal(expected, matcher.ContainsAny(text));
    }

    [Theory]
    [InlineData("abce", true)]
    [InlineData("xxabcdxx", true)]
    [InlineData("abc", false)]
    [InlineData("abd", false)]
    [InlineData("zbc", false)]
    public void FollowsFailureLinksWhenAPrefixOfOneNameIsCut(string text, bool expected)
    {
        // After "abc" the text goes on with "e". The path "abc" leads only to "abcd", but the name "bce" starts at the "b",
        // so the automaton must fall back from "abc" to "bc" to find it.
        var matcher = new ModuleNameMatcher(new[] { "abcd", "bce" });

        Assert.Equal(expected, matcher.ContainsAny(text));
    }

    [Fact]
    public void ANameThatEndsInsideALongerNameIsFound()
    {
        var matcher = new ModuleNameMatcher(new[] { "abcde", "cd" });

        Assert.True(matcher.ContainsAny("abcd"));
        Assert.False(matcher.ContainsAny("abc"));
    }

    [Fact]
    public void EmptyNamesAreIgnoredAndNoNamesMatchNothing()
    {
        Assert.False(new ModuleNameMatcher(new[] { "" }).ContainsAny("anything"));
        Assert.False(new ModuleNameMatcher(Array.Empty<string>()).ContainsAny("anything"));
    }
}
