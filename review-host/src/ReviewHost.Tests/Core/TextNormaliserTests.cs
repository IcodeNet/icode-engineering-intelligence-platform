using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>
/// The shared normaliser: <see cref="TextNormaliser.StripInvisibleCharacters"/> drops invisible and control characters (C1 included) and keeps tab and line breaks;
/// <see cref="TextNormaliser.StripUnsafeCharacters"/> puts a policy or scanner string on one line. Both use the character classes of <see cref="TextNormaliser"/>.
/// </summary>
public class TextNormaliserTests
{
    [Theory]
    [InlineData('\u0080')]
    [InlineData('\u0085')]
    [InlineData('\u008D')]
    [InlineData('\u009B')]
    [InlineData('\u009F')]
    public void StripInvisibleCharacters_DropsAC1ControlCharacter(char c)
    {
        Assert.Equal("ab", TextNormaliser.StripInvisibleCharacters($"a{c}b"));
    }

    [Fact]
    public void StripInvisibleCharacters_KeepsTheNeighboursOfTheC1Range()
    {
        const string text = "~ ¡é";

        Assert.Same(text, TextNormaliser.StripInvisibleCharacters(text));
    }

    [Fact]
    public void StripUnsafeCharacters_TurnsEveryControlCharacterIntoASpace()
    {
        Assert.Equal("a b c d e f g", TextNormaliser.StripUnsafeCharacters("a\tb\nc\rd\u001Be\u0085f\u009Fg"));
    }

    [Fact]
    public void StripUnsafeCharacters_DropsFormatCharactersAndSeparators_AndKeepsOtherText()
    {
        Assert.Equal("abcdef", TextNormaliser.StripUnsafeCharacters("a​b‮c﻿d e f"));
        Assert.Equal("café  x", TextNormaliser.StripUnsafeCharacters("café  x"));
    }

    [Fact]
    public void StripUnsafeCharacters_JudgesSurrogateHalvesOneByOne_SoASupplementaryCharacterIsKept()
    {
        // A tag character outside the Basic Multilingual Plane is kept here; callers that need it gone run StripInvisibleCharacters first.
        Assert.Equal("a\U000E0041b", TextNormaliser.StripUnsafeCharacters("a\U000E0041b"));
        Assert.Equal("ab", TextNormaliser.StripUnsafeCharacters(TextNormaliser.StripInvisibleCharacters("a\U000E0041b")));
    }

    [Fact]
    public void StripUnsafeCharacters_GivesAnEmptyStringForNullOrEmpty()
    {
        Assert.Equal("", TextNormaliser.StripUnsafeCharacters(null));
        Assert.Equal("", TextNormaliser.StripUnsafeCharacters(""));
    }

    [Theory]
    [InlineData('\u0000', true)]
    [InlineData('\u007F', true)]
    [InlineData('\u0085', true)]
    [InlineData('​', true)]
    [InlineData(' ', true)]
    [InlineData(' ', true)]
    [InlineData('a', false)]
    [InlineData(' ', false)]
    [InlineData(' ', false)]
    public void IsUnsafeForMessage_MatchesControlFormatAndSeparatorCharacters(char c, bool unsafeForMessage)
    {
        Assert.Equal(unsafeForMessage, TextNormaliser.IsUnsafeForMessage(c));
    }

    [Fact]
    public void PolicyMessages_UseTheSharedClasses()
    {
        Assert.Equal("a?b?c", PolicyLoader.SanitiseForMessage("a\u0085b​c"));
    }

    [Fact]
    public void Hide_MasksALongMixedRunSplitByAC1ControlCharacter()
    {
        // Built at run time: a 40-character run of letters and digits with NEL after every fourth character.
        var run = string.Concat(Enumerable.Range(0, 40).Select(i => i % 2 == 0 ? 'q' : '7'));
        var split = string.Join('\u0085', run.Chunk(4).Select(chunk => new string(chunk)));

        var hidden = PolicySecretMasker.Hide($"token {split} end");

        Assert.Equal($"token {PolicySecretMasker.Mask} end", hidden);
    }
}
