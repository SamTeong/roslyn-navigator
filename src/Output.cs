using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace RoslynNavigator;

/// <summary>
/// Token-compact JSON for MCP tool responses. Shape: {h:[headers],r:[[row],...],n:count}.
/// Keys declared once in the header instead of repeated per row; paths relativized
/// to the solution directory with forward slashes. ~40-60% fewer tokens than the
/// prior per-object records (header+rows vs N copies of {Name,Kind,File,Line,Namespace}).
/// </summary>
public static class Compact
{
    public static string Table(string[] header, List<string[]> rows, int count, params (string Key, object? Value)[] extra)
    {
        var d = new Dictionary<string, object?>
        {
            ["h"] = header,
            ["r"] = rows,
            ["n"] = count,
        };
        foreach (var (k, v) in extra)
            d[k] = v;
        return JsonSerializer.Serialize(d);
    }

    /// <summary>Three named string-lists (base/ifaces/derived) — no row framing needed.</summary>
    public static string Hierarchy(List<string> baseTypes, List<string> interfaces, List<string> derived)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["base"] = baseTypes,
            ["ifaces"] = interfaces,
            ["derived"] = derived,
        });

    /// <summary>Relativize a full path to the solution dir; forward slashes for token economy.</summary>
    public static string Rel(string? full, string? baseDir)
    {
        if (string.IsNullOrEmpty(full)) return "unknown";
        if (string.IsNullOrEmpty(baseDir)) return full.Replace('\\', '/');
        return Path.GetRelativePath(baseDir, full).Replace('\\', '/');
    }
}