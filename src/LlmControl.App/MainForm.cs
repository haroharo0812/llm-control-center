namespace LlmControl.App;

public sealed class MainForm : Form
{
    public AppServices Services { get; }
    public TabControl Tabs { get; } = new() { Dock = DockStyle.Fill, Font = Ui.Base, Padding = new Point(14, 5) };
    public StatusPage Status { get; }
    public LocalModelsPage Local { get; }
    public ChatPage Chat { get; }
    public ProfilesPage Profiles { get; }
    public PolicyPage Policy { get; }
    public BenchmarkPage Bench { get; }
    public AuditPage Audit { get; }

    public MainForm(AppServices svc)
    {
        Services = svc;
        Text = "LLM コントロールセンター — モデルの選択・パラメーター・ガードレール・予算をまとめて制御";
        Font = Ui.Base;
        Size = new Size(1360, 860);
        MinimumSize = new Size(1000, 640);
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { /* 既定のまま */ }

        Status = new StatusPage(svc);
        Local = new LocalModelsPage(svc);
        Chat = new ChatPage(svc);
        Profiles = new ProfilesPage(svc);
        Policy = new PolicyPage(svc);
        Bench = new BenchmarkPage(svc);
        Audit = new AuditPage(svc);
        Tabs.TabPages.AddRange([Status, Local, Chat, Profiles, Policy, Bench, Audit]);
        Controls.Add(Tabs);

        var bar = new StatusStrip { Font = Ui.Base };
        bar.Items.Add(new ToolStripStatusLabel($"設定とログ: {svc.DataDir}") { Spring = true, TextAlign = ContentAlignment.MiddleLeft });
        bar.Items.Add(new ToolStripStatusLabel("Claude の鍵は環境変数 ANTHROPIC_API_KEY から読み、ファイルには保存しない"));
        Controls.Add(bar);

        Tabs.SelectedIndexChanged += async (_, _) =>
        {
            if (Tabs.SelectedTab == Status) await Status.RefreshAsync();
            else if (Tabs.SelectedTab == Local) await Local.RefreshAsync();
            else if (Tabs.SelectedTab == Audit) Audit.Reload();
        };
        Shown += async (_, _) => await Status.RefreshAsync();
    }
}
