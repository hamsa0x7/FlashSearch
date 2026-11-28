using FlashSearch.Core.Services;
using Xunit;

namespace FlashSearch.Tests;

public class SearchTextNormalizerTests
{
    [Theory]
    [InlineData("résumé", "RESUME")]
    [InlineData("Müller", "MULLER")]
    [InlineData("São Paulo", "SAO PAULO")]
    [InlineData("naïve", "NAIVE")]
    [InlineData("façade", "FACADE")]
    [InlineData("plain text", "PLAIN TEXT")]
    public void Normalize_ShouldFoldDiacriticsAndUppercase(string input, string expected)
    {
        // Act
        string actual = SearchTextNormalizer.Normalize(input);

        // Assert
        Assert.Equal(expected, actual);
    }
}
