using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LlmControl.Core;

/// <summary>外部コマンドを実行する部分を差し替えられるようにする (テストでは偽物を使う)。</summary>
public interface IProcessRunner
{
    Task<(int exitCode, string stdout, string stderr)> RunAsync(string file, string[] args, TimeSpan timeout, CancellationToken ct);
}

public sealed class ProcessRunner : IProcessRunner
{
    public async Task<(int, string, string)> RunAsync(string file, string[] args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["NO_COLOR"] = "1";
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"{file} を起動できない");
        var so = p.StandardOutput.ReadToEndAsync(ct);
        var se = p.StandardError.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { /* 既に終わっている */ }
            throw new TimeoutException($"{Path.GetFileName(file)} {string.Join(' ', args)} が {timeout.TotalSeconds:0} 秒で終わらなかった");
        }
        return (p.ExitCode, await so, await se);
    }
}

public sealed record LoadOptions(
    int? ContextLength = null,
    string? Gpu = null,          // "off" / "max" / "0.5"
    int? TtlSeconds = null,
    int? Parallel = null,
    string? Identifier = null);

public sealed record LoadedModel(string Identifier, string ModelKey, int? ContextLength, string Status, int Parallel, long SizeBytes, long? TtlMs);

public sealed record DownloadedModel(string ModelKey, string DisplayName, string Type, string Params, string Quant, long SizeBytes, int MaxContext, bool Vision, bool ToolUse);

public sealed record LoadEstimate(double? GpuGiB, double? TotalGiB, bool Fits, string Raw);

/// <summary>
/// LM Studio の CLI (lms) を使ってローカルモデルを読み込む・外す・サーバーを起動停止する。
/// API で返らない「読み込み設定」(コンテキスト長・GPU オフロード・TTL) はここで制御する。
/// </summary>
public sealed class LmStudioControl(IProcessRunner runner, string? lmsPath = null)
{
    public string LmsPath { get; } = lmsPath ?? FindLms();

