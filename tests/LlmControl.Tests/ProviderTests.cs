using System.Net;
using System.Text.Json.Nodes;
using Anthropic;
using LlmControl.Core;

namespace LlmControl.Tests;

public class LmStudioControlTests
{
    // 実機 (LM Studio 0.4 系の lms) で 2026-10-11 に取得した出力
    const string PsJson = """[{"type":"llm","modelKey":"google/gemma-4-e4b","format":"gguf","displayName":"Gemma 4 E4B","publisher":"google","path":"google/gemma-4-e4b","sizeBytes":6326918619,"identifier":"ctl-test","ttlMs":null,"vision":true,"trainedForToolUse":true,"maxContextLength":131072,"contextLength":4096,"status":"idle","queued":0,"parallel":4}]""";
    const string LsJson = """[{"type":"llm","modelKey":"google/gemma-4-e4b","displayName":"Gemma 4 E4B","paramsString":"7.5B","quantization":{"name":"Q4_K_M","bits":4},"sizeBytes":6326918619,"vision":true,"trainedForToolUse":true,"maxContextLength":131072},{"type":"embedding","modelKey":"text-embedding-nomic-embed-text-v1.5","displayName":"Nomic Embed Text v1.5","quantization":{"name":"Q4_K_M","bits":4},"sizeBytes":84106624,"maxContextLength":2048}]""";
    const string Estimate = "Model: google/gemma-4-e4b\nContext Length: 4,096\nEstimated GPU Memory:   6.29 GiB\nEstimated Total Memory: 6.29 GiB\n\nEstimate: This model may be loaded based on your resource guardrails settings.";

    [Fact]
    public void 読み込み済みモデルを解析する()
    {
        var m = Assert.Single(LmStudioControl.ParseLoaded(PsJson));
        Assert.Equal("ctl-test", m.Identifier);
        Assert.Equal(4096, m.ContextLength);
        Assert.Equal(4, m.Parallel);
        Assert.Null(m.TtlMs);
    }

    [Fact]
    public void ダウンロード済みモデルを解析する()
    {
        var list = LmStudioControl.ParseDownloaded(LsJson);
        Assert.Equal(2, list.Count);
        Assert.Equal("Q4_K_M", list[0].Quant);
        Assert.Equal(131072, list[0].MaxContext);
        Assert.Equal("embedding", list[1].Type);
    }

    [Fact]
    public void 必要メモリの見積りを解析する()
    {
        var e = LmStudioControl.ParseEstimate(Estimate);
        Assert.Equal(6.29, e.GpuGiB);
        Assert.Equal(6.29, e.TotalGiB);
        Assert.True(e.Fits);
    }

    [Fact]
    public void 読み込みの引数を組み立てる()
    {
        var args = LmStudioControl.BuildLoadArgs("google/gemma-4-e4b", new LoadOptions(8192, "0.5", 600, 2, "my"), false);
        Assert.Equal(["load", "google/gemma-4-e4b", "-y", "--context-length", "8192", "--gpu", "0.5", "--ttl", "600", "--parallel", "2", "--identifier", "my"], args);
        var est = LmStudioControl.BuildLoadArgs("x", new LoadOptions(4096, null, 600, null, "id"), true);
        Assert.Equal(["load", "x", "-y", "--context-length", "4096", "--estimate-only"], est);
    }

    [Fact]
    public void 進捗表示と色の制御文字を取り除く()
    {
        var raw = "\u001b[?25lLoading google/gemma-4-e4b 0% ⠋\u001b[?25lLoading google/gemma-4-e4b 100% ⠴\u001b[K\u001b[?25hModel loaded successfully in 1m 39.04s.";
        Assert.Equal("Model loaded successfully in 1m 39.04s.", LmStudioControl.Clean(raw));
    }

    [Fact]
    public async Task CLIの結果を読み_失敗は例外にする()
    {
        var runner = new FakeRunner(a => a[0] switch
        {
            "ps" => (0, PsJson, ""),
            "server" => (0, "{\"running\":true,\"port\":1234}", ""),
            _ => (1, "", "Model not found"),
        });
        var c = new LmStudioControl(runner, "lms");
        Assert.Single(await c.ListLoadedAsync(default));
        Assert.Equal((true, 1234), await c.ServerStatusAsync(default));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => c.UnloadAsync("x", default));
        Assert.Contains("Model not found", ex.Message);
    }
}

public class LmStudioProviderTests
{
    // 実機の SSE 応答 (2026-10-11 取得)
    const string Sse = """
        data: {"id":"c1","object":"chat.completion.chunk","model":"ctl-test","choices":[{"index":0,"delta":{"role":"assistant","content":"2"},"finish_reason":null}]}

        data: {"id":"c1","object":"chat.completion.chunk","model":"ctl-test","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

        data: {"id":"c1","object":"chat.completion.chunk","model":"ctl-test","choices":[],"usage":{"prompt_tokens":23,"completion_tokens":2,"total_tokens":25}}

        data: [DONE]

        """;

