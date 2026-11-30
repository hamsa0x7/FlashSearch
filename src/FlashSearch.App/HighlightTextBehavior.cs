using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using FlashSearch.Core.Services;

namespace FlashSearch.App;

/// <summary>
/// Attached behavior that highlights matched query terms inline inside a result's filename TextBlock.
/// </summary>
public static class HighlightTextBehavior
{
    private static readonly Brush HighlightForeground = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
    private static readonly Brush HighlightBackground = new SolidColorBrush(Color.FromArgb(0x28, 0x38, 0xBD, 0xF8));

    static HighlightTextBehavior()
    {
        HighlightForeground.Freeze();
        HighlightBackground.Freeze();
    }

    public static readonly DependencyProperty SourceTextProperty = DependencyProperty.RegisterAttached(
        "SourceText",
        typeof(string),
        typeof(HighlightTextBehavior),
        new PropertyMetadata(string.Empty, OnHighlightInputsChanged));

    public static readonly DependencyProperty HighlightQueryProperty = DependencyProperty.RegisterAttached(
        "HighlightQuery",
        typeof(string),
        typeof(HighlightTextBehavior),
        new PropertyMetadata(string.Empty, OnHighlightInputsChanged));

    public static string GetSourceText(DependencyObject obj) => (string)obj.GetValue(SourceTextProperty);
    public static void SetSourceText(DependencyObject obj, string value) => obj.SetValue(SourceTextProperty, value);

    public static string GetHighlightQuery(DependencyObject obj) => (string)obj.GetValue(HighlightQueryProperty);
    public static void SetHighlightQuery(DependencyObject obj, string value) => obj.SetValue(HighlightQueryProperty, value);

    private static void OnHighlightInputsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock textBlock) return;

        string text = GetSourceText(textBlock) ?? string.Empty;
        string rawQuery = GetHighlightQuery(textBlock) ?? string.Empty;

        if (text.Length == 0)
        {
            textBlock.Text = string.Empty;
            return;
        }

        var terms = ExtractHighlightTerms(rawQuery);
        if (terms.Length == 0)
        {
            if (textBlock.Inlines.Count > 0)
            {
                textBlock.Inlines.Clear();
            }
            textBlock.Text = text;
            return;
        }

        var intervals = new List<(int Start, int End)>();
        foreach (string term in terms)
        {
            int idx = 0;
            while (idx < text.Length)
            {
                int found = text.IndexOf(term, idx, StringComparison.OrdinalIgnoreCase);
                if (found < 0) break;
                intervals.Add((found, found + term.Length));
                idx = found + term.Length;
            }
        }

        if (intervals.Count == 0)
        {
            if (textBlock.Inlines.Count > 0)
            {
                textBlock.Inlines.Clear();
            }
            textBlock.Text = text;
            return;
        }

        textBlock.Inlines.Clear();

        intervals.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));

        int cursor = 0;
        int mergedStart = intervals[0].Start;
        int mergedEnd = intervals[0].End;
        for (int i = 1; i < intervals.Count; i++)
        {
            if (intervals[i].Start <= mergedEnd)
            {
                mergedEnd = Math.Max(mergedEnd, intervals[i].End);
            }
            else
            {
                AppendSegment(textBlock, text, ref cursor, mergedStart, mergedEnd);
                mergedStart = intervals[i].Start;
                mergedEnd = intervals[i].End;
            }
        }
        AppendSegment(textBlock, text, ref cursor, mergedStart, mergedEnd);

        if (cursor < text.Length)
        {
            textBlock.Inlines.Add(new Run(text[cursor..]));
        }
    }

    private static void AppendSegment(TextBlock textBlock, string text, ref int cursor, int start, int end)
    {
        if (start > cursor)
        {
            textBlock.Inlines.Add(new Run(text[cursor..start]));
        }
        textBlock.Inlines.Add(new Run(text[start..end])
        {
            Foreground = HighlightForeground,
            Background = HighlightBackground,
            FontWeight = FontWeights.Bold
        });
        cursor = end;
    }

    private static string[] ExtractHighlightTerms(string rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery)) return Array.Empty<string>();
        var parsed = QueryFilterParser.Parse(rawQuery);
        if (string.IsNullOrWhiteSpace(parsed.CleanQuery)) return Array.Empty<string>();
        return parsed.CleanQuery.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    }
}
