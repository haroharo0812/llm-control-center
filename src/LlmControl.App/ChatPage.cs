using LlmControl.Core;

namespace LlmControl.App;

/// <summary>制御パイプラインを通して会話する画面。何が起きたかを右側に逐一出す。</summary>
public sealed class ChatPage : TabPage
{
    readonly AppServices _svc;
    readonly ComboBox _route = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260, Font = Ui.Base };
    readonly RichTextBox _conv = new() { Dock = DockStyle.Fill, ReadOnly = true, Font = Ui.Base, BackColor = Color.White, BorderStyle = BorderStyle.None };
    readonly TextBox _input = new() { Multiline = true, Dock = DockStyle.Fill, Font = Ui.Base, ScrollBars = ScrollBars.Vertical };
    readonly ListView _log = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, Font = Ui.Base, HeaderStyle = ColumnHeaderStyle.Nonclickable };
    readonly TextBox _thinking = Ui.Multi(readOnly: true);
    readonly Label _metrics = Ui.Label("", Ui.Base, Ui.Muted);
    readonly Button _send, _stop;
    readonly List<ChatTurn> _history = [];
    CancellationTokenSource? _cts;
    int _assistantStart;

    public ChatPage(AppServices svc)
    {
        _svc = svc;
        Text = "チャット";
        Padding = new Padding(6);

        _send = Ui.Button("送信 (Ctrl+Enter)", async (_, _) => await SendAsync(), primary: true);
        _stop = Ui.Button("中止", (_, _) => _cts?.Cancel());
        _stop.Enabled = false;
        var clear = Ui.Button("新しい会話", (_, _) => { _history.Clear(); _conv.Clear(); _log.Items.Clear(); _thinking.Clear(); _metrics.Text = ""; });
        _input.KeyDown += async (_, e) => { if (e.Control && e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await SendAsync(); } };

        _log.Columns.Add("段階", 90);
        _log.Columns.Add("内容", 520);

        var left = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 4, ColumnCount = 1 };
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.RowStyles.Add(new RowStyle(SizeType.Absolute, 110));
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.Controls.Add(Ui.Row(Ui.Label("送り先:"), _route, clear), 0, 0);
        var convBox = new Panel { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, Padding = new Padding(6), BackColor = Color.White };
        convBox.Controls.Add(_conv);
        left.Controls.Add(convBox, 0, 1);
        left.Controls.Add(_input, 0, 2);
        left.Controls.Add(Ui.Row(_send, _stop, _metrics), 0, 3);

        var rightSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 300 };
        var logGroup = new GroupBox { Text = "制御の記録 (この 1 回で何をしたか)", Dock = DockStyle.Fill, Font = Ui.Bold };
        logGroup.Controls.Add(_log);
        var thGroup = new GroupBox { Text = "思考の要約 (Claude で表示を有効にしたとき)", Dock = DockStyle.Fill, Font = Ui.Bold };
        thGroup.Controls.Add(_thinking);
        rightSplit.Panel1.Controls.Add(logGroup);
        rightSplit.Panel2.Controls.Add(thGroup);

        var split = new SplitContainer { Dock = DockStyle.Fill, SplitterDistance = 640 };
        split.Panel1.Controls.Add(left);
        split.Panel2.Controls.Add(rightSplit);
        Controls.Add(split);

        svc.SettingsChanged += FillRoutes;
        FillRoutes();
        HandleCreated += (_, _) => { split.SplitterDistance = Math.Max(300, Width * 55 / 100); rightSplit.SplitterDistance = Math.Max(100, Height * 60 / 100); };
    }

    const string Auto = "自動 (ルーティング規則に従う)";

    void FillRoutes()
    {
        var cur = _route.SelectedItem as string;
        _route.Items.Clear();
        _route.Items.Add(Auto);
        foreach (var p in _svc.Settings.Profiles) _route.Items.Add(p.Name);
        _route.SelectedItem = cur is not null && _route.Items.Contains(cur) ? cur : Auto;
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string InputText { get => _input.Text; set => _input.Text = value; }
    public void SelectRoute(string name) { if (_route.Items.Contains(name)) _route.SelectedItem = name; }

    void Append(string text, Color color, Font? font = null)
    {
        _conv.SelectionStart = _conv.TextLength;
        _conv.SelectionLength = 0;
        _conv.SelectionColor = color;
        _conv.SelectionFont = font ?? Ui.Base;
        _conv.AppendText(text);
        _conv.ScrollToCaret();
    }

    /// <summary>モデルの応答欄を消す。読み取り専用の RichTextBox は SelectedText を書き換えられないので一時的に外す。</summary>
    void ClearAssistant()
    {
        if (_conv.TextLength <= _assistantStart) return;
        _conv.ReadOnly = false;
        _conv.Select(_assistantStart, _conv.TextLength - _assistantStart);
        _conv.SelectedText = "";
        _conv.ReadOnly = true;
    }

    /// <summary>画面確認用: 会話欄の文字。</summary>
    public string ConversationText => _conv.Text;

    void Log(string stage, string message, Color? color = null)
    {
        var item = new ListViewItem([stage, message]) { ForeColor = color ?? SystemColors.ControlText };
        _log.Items.Add(item);
        item.EnsureVisible();
    }

    public async Task SendAsync()
    {
        var text = _input.Text.Trim();
        if (text.Length == 0 || _cts is not null) return;
        _input.Clear();
        _log.Items.Clear();
        _thinking.Clear();
        _send.Enabled = false; _stop.Enabled = true;
        _cts = new CancellationTokenSource();

        Append("あなた\n", Ui.Accent, Ui.Bold);
        Append(text + "\n\n", SystemColors.ControlText);
        Append("モデル\n", Ui.Ok, Ui.Bold);
        _assistantStart = _conv.TextLength;

        var manual = _route.SelectedItem as string == Auto ? null : _route.SelectedItem as string;
        await _svc.RefreshLoadedAsync();
        var ui = SynchronizationContext.Current!;
        try
        {
            var outcome = await Task.Run(() => _svc.Pipeline.RunAsync(text, [.. _history], manual,
                e => ui.Post(_ => OnEvent(e), null), _cts.Token));
            ShowOutcome(text, outcome);
        }
        catch (Exception ex)
        {
            Log("例外", ex.Message, Ui.Bad);
        }
        finally
        {
            _cts.Dispose(); _cts = null;
            _send.Enabled = true; _stop.Enabled = false;
            _input.Focus();
        }
    }

    void OnEvent(PipelineEvent e)
    {
        switch (e)
        {
            case StageEvent s:
                var color = s.Stage switch { "再試行" or "予算" => Ui.Warn, "入力検査" or "出力検査" => Ui.Accent, _ => (Color?)null };
                Log(s.Stage, s.Message, color);
                break;
            case AttemptStarted a:
                // 再試行や予備経路に切り替わったら、途中まで出た文字を消してやり直す
                ClearAssistant();
                Log("呼び出し", $"{a.Profile.Name} ({a.Profile.ProviderId}:{a.Plan.Effective.Model}) {a.Attempt} 回目" +
                    $"  max_tokens={a.Plan.Effective.MaxTokens}" +
                    (a.Plan.Effective.Temperature is { } temp ? $" temperature={temp}" : "") +
                    (a.Plan.Effective.Effort is { } ef ? $" effort={ef}" : ""));
                break;
            case StreamText t:
                Append(t.Text, SystemColors.ControlText);
                break;
            case StreamThinking th:
                _thinking.AppendText(th.Text);
                break;
        }
    }

    void ShowOutcome(string userText, PipelineOutcome o)
    {
        // 表示は出力ガードレールを通した最終文で置き換える
        ClearAssistant();
        if (o.Outcome == "ok")
        {
            Append(o.Text + "\n\n", SystemColors.ControlText);
            _history.Add(new ChatTurn("user", o.SentInput));
            _history.Add(new ChatTurn("assistant", o.Text));
            var r = o.Result!;
            _metrics.Text = $"{o.Profile!.Name} / {r.ModelUsed}  入力 {r.InputTokens:N0}・出力 {r.OutputTokens:N0} トークン  " +
                $"初回 {(r.TimeToFirstTokenMs is { } f ? $"{f / 1000:0.0}s" : "-")}  全体 {r.TotalMs / 1000:0.0}s  " +
                $"{(r.TokensPerSecond is { } tps ? $"{tps:0.0} tok/s" : "")}  ${o.CostUsd:0.00000}";
            Log("結果", $"成功 ({o.Attempts} 回の呼び出し)", Ui.Ok);
        }
        else
        {
            var msg = o.Outcome switch { "blocked" => "送信しなかった", "cancelled" => "中止した", _ => "応答を得られなかった" };
            Append($"({msg})\n\n", Ui.Bad);
            Log("結果", msg, Ui.Bad);
            _metrics.Text = "";
        }
    }
}
