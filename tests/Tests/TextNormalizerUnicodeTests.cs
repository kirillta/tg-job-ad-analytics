using TgJobAdAnalytics.Services.Messages;

namespace Tests;

public class TextNormalizerUnicodeTests
{
    [Theory]
    [InlineData("Senior\uFFFE Developer", "Senior Developer")]
    [InlineData("Senior \uD83D\uDE80 Developer", "Senior Developer")]
    [InlineData("\u0344", "")]
    [InlineData("Cafe\u0301", "Caf\u00E9")]
    [InlineData("x\u0344", "\u1E8D")]
    public void HandlesUnicodeSafely(string input, string expected)
    {
        Assert.Equal(expected, TextNormalizer.NormalizeTextEntry(input));
    }


    [Theory]
    [InlineData(0xD800)]
    [InlineData(0xDC00)]
    [InlineData(0xFFFE)]
    public void RepairsRejectedCharacters(int codePoint)
    {
        var invalid = new string((char)codePoint, 1);
        Assert.Equal("Senior Developer", TextNormalizer.NormalizeTextEntry($"Senior{invalid} Developer"));
        Assert.Equal("Developer", TextNormalizer.NormalizeTextEntry($"De{invalid}veloper"));
        Assert.Equal("", TextNormalizer.NormalizeTextEntry(invalid));
        Assert.Equal("Senior Developer", TextNormalizer.NormalizeTextEntry($"Senior{invalid}{invalid} Developer"));
    }
}
