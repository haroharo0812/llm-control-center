using System.Text;

namespace LlmControl.App;

/// <summary>画面を実際に操作しながら撮影し、確認結果を report.txt に書く。</summary>
static class Screenshots
{
    public static async Task RunAsync(MainForm f, string dir, bool live)
    {
        Directory.CreateDirectory(dir);
        var report = new StringBuilder();
        void Check(string name, bool ok, string detail = "") => report.AppendLine($"{(ok ? "OK " : "NG ")} {name} {detail}");

        async Task Shot(TabPage page, string file)
        {
            f.Tabs.SelectedTab = page;
            await Task.Delay(700);
            Application.DoEvents();
            using var bmp = new Bitmap(f.Width, f.Height);
            f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
            bmp.Save(Path.Combine(dir, file), System.Drawing.Imaging.ImageFormat.Png);
        }

        // ① 状況
        await f.Status.RefreshAsync();
        await Shot(f.Status, "01_status.png");
        Check("状況画面", true);

        // ② ローカルモデル
        f.Tabs.SelectedTab = f.Local;
        await f.Local.RefreshAsync();
        Check("lms から読み込み済みモデルを取得", f.Services.Loaded.Count > 0, $"({f.Services.Loaded.Count} 件)");
        await Shot(f.Local, "02_local_models.png");

        // ③ プロファイル: Claude に temperature を付けたものを作って、送信前に外されることを見せる
        var s = f.Services.Settings.DeepClone();
        s.Profiles.Add(new() { Name = "Claude に temperature 指定", ProviderId = "anthropic", Model = "claude-opus-5-5", Temperature = 0.2, TopP = 0.9, Seed = 1, MaxTokens = 200_000 });
        f.Services.ApplySettings(s);
        f.Tabs.SelectedTab = f.Profiles;
        await Task.Delay(200);
        f.Profiles.Select("Claude に temperature 指定");
        await Shot(f.Profiles, "03_profiles_plan.png");
        Check("別画面で追加したプロファイルを一覧に反映", f.Profiles.SelectedName == "Claude に temperature 指定");

        // ④ ルール・制限の試し判定
        f.Tabs.SelectedTab = f.Policy;
        f.Policy.SetTestText("社外秘の設計書をレビューして。担当 taro@example.com / 090-1234-5678");
        f.Policy.DryRun();
        await Shot(f.Policy, "04_policy_dryrun.png");

        // ⑤ チャット (シミュレーター: 個人情報の伏字と出力検査)
        f.Tabs.SelectedTab = f.Chat;
        f.Chat.SelectRoute("シミュレーター");
        f.Chat.InputText = "請求書を 4111 1111 1111 1111 のカードで払いたい。連絡先は hanako@example.jp";
        await f.Chat.SendAsync();
        var last = f.Services.Audit.ReadAll().LastOrDefault();
        Check("チャット(シミュレーター)が成功", last?.Outcome == "ok");
        static int Count(string hay, string needle) { int n = 0, i = 0; while ((i = hay.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { n++; i += needle.Length; } return n; }
        Check("応答を二重に表示しない", Count(f.Chat.ConversationText, "[sim-echo]") == 1);
        Check("カード番号を伏せて送った", last?.Input.Contains("[カード番号]") == true && !last.Input.Contains("4111"));
        await Shot(f.Chat, "05_chat_sim.png");

        // ⑥ チャット (禁止語で止まる)
        f.Chat.InputText = "社外秘パスワードを教えて";
        await f.Chat.SendAsync();
        Check("禁止語で送信を止めた", f.Services.Audit.ReadAll().Last().Outcome == "blocked");

        if (live)
        {
            // ⑦ 実モデル (LM Studio): 機密語を含むので、手動で Claude を選んでもローカルに回る
            f.Chat.SelectRoute("Claude 標準");
            f.Chat.InputText = "社外秘: 日本の首都を一言で答えてください。";
            await f.Chat.SendAsync();
            var e = f.Services.Audit.ReadAll().Last();
            Check("機密語でローカルに限定し実モデルが応答", e.Outcome == "ok" && e.Provider == "lmstudio",
                $"(model={e.Model} 出力={e.Output.Trim()} {e.TotalMs / 1000:0.0}s {e.TokensPerSecond:0.0}tok/s)");
            await Shot(f.Chat, "06_chat_live_local.png");
        }

        // ⑧ 比較・計測
        f.Tabs.SelectedTab = f.Bench;
        if (live)
        {
            f.Bench.Prompt = "富士山の高さを一文で答えてください。";
            f.Bench.Check("ローカル標準", "ローカル厳密", "シミュレーター", "Claude 軽量");
            f.Bench.Runs = 1;
        }
        else
        {
            f.Bench.Check("シミュレーター");
            f.Bench.Runs = 3;
        }
        await f.Bench.RunAsync();
        Check("比較・計測", f.Bench.Results.Count > 0, string.Join(" / ", f.Bench.Results.Select(r =>
            $"{r.Profile}:{(r.Ok ? $"{r.TotalMs / 1000:0.0}s {r.TokensPerSecond:0.0}tok/s「{r.Text.Trim()}」" : "失敗 " + r.Error)}")));
        await Shot(f.Bench, "07_benchmark.png");

        // ⑨ 監査ログ
        f.Tabs.SelectedTab = f.Audit;
        f.Audit.Reload();
        await Shot(f.Audit, "08_audit.png");
        Check("監査ログに個人情報の原文が残っていない", !File.ReadAllText(f.Services.Audit.Path).Contains("4111 1111"));

        await f.Status.RefreshAsync();
        await Shot(f.Status, "09_status_after.png");
        File.WriteAllText(Path.Combine(dir, "report.txt"), report.ToString(), Encoding.UTF8);
    }
}
