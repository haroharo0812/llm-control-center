using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using LlmControl.Core;

namespace LlmControl.Tests;

/// <summary>決まった応答を返す HTTP の偽物。送られた要求を記録する。</summary>
sealed class FakeHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<(HttpRequestMessage Req, string Body)> Calls { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        Calls.Add((request, body));
        return respond(request, body);
    }

    public static HttpResponseMessage Sse(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(text, Encoding.UTF8, "text/event-stream"),
    };
}

sealed class FakeRunner(Func<string[], (int, string, string)> respond) : IProcessRunner
{
    public List<string[]> Calls { get; } = [];
    public Task<(int exitCode, string stdout, string stderr)> RunAsync(string file, string[] args, TimeSpan timeout, CancellationToken ct)
    {
        Calls.Add(args);
        return Task.FromResult(respond(args));
    }
}

/// <summary>決めた振る舞いをする提供元。</summary>
sealed class ScriptedProvider(string id, bool isLocal, Func<ChatRequest, int, string> behave) : ILlmProvider
{
    public int Calls;
    public List<ChatRequest> Requests { get; } = [];
    public string Id => id;
    public string DisplayName => id;
    public bool IsLocal => isLocal;
    public Task<(bool ok, string message)> CheckAsync(CancellationToken ct) => Task.FromResult((true, ""));
    public Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ModelInfo>>([]);

    public async IAsyncEnumerable<ChatEvent> StreamAsync(ChatRequest r, [EnumeratorCancellation] CancellationToken ct)
    {
        int n = Interlocked.Increment(ref Calls);
        Requests.Add(r);
        var text = behave(r, n);   // 例外を投げれば失敗を再現できる
        await Task.Yield();
        yield return new TextDelta(text);
        yield return new Completed(new ChatResult { Text = text, ModelUsed = r.Model, InputTokens = 100, OutputTokens = 50, TotalMs = 10, StopReason = "end_turn" });
    }
}

static class TestData
{
    public static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "llmctl-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    public static ControlSettings Settings(params ModelProfile[] profiles)
    {
        var s = new ControlSettings
        {
            Profiles = [.. profiles],
            DefaultProfile = profiles.Length > 0 ? profiles[0].Name : "",
            Retry = new RetryPolicy { MaxAttempts = 3, InitialDelayMs = 1, TimeoutSeconds = 10 },
            Budget = new BudgetPolicy { DailyLimitUsd = 0, PerRequestLimitUsd = 0, RequestsPerMinute = 0 },
        };
        return s;
    }
}
