using System.Text;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;
using FlashSearch.Core.Services;

namespace FlashSearch.Core.Plugins.BuiltIn;

/// <summary>
/// Local AI Intelligence plugin that performs TF-IDF / BM25 extractive summarization
/// over text, markdown, log, and code documents without external model dependencies.
/// </summary>
public sealed class DocumentSummaryPlugin : IAiIntelligencePlugin
{
    private const int MaxBytesToRead = 128 * 1024;

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".log", ".json", ".csv", ".xml", ".yaml", ".yml", ".cs", ".py", ".ts", ".js", ".rs", ".go"
    };

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "that", "this", "with", "from", "are", "was", "were", "have", "has",
        "not", "but", "you", "all", "can", "had", "her", "one", "our", "out", "use", "var", "let",
        "const", "void", "public", "private", "internal", "return", "using", "import", "true", "false"
    };

    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.ai.summarizer",
        Name: "Document Quick Summarizer",
        Version: "1.1.0",
        Description: "Extracts top-ranked key sentences from text, markdown, and code files using local TF-IDF scoring.",
        Category: PluginCategory.AiIntelligence);

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        SearchQuery query,
        IReadOnlyList<string> candidateFilePaths,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());

    public async Task<string?> SummarizeAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) ||
            !File.Exists(filePath) ||
            !TextExtensions.Contains(Path.GetExtension(filePath)))
        {
            return null;
        }

        try
        {
            var (bytes, _) = await FileActionUtilities.ReadPreviewBytesAsync(filePath, MaxBytesToRead).ConfigureAwait(false);
            if (bytes.Length == 0)
            {
                return null;
            }

            string text = Encoding.UTF8.GetString(bytes);
            var rawLines = text
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => line.Length >= 8 &&
                               !line.StartsWith("//", StringComparison.Ordinal) &&
                               !line.StartsWith("/*", StringComparison.Ordinal) &&
                               !line.StartsWith("* ", StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .Take(400)
                .ToArray();

            if (rawLines.Length == 0)
            {
                return null;
            }

            if (rawLines.Length <= 3)
            {
                return string.Join(Environment.NewLine, rawLines.Select(FormatBullet));
            }

            // Compute document-level term frequencies & line-level TF-IDF scores
            var lineTokens = new List<string[]>(rawLines.Length);
            var docFreq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (string line in rawLines)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string[] tokens = Tokenize(line);
                lineTokens.Add(tokens);

                var uniqueInLine = new HashSet<string>(tokens, StringComparer.OrdinalIgnoreCase);
                foreach (string tok in uniqueInLine)
                {
                    docFreq.TryGetValue(tok, out int df);
                    docFreq[tok] = df + 1;
                }
            }

            int totalLines = rawLines.Length;
            var scored = new (int Index, double Score)[totalLines];
            for (int i = 0; i < totalLines; i++)
            {
                string[] tokens = lineTokens[i];
                if (tokens.Length == 0)
                {
                    scored[i] = (i, 0);
                    continue;
                }

                double score = 0;
                foreach (string tok in tokens)
                {
                    if (docFreq.TryGetValue(tok, out int df))
                    {
                        double idf = Math.Log((totalLines + 1.0) / (df + 0.5));
                        score += idf;
                    }
                }

                // Normalize by length with slight preference for early headings/summary lines
                double lengthNorm = Math.Sqrt(tokens.Length);
                double positionBoost = i < 5 ? 1.2 : 1.0;
                double headingBoost = rawLines[i].StartsWith('#') ? 1.15 : 1.0;
                scored[i] = (i, (score / Math.Max(1.0, lengthNorm)) * positionBoost * headingBoost);
            }

            var topIndices = scored
                .OrderByDescending(x => x.Score)
                .Take(3)
                .Select(x => x.Index)
                .OrderBy(idx => idx)
                .ToArray();

            return string.Join(Environment.NewLine, topIndices.Select(idx => FormatBullet(rawLines[idx])));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string[] Tokenize(string line)
    {
        var list = new List<string>();
        int start = -1;
        for (int i = 0; i <= line.Length; i++)
        {
            bool isWord = i < line.Length && char.IsLetterOrDigit(line[i]);
            if (isWord && start < 0)
            {
                start = i;
            }
            else if (!isWord && start >= 0)
            {
                if (i - start >= 3)
                {
                    string tok = line[start..i];
                    if (!StopWords.Contains(tok))
                    {
                        list.Add(tok);
                    }
                }
                start = -1;
            }
        }
        return list.ToArray();
    }

    private static string FormatBullet(string line) =>
        $"• {(line.Length > 110 ? line[..110] + "…" : line)}";
}
