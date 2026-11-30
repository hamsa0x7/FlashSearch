using System;
using System.Globalization;
using System.Text;

namespace FlashSearch.Core.Services;

public static class SearchTextNormalizer
{
    public static string Normalize(string value)
    {
        string decomposed;
        try
        {
            decomposed = value.Normalize(NormalizationForm.FormD);
        }
        catch (ArgumentException)
        {
            return value.ToUpperInvariant();
        }

        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            var category = char.GetUnicodeCategory(character);
            if (category is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark))
            {
                builder.Append(char.ToUpperInvariant(character));
            }
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }
}
