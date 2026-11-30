using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace FlashSearch.Core.Services;

/// <summary>
/// Thread-safe, cached .gitignore rule evaluator for ripgrep-style ignore-aware content scanning.
/// Supports glob wildcards (*, **, ?), directory-only rules (dir/), rooted rules (/path),
/// comments (#), and negation (!pattern).
/// </summary>
public sealed class GitIgnoreMatcher
{
    private sealed record Rule(bool Negated, bool DirectoryOnly, bool Rooted, Regex Pattern);

    private readonly ConcurrentDictionary<string, IReadOnlyList<Rule>> _dirRulesCache =
        new(StringComparer.OrdinalIgnoreCase);

    public bool IsIgnored(string fullPath, bool isDirectory = false)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        string? dir = isDirectory ? fullPath : Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(dir))
        {
            return false;
        }

        // Collect ancestor directories from root down to parent so deeper .gitignore rules override parents.
        var chain = new List<string>(8);
        string? cur = dir;
        while (!string.IsNullOrEmpty(cur))
        {
            chain.Add(cur);
            string? parent = Path.GetDirectoryName(cur);
            if (string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            cur = parent;
        }

        bool ignored = false;
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            string baseDir = chain[i];
            var rules = GetRulesForDirectory(baseDir);
            if (rules.Count == 0) continue;

            string rel = Path.GetRelativePath(baseDir, fullPath).Replace('\\', '/');
            if (rel == "." || rel.StartsWith("..", StringComparison.Ordinal)) continue;

            string fileName = Path.GetFileName(fullPath);
            foreach (var rule in rules)
            {
                try
                {
                    if (rule.DirectoryOnly && !isDirectory)
                    {
                        // Also match if any parent directory segment matches
                        if (!MatchesAnyParentSegment(rel, rule.Pattern))
                        {
                            continue;
                        }
                        ignored = !rule.Negated;
                        continue;
                    }

                    string target = rule.Rooted || rel.Contains('/') && rule.Pattern.ToString().Contains('/')
                        ? rel
                        : fileName;

                    if (rule.Pattern.IsMatch(target))
                    {
                        ignored = !rule.Negated;
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    // Guard against pathological glob backtracking; treat timed-out rule as non-matching.
                }
            }
        }

        return ignored;
    }

    private static bool MatchesAnyParentSegment(string relPath, Regex pattern)
    {
        int slash = relPath.IndexOf('/');
        while (slash > 0)
        {
            string prefix = relPath[..slash];
            string segment = Path.GetFileName(prefix);
            if (pattern.IsMatch(prefix) || pattern.IsMatch(segment))
            {
                return true;
            }
            slash = relPath.IndexOf('/', slash + 1);
        }
        return false;
    }

    private static readonly string[] IgnoreFileNames = [".gitignore", ".ignore", ".rgignore"];

    private IReadOnlyList<Rule> GetRulesForDirectory(string directory)
    {
        return _dirRulesCache.GetOrAdd(directory, static dir =>
        {
            var rules = new List<Rule>();
            foreach (string ignoreFile in IgnoreFileNames)
            {
                string ignorePath = Path.Combine(dir, ignoreFile);
                if (!File.Exists(ignorePath))
                {
                    continue;
                }

                try
                {
                    var lines = File.ReadAllLines(ignorePath);
                    foreach (string rawLine in lines)
                    {
                        string line = rawLine.Trim();
                        if (line.Length == 0 || line[0] == '#') continue;

                        bool negated = false;
                        if (line[0] == '!')
                        {
                            negated = true;
                            line = line[1..].TrimStart();
                            if (line.Length == 0) continue;
                        }

                        bool dirOnly = line.EndsWith('/');
                        if (dirOnly)
                        {
                            line = line.TrimEnd('/');
                            if (line.Length == 0) continue;
                        }

                        bool rooted = line.StartsWith('/');
                        if (rooted)
                        {
                            line = line.TrimStart('/');
                        }

                        Regex regex = GlobToRegex(line, rooted);
                        rules.Add(new Rule(negated, dirOnly, rooted, regex));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Skip unreadable ignore file
                }
            }
            return rules;
        });
    }

    private static Regex GlobToRegex(string glob, bool rooted)
    {
        var sb = new System.Text.StringBuilder(glob.Length * 2 + 8);
        sb.Append(rooted ? "^" : "(?:^|/)");
        for (int i = 0; i < glob.Length; i++)
        {
            char c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    sb.Append(".*");
                    i++;
                    if (i + 1 < glob.Length && glob[i + 1] == '/') i++;
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }
        sb.Append('$');
        return new Regex(
            sb.ToString(),
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(150));
    }
}
