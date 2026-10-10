using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LlmControl.Core;

public sealed class AuditEntry
{
    public DateTime Time { get; set; }
    public string Outcome { get; set; } = "";       // ok / blocked / error / cancelled
    public string Profile { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public string RouteReason { get; set; } = "";
    /// <summary>送った入力 (伏字にした後のもの。元の個人情報は記録しない)。</summary>
    public string Input { get; set; } = "";
    public string Output { get; set; } = "";
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public decimal CostUsd { get; set; }
    public double TotalMs { get; set; }
    public double? TtftMs { get; set; }
    public double? TokensPerSecond { get; set; }
    public int Attempts { get; set; }
    public string StopReason { get; set; } = "";
    public List<string> Notes { get; set; } = [];
}

/// <summary>1 行 1 件の JSON (JSONL) で追記する監査ログ。</summary>
public sealed class AuditLog(string path)
{
    static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    readonly object _gate = new();

    public string Path { get; } = path;

    public void Append(AuditEntry e)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.AppendAllText(Path, JsonSerializer.Serialize(e, Json) + "\n", Encoding.UTF8);
        }
    }

    public List<AuditEntry> ReadAll()
    {
        lock (_gate)
        {
            if (!File.Exists(Path)) return [];
            var list = new List<AuditEntry>();
            foreach (var line in File.ReadLines(Path, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try { if (JsonSerializer.Deserialize<AuditEntry>(line, Json) is { } e) list.Add(e); }
                catch (JsonException) { /* 壊れた行は読み飛ばす */ }
            }
            return list;
        }
    }

    public decimal SpentOn(DateOnly day) =>
        ReadAll().Where(e => DateOnly.FromDateTime(e.Time) == day).Sum(e => e.CostUsd);

    public sealed record Summary(string Key, int Count, int Errors, long InTok, long OutTok, decimal Cost, double AvgMs, double? AvgTps);

    public static List<Summary> Summarize(IEnumerable<AuditEntry> entries, Func<AuditEntry, string> key) =>
        entries.GroupBy(key).Select(g => new Summary(
            g.Key, g.Count(), g.Count(e => e.Outcome != "ok"),
            g.Sum(e => e.InputTokens), g.Sum(e => e.OutputTokens), g.Sum(e => e.CostUsd),
            g.Where(e => e.Outcome == "ok").Select(e => e.TotalMs).DefaultIfEmpty().Average(),
            g.Where(e => e.TokensPerSecond is not null).Select(e => e.TokensPerSecond!.Value).DefaultIfEmpty().Average() is var a && a > 0 ? a : null))
        .OrderBy(s => s.Key).ToList();

    public void ExportCsv(string csvPath)
    {
        var sb = new StringBuilder("時刻,結果,プロファイル,提供元,モデル,入力トークン,出力トークン,費用USD,所要ms,初回トークンms,トークン/秒,試行回数,停止理由,経路,備考\n");
        foreach (var e in ReadAll())
            sb.AppendLine(string.Join(",", new object?[]
            {
                e.Time.ToString("yyyy-MM-dd HH:mm:ss"), e.Outcome, e.Profile, e.Provider, e.Model, e.InputTokens, e.OutputTokens,
                e.CostUsd.ToString("0.000000"), e.TotalMs.ToString("0"), e.TtftMs?.ToString("0"), e.TokensPerSecond?.ToString("0.0"),
                e.Attempts, e.StopReason, e.RouteReason, string.Join(" / ", e.Notes),
            }.Select(v => Csv(v?.ToString() ?? ""))));
        File.WriteAllText(csvPath, sb.ToString(), new UTF8Encoding(true));
    }

    static string Csv(string s) => s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
}