    public static string FindLms()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var p = Path.Combine(home, ".lmstudio", "bin", OperatingSystem.IsWindows() ? "lms.exe" : "lms");
        return File.Exists(p) ? p : "lms";
    }

    async Task<string> Run(TimeSpan timeout, CancellationToken ct, params string[] args)
    {
        var (code, so, se) = await runner.RunAsync(LmsPath, args, timeout, ct);
        if (code != 0) throw new InvalidOperationException($"lms {string.Join(' ', args)} が失敗 (終了コード {code}): {Clean(se + so).Trim()}");
        return Clean(so + (string.IsNullOrWhiteSpace(se) ? "" : "\n" + se));
    }

    /// <summary>進捗表示の制御文字やスピナーを取り除く。</summary>
    public static string Clean(string s)
    {
        s = Regex.Replace(s, @"\x1B\[[0-9;?]*[A-Za-z]", "");
        // 進捗行 (Loading ... NN%) は最後の 1 行だけ残す
        return Regex.Replace(s, @"(Loading [^\r\n]*?\d+% .\s*)+", "");
    }

    public async Task<(bool running, int? port)> ServerStatusAsync(CancellationToken ct)
    {
        var json = await Run(TimeSpan.FromSeconds(30), ct, "server", "status", "--json");
        var node = JsonNode.Parse(FirstJson(json));
        return (node?["running"]?.GetValue<bool>() ?? false, node?["port"]?.GetValue<int>());
    }

    public Task<string> StartServerAsync(int port, CancellationToken ct) =>
        Run(TimeSpan.FromSeconds(60), ct, "server", "start", "--port", port.ToString());

    public Task<string> StopServerAsync(CancellationToken ct) =>
        Run(TimeSpan.FromSeconds(60), ct, "server", "stop");

    public async Task<IReadOnlyList<DownloadedModel>> ListDownloadedAsync(CancellationToken ct)
    {
        var json = await Run(TimeSpan.FromSeconds(30), ct, "ls", "--json");
        return ParseDownloaded(FirstJson(json));
    }

    public async Task<IReadOnlyList<LoadedModel>> ListLoadedAsync(CancellationToken ct)
    {
        var json = await Run(TimeSpan.FromSeconds(30), ct, "ps", "--json");
        return ParseLoaded(FirstJson(json));
    }

    public static string[] BuildLoadArgs(string modelKey, LoadOptions o, bool estimateOnly)
    {
        var a = new List<string> { "load", modelKey, "-y" };
        if (o.ContextLength is { } c) a.AddRange(["--context-length", c.ToString()]);
        if (!string.IsNullOrWhiteSpace(o.Gpu)) a.AddRange(["--gpu", o.Gpu!]);
        if (estimateOnly) { a.Add("--estimate-only"); return [.. a]; }
        if (o.TtlSeconds is { } t) a.AddRange(["--ttl", t.ToString()]);
        if (o.Parallel is { } p) a.AddRange(["--parallel", p.ToString()]);
        if (!string.IsNullOrWhiteSpace(o.Identifier)) a.AddRange(["--identifier", o.Identifier!]);
        return [.. a];
    }

    public async Task<LoadEstimate> EstimateAsync(string modelKey, LoadOptions o, CancellationToken ct)
    {
        var text = await Run(TimeSpan.FromSeconds(60), ct, BuildLoadArgs(modelKey, o, true));
        return ParseEstimate(text);
    }

    public Task<string> LoadAsync(string modelKey, LoadOptions o, CancellationToken ct) =>
        Run(TimeSpan.FromMinutes(10), ct, BuildLoadArgs(modelKey, o, false));

    public Task<string> UnloadAsync(string identifier, CancellationToken ct) =>
        Run(TimeSpan.FromSeconds(60), ct, "unload", identifier);

    public Task<string> UnloadAllAsync(CancellationToken ct) =>
        Run(TimeSpan.FromSeconds(60), ct, "unload", "--all");

    // ---- 解析 (テストしやすいよう static) ----

    static string FirstJson(string s)
    {
        int i = s.IndexOfAny(['[', '{']);
        return i < 0 ? "[]" : s[i..].Trim();
    }

    public static IReadOnlyList<DownloadedModel> ParseDownloaded(string json)
    {
        var arr = JsonNode.Parse(json)?.AsArray() ?? [];
        return arr.Where(n => n is not null).Select(n => new DownloadedModel(
            n!["modelKey"]?.GetValue<string>() ?? "",
            n["displayName"]?.GetValue<string>() ?? "",
            n["type"]?.GetValue<string>() ?? "",
            n["paramsString"]?.GetValue<string>() ?? "",
            n["quantization"]?["name"]?.GetValue<string>() ?? "",
            n["sizeBytes"]?.GetValue<long>() ?? 0,
            n["maxContextLength"]?.GetValue<int>() ?? 0,
            n["vision"]?.GetValue<bool>() ?? false,
            n["trainedForToolUse"]?.GetValue<bool>() ?? false)).ToList();
    }

    public static IReadOnlyList<LoadedModel> ParseLoaded(string json)
    {
        var arr = JsonNode.Parse(json)?.AsArray() ?? [];
        return arr.Where(n => n is not null).Select(n => new LoadedModel(
            n!["identifier"]?.GetValue<string>() ?? "",
            n["modelKey"]?.GetValue<string>() ?? "",
            n["contextLength"]?.GetValue<int>(),
            n["status"]?.GetValue<string>() ?? "",
            n["parallel"]?.GetValue<int>() ?? 1,
            n["sizeBytes"]?.GetValue<long>() ?? 0,
            n["ttlMs"] is JsonValue v && v.TryGetValue<long>(out var ttl) ? ttl : null)).ToList();
    }

    public static LoadEstimate ParseEstimate(string text)
    {
        double? Num(string label)
        {
            var m = Regex.Match(text, label + @":\s*([\d.]+)\s*GiB");
            return m.Success ? double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
        }
        bool fits = !Regex.IsMatch(text, @"may not|cannot|exceed", RegexOptions.IgnoreCase);
        return new(Num("Estimated GPU Memory"), Num("Estimated Total Memory"), fits, text.Trim());
    }
}

/// <summary>LM Studio の OpenAI 互換 API で生成する。</summary>
public sealed class LmStudioProvider(HttpClient http, LmStudioControl? control = null) : ILlmProvider
{
    public string Id => "lmstudio";
    public string DisplayName => "LM Studio (ローカル)";
    public bool IsLocal => true;
    public LmStudioControl? Control => control;

