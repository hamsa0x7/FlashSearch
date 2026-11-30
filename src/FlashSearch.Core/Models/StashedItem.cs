using System;

namespace FlashSearch.Core.Models;

public class StashedItem
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string FormattedSize { get; set; } = string.Empty;
    public DateTime AddedAt { get; set; } = DateTime.Now;
}
