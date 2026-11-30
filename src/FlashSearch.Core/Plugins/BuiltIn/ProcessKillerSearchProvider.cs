using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Plugins.BuiltIn;

/// <summary>
/// Running process search and termination provider ported from FlowLauncher.Plugin.ProcessKiller / omni-search.
/// Activated by <c>kill:</c>.
/// </summary>
public sealed class ProcessKillerSearchProvider : ISearchProviderPlugin
{
    public const string ProcessUriPrefix = "process://";

    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.search.process-killer",
        Name: "Process Killer",
        Version: "1.0.0",
        Description: "Search running processes and terminate them via kill:.",
        Category: PluginCategory.SearchProvider);

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        SearchQuery query,
        CancellationToken cancellationToken = default)
    {
        string raw = query.RawQuery?.TrimStart() ?? string.Empty;
        if (!raw.StartsWith("kill:", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
        }

        string filter = raw[5..].Trim();
        return Task.Run<IReadOnlyList<SearchResultItem>>(() =>
        {
            int selfPid = Environment.ProcessId;
            var results = new List<SearchResultItem>();
            foreach (var proc in Process.GetProcesses())
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (proc.Id == selfPid || proc.Id <= 4) continue;
                    string name = proc.ProcessName;
                    if (!string.IsNullOrEmpty(filter) &&
                        !name.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                        !proc.Id.ToString().Contains(filter, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    long workingSet = 0;
                    try { workingSet = proc.WorkingSet64; } catch { }

                    results.Add(new SearchResultItem
                    {
                        Name = $"{name} (PID {proc.Id})",
                        FullPath = $"{ProcessUriPrefix}{proc.Id}",
                        DirectoryPath = $"Memory: {SearchResultItem.FormatFileSize(workingSet)}",
                        SizeBytes = workingSet,
                        Category = FileCategory.Other,
                        BadgeText = "PROC",
                        BadgeBrush = "#EF4444"
                    });
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }

                if (results.Count >= 24) break;
            }

            results.Sort(static (a, b) => b.SizeBytes.CompareTo(a.SizeBytes));
            return results;
        }, cancellationToken);
    }

    public static bool TryKillProcessUri(string fullPath, out string message)
    {
        message = string.Empty;
        if (string.IsNullOrEmpty(fullPath) ||
            !fullPath.StartsWith(ProcessUriPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!int.TryParse(fullPath[ProcessUriPrefix.Length..], out int pid) || pid <= 4 || pid == Environment.ProcessId)
        {
            message = "Cannot terminate protected or self process.";
            return true;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            string name = proc.ProcessName;
            proc.Kill(entireProcessTree: true);
            message = $"Terminated {name} (PID {pid}).";
        }
        catch (Exception ex)
        {
            message = $"Failed to terminate PID {pid}: {ex.Message}";
        }
        return true;
    }
}
