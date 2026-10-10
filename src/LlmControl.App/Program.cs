namespace LlmControl.App;

static class Program
{
    /// <summary>
    /// 通常起動: 画面を開く。
    /// --shots &lt;フォルダ&gt; [--live]: 各画面を自動で操作して PNG に保存する (動作確認用)。
    ///   データは一時フォルダに作るので、普段の設定とログは汚さない。--live を付けると LM Studio の実モデルも呼ぶ。
    /// </summary>
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        int i = Array.IndexOf(args, "--shots");
        if (i >= 0 && i + 1 < args.Length)
        {
            var dataDir = Path.Combine(Path.GetTempPath(), "LlmControlCenter-shots-" + DateTime.Now.ToString("yyyyMMddHHmmss"));
            var form = new MainForm(new AppServices(dataDir));
            form.Shown += async (_, _) =>
            {
                try { await Screenshots.RunAsync(form, args[i + 1], args.Contains("--live")); Environment.ExitCode = 0; }
                catch (Exception ex) { File.WriteAllText(Path.Combine(args[i + 1], "error.txt"), ex.ToString()); Environment.ExitCode = 1; }
                form.Close();
            };
            Application.Run(form);
            return;
        }
        Application.Run(new MainForm(new AppServices()));
    }
}
