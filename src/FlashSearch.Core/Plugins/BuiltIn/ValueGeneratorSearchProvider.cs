using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Plugins.BuiltIn;

/// <summary>
/// Instant inline value generator (UUID, SHA-256, MD5, Base64) ported from PowerToys Run ValueGenerator.
/// Activated by <c>uuid:</c>, <c>guid:</c>, <c>hash:</c>, or <c>b64:</c>.
/// </summary>
public sealed class ValueGeneratorSearchProvider : ISearchProviderPlugin
{
    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.search.value-generator",
        Name: "Value Generator",
        Version: "1.0.0",
        Description: "Generate UUIDs, SHA-256/MD5 hashes, and Base64 encodings via uuid:, hash:, or b64:.",
        Category: PluginCategory.SearchProvider);

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        SearchQuery query,
        CancellationToken cancellationToken = default)
    {
        string raw = query.RawQuery?.Trim() ?? string.Empty;
        if (raw.Length == 0)
        {
            return Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
        }

        if (raw.StartsWith("uuid:", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("guid:", StringComparison.OrdinalIgnoreCase))
        {
            string guid = Guid.NewGuid().ToString("D");
            return Task.FromResult<IReadOnlyList<SearchResultItem>>(
            [
                BuildResult(guid, "New UUID v4 (copy)", "UUID")
            ]);
        }

        if (raw.StartsWith("hash:", StringComparison.OrdinalIgnoreCase))
        {
            string input = raw[5..];
            byte[] bytes = Encoding.UTF8.GetBytes(input);
            string sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            string md5 = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
            return Task.FromResult<IReadOnlyList<SearchResultItem>>(
            [
                BuildResult(sha256, $"SHA-256 of \"{input}\"", "SHA256"),
                BuildResult(md5, $"MD5 of \"{input}\"", "MD5")
            ]);
        }

        if (raw.StartsWith("b64:", StringComparison.OrdinalIgnoreCase))
        {
            string input = raw[4..];
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(input));
            var items = new List<SearchResultItem>
            {
                BuildResult(encoded, $"Base64 encode \"{input}\"", "B64")
            };
            try
            {
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(input.Trim()));
                items.Add(BuildResult(decoded, $"Base64 decode", "TEXT"));
            }
            catch (FormatException) { }
            return Task.FromResult<IReadOnlyList<SearchResultItem>>(items);
        }

        return Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
    }

    private static SearchResultItem BuildResult(string value, string subtitle, string badge) => new()
    {
        Name = value,
        FullPath = $"calc:{value}",
        DirectoryPath = subtitle,
        Category = FileCategory.Other,
        BadgeText = badge,
        BadgeBrush = "#10B981"
    };
}