    [Fact]
    public void 送信本文に指定したパラメーターだけを入れる()
    {
        var body = LmStudioProvider.BuildBody(new ChatRequest
        {
            Model = "m", System = "sys", Messages = [new("user", "q")], Temperature = 0.2, Seed = 1, MaxTokens = 50, StopSequences = ["。"],
        });
        Assert.Equal("system", body["messages"]![0]!["role"]!.GetValue<string>());
        Assert.Equal(0.2, body["temperature"]!.GetValue<double>());
        Assert.Equal(1, body["seed"]!.GetValue<int>());
        Assert.Null(body["top_p"]);
        Assert.True(body["stream"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ストリーミング応答を組み立てて使用量を読む()
    {
        var h = new FakeHandler((_, _) => FakeHandler.Sse(Sse));
        var p = new LmStudioProvider(new HttpClient(h) { BaseAddress = new Uri("http://localhost:1234/") });
        var events = new List<ChatEvent>();
        await foreach (var e in p.StreamAsync(new ChatRequest { Model = "ctl-test", Messages = [new("user", "1+1")] }, default)) events.Add(e);
        var done = Assert.IsType<Completed>(events[^1]);
        Assert.Equal("2", done.Result.Text);
        Assert.Equal(23, done.Result.InputTokens);
        Assert.Equal(2, done.Result.OutputTokens);
        Assert.Equal("stop", done.Result.StopReason);
        Assert.NotNull(done.Result.TimeToFirstTokenMs);
        Assert.EndsWith("v1/chat/completions", h.Calls[0].Req.RequestUri!.ToString());
    }

    [Fact]
    public async Task サーバーエラーは再試行対象_要求の誤りは対象外()
    {
        var p500 = new LmStudioProvider(new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError))) { BaseAddress = new Uri("http://x/") });
        await Assert.ThrowsAsync<TransientProviderException>(async () => { await foreach (var _ in p500.StreamAsync(new ChatRequest { Model = "m" }, default)) { } });
        var p400 = new LmStudioProvider(new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest))) { BaseAddress = new Uri("http://x/") });
        await Assert.ThrowsAsync<InvalidOperationException>(async () => { await foreach (var _ in p400.StreamAsync(new ChatRequest { Model = "m" }, default)) { } });
    }

    [Fact]
    public async Task 接続できなければ利用不可と答える()
    {
        var p = new LmStudioProvider(new HttpClient(new FakeHandler((_, _) => throw new HttpRequestException("refused"))) { BaseAddress = new Uri("http://localhost:1/") });
        var (ok, msg) = await p.CheckAsync(default);
        Assert.False(ok);
        Assert.Contains("接続できない", msg);
    }
}

public class AnthropicProviderTests
{
    const string Sse = """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5-5","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":12,"output_tokens":1}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"東"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"京"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":5}}

        event: message_stop
        data: {"type":"message_stop"}

        """;

    static (AnthropicProvider, FakeHandler) Make()
    {
        var h = new FakeHandler((_, _) => FakeHandler.Sse(Sse));
        var p = new AnthropicProvider(() => new AnthropicClient
        {
            ApiKey = "test-key", BaseUrl = "http://fake.local", HttpClient = new HttpClient(h), MaxRetries = 0,
        });
        return (p, h);
    }

    [Fact]
    public async Task 計画どおりの本文を送り_拒否時切替を既定で有効にする()
    {
        var (p, h) = Make();
        var plan = ParameterPlanner.Plan(new ChatRequest
        {
            ProviderId = "anthropic", Model = "claude-opus-5-5", System = "簡潔に", Temperature = 0.1,
            Effort = "high", ShowThinking = true, MaxTokens = 2000, StopSequences = ["###"], Messages = [new("user", "首都は?")],
        });
        var events = new List<ChatEvent>();
        await foreach (var e in p.StreamAsync(plan.Effective, default)) events.Add(e);

        var (req, body) = h.Calls.Single();
        var json = JsonNode.Parse(body)!;
        Assert.Equal("claude-opus-5-5", json["model"]!.GetValue<string>());
        Assert.Null(json["temperature"]);                                  // 400 になる項目は送らない
        Assert.Equal("high", json["output_config"]!["effort"]!.GetValue<string>());
        Assert.Equal("adaptive", json["thinking"]!["type"]!.GetValue<string>());
        Assert.Equal("summarized", json["thinking"]!["display"]!.GetValue<string>());
        Assert.Equal("default", json["fallbacks"]!.GetValue<string>());
        Assert.Equal("###", json["stop_sequences"]![0]!.GetValue<string>());
        Assert.True(json["stream"]!.GetValue<bool>());
        Assert.Contains("server-side-fallback-2026-07-01", string.Join(",", req.Headers.GetValues("anthropic-beta")));

        var done = Assert.IsType<Completed>(events[^1]);
        Assert.Equal("東京", done.Result.Text);
        Assert.Equal(12, done.Result.InputTokens);
        Assert.Equal(5, done.Result.OutputTokens);
        Assert.Equal("end_turn", done.Result.StopReason);
    }

    [Fact]
    public async Task 旧モデルには拒否時切替もbetaヘッダーも付けない()
    {
        var (p, h) = Make();
        var plan = ParameterPlanner.Plan(new ChatRequest { ProviderId = "anthropic", Model = "claude-haiku-4-5", Temperature = 0.3, Messages = [new("user", "x")] });
        await foreach (var _ in p.StreamAsync(plan.Effective, default)) { }
        var (req, body) = h.Calls.Single();
        var json = JsonNode.Parse(body)!;
        Assert.Null(json["fallbacks"]);
        Assert.Equal(0.3, json["temperature"]!.GetValue<double>());
        Assert.False(req.Headers.Contains("anthropic-beta") && string.Join(",", req.Headers.GetValues("anthropic-beta")).Contains("fallback"));
    }

    [Fact]
    public async Task 混雑とサーバーエラーは再試行対象にする()
    {
        var h = new FakeHandler((_, _) => new HttpResponseMessage((HttpStatusCode)529)
        {
            Content = new StringContent("""{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}"""),
        });
        var p = new AnthropicProvider(() => new AnthropicClient { ApiKey = "k", BaseUrl = "http://fake.local", HttpClient = new HttpClient(h), MaxRetries = 0 });
        await Assert.ThrowsAsync<TransientProviderException>(async () =>
        {
            await foreach (var _ in p.StreamAsync(new ChatRequest { Model = "claude-opus-5-5", Messages = [new("user", "x")] }, default)) { }
        });
    }
}