    public async Task<(bool ok, string message)> CheckAsync(CancellationToken ct)
    {
        try
        {
            using var res = await http.GetAsync("api/v0/models", ct);
            return res.IsSuccessStatusCode ? (true, $"{http.BaseAddress} に接続できる") : (false, $"HTTP {(int)res.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (false, $"{http.BaseAddress} に接続できない (サーバー未起動?)");
        }
    }

    public async Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken ct)
    {
        var node = await http.GetFromJsonAsync<JsonNode>("api/v0/models", ct);
        var list = new List<ModelInfo>();
        foreach (var m in node?["data"]?.AsArray() ?? [])
        {
            if (m is null) continue;
            var type = m["type"]?.GetValue<string>() ?? "";
            if (type == "embeddings") continue;
            list.Add(new(m["id"]!.GetValue<string>(), m["id"]!.GetValue<string>(),
                m["state"]?.GetValue<string>() ?? "", m["max_context_length"]?.GetValue<int>(),
                $"{m["arch"]} {m["quantization"]} {type}"));
        }
        return list;
    }

    public static JsonObject BuildBody(ChatRequest r)
    {
        var msgs = new JsonArray();
        if (!string.IsNullOrWhiteSpace(r.System)) msgs.Add(new JsonObject { ["role"] = "system", ["content"] = r.System });
        foreach (var m in r.Messages) msgs.Add(new JsonObject { ["role"] = m.Role, ["content"] = m.Text });
        var body = new JsonObject
        {
            ["model"] = r.Model,
            ["messages"] = msgs,
            ["max_tokens"] = r.MaxTokens,
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true },
        };
        if (r.Temperature is { } t) body["temperature"] = t;
        if (r.TopP is { } p) body["top_p"] = p;
        if (r.Seed is { } s) body["seed"] = s;
        if (r.StopSequences.Count > 0) body["stop"] = new JsonArray(r.StopSequences.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        return body;
    }

    public async IAsyncEnumerable<ChatEvent> StreamAsync(ChatRequest r, [EnumeratorCancellation] CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        using var req = new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions")
        {
            Content = new StringContent(BuildBody(r).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        HttpResponseMessage res;
        try
        {
            res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new TransientProviderException($"LM Studio に接続できない: {ex.Message}", ex);
        }
        using var _ = res;
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            if ((int)res.StatusCode >= 500) throw new TransientProviderException($"LM Studio HTTP {(int)res.StatusCode}: {err}");
            throw new InvalidOperationException($"LM Studio HTTP {(int)res.StatusCode}: {err}");
        }

        var result = new ChatResult { ModelUsed = r.Model };
        var text = new StringBuilder();
        var thinking = new StringBuilder();
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(ct), Encoding.UTF8);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data:")) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") break;
            var node = JsonNode.Parse(data);
            if (node?["error"] is { } e) throw new InvalidOperationException($"LM Studio: {e}");
            if (node?["usage"] is JsonObject u)
            {
                result.InputTokens = u["prompt_tokens"]?.GetValue<long>() ?? 0;
                result.OutputTokens = u["completion_tokens"]?.GetValue<long>() ?? 0;
            }
            foreach (var c in node?["choices"]?.AsArray() ?? [])
            {
                if (c?["finish_reason"] is JsonValue fr && fr.TryGetValue<string>(out var reason)) result.StopReason = reason;
                var delta = c?["delta"];
                if (delta?["reasoning_content"] is JsonValue rc && rc.TryGetValue<string>(out var rt) && rt.Length > 0)
                {
                    result.TimeToFirstTokenMs ??= sw.Elapsed.TotalMilliseconds;
                    thinking.Append(rt);
                    yield return new ThinkingDelta(rt);
                }
                if (delta?["content"] is JsonValue cv && cv.TryGetValue<string>(out var ct2) && ct2.Length > 0)
                {
                    result.TimeToFirstTokenMs ??= sw.Elapsed.TotalMilliseconds;
                    text.Append(ct2);
                    yield return new TextDelta(ct2);
                }
            }
        }
        result.TotalMs = sw.Elapsed.TotalMilliseconds;
        result.Text = text.ToString();
        result.Thinking = thinking.ToString();
        var genMs = result.TotalMs - (result.TimeToFirstTokenMs ?? 0);
        if (result.OutputTokens > 1 && genMs > 0) result.TokensPerSecond = (result.OutputTokens - 1) / (genMs / 1000.0);
        yield return new Completed(result);
    }
}
