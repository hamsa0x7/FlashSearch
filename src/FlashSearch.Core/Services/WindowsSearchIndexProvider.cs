using System;
using System.Collections.Generic;
using System.Data.OleDb;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FlashSearch.Core.Services;

/// <summary>
/// Queries the Windows Search catalog for matches in the configured roots.
/// Filtering, result column selection, rank ordering, and file URL decoding are adapted
/// from Flow Launcher’s Explorer plugin WindowsIndex provider (MIT; see THIRD-PARTY-NOTICES.md).
/// </summary>
internal sealed class WindowsSearchIndexProvider
{
    private const string ConnectionString = "Provider=Search.CollatorDSO.1;Extended Properties='Application=Windows';";
    private const string CatalogName = "SystemIndex";
    private const string SelectColumns = "System.FileName, System.ItemUrl, System.ItemType";
    private const string OrderByRank = "System.Search.Rank DESC";

    private static readonly Regex SpecialCharacterMatcher = new(
        @"[^\p{L}\p{M}\p{N}_ .-]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex MultiWhitespaceMatcher = new(
        @"\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public async Task<IReadOnlyList<WindowsSearchResult>> SearchAsync(
        string rawQuery,
        IReadOnlyCollection<string> roots,
        int maxResults,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rawQuery) || roots.Count == 0 || maxResults <= 0)
        {
            return Array.Empty<WindowsSearchResult>();
        }

        cancellationToken.ThrowIfCancellationRequested();
        var query = BuildQuery(rawQuery, roots, maxResults);
        var results = new List<WindowsSearchResult>(Math.Min(maxResults, 256));

        await using var connection = new OleDbConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new OleDbCommand(query, connection);

        OleDbDataReader? reader;
        try
        {
            reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false) as OleDbDataReader;
        }
        catch (OleDbException exception)
        {
            throw new WindowsSearchUnavailableException("Windows Search could not execute the query.", exception);
        }

        if (reader is null)
        {
            throw new WindowsSearchUnavailableException("Windows Search returned an unsupported result reader.");
        }

        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reader.GetValue(0) is DBNull ||
                    reader.GetValue(1) is not string rawItemUrl ||
                    string.Equals(rawItemUrl, "file:", StringComparison.OrdinalIgnoreCase) ||
                    reader.GetValue(2) is not string itemType)
                {
                    continue;
                }

                // Windows Search returns file URLs; encoding '#' first preserves literal path characters.
                var encodedItemUrl = rawItemUrl.Replace("#", "%23", StringComparison.Ordinal);
                if (!Uri.TryCreate(encodedItemUrl, UriKind.Absolute, out var itemUri) || !itemUri.IsFile)
                {
                    continue;
                }

                results.Add(new WindowsSearchResult(
                    itemUri.LocalPath,
                    string.Equals(itemType, "Directory", StringComparison.Ordinal)));
            }
        }

        return results;
    }

    private static string BuildQuery(string rawQuery, IReadOnlyCollection<string> roots, int maxResults)
    {
        var searchText = MultiWhitespaceMatcher.Replace(SpecialCharacterMatcher.Replace(rawQuery, " "), " ").Trim();
        if (searchText.Length == 0)
        {
            return string.Empty;
        }

        var terms = searchText.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var nameConditions = terms.Select(term => $"CONTAINS(System.FileName, '\"{EscapeSqlLiteral(term)}*\"')");
        var scopes = roots.Select(root => $"scope='file:{EscapeSqlLiteral(root)}'");

        return $"SELECT TOP {maxResults} {SelectColumns} FROM {CatalogName} " +
               $"WHERE ({string.Join(" AND ", nameConditions)}) AND ({string.Join(" OR ", scopes)}) " +
               $"ORDER BY {OrderByRank}";
    }

    private static string EscapeSqlLiteral(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    internal sealed record WindowsSearchResult(string FullPath, bool IsDirectory);
}

internal sealed class WindowsSearchUnavailableException : Exception
{
    public WindowsSearchUnavailableException(string message) : base(message) { }
    public WindowsSearchUnavailableException(string message, Exception innerException) : base(message, innerException) { }
}
