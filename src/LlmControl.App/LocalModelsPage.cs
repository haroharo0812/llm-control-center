using LlmControl.Core;

namespace LlmControl.App;

/// <summary>LM Studio のサーバーとモデルの読み込みを操作する画面。</summary>
public sealed class LocalModelsPage : TabPage
{
    readonly AppServices _svc;
    readonly Label _server = Ui.Label("サーバー: 確認中…", Ui.Bold);
    readonly NumericUpDown _port = Ui.Num(1, 65535, 1234);
    readonly DataGridView _downloaded = Ui.Grid();
    readonly DataGridView _loaded = Ui.Grid();
    readonly NumericUpDown _ctx = Ui.Num(512, 1_048_576, 4096, inc: 1024);
    readonly ComboBox _gpu = new() { Width = 110, Font = Ui.Base, Text = "自動" };
    readonly NumericUpDown _ttl = Ui.Num(0, 86_400, 0, inc: 60);
    readonly NumericUpDown _parallel = Ui.Num(0, 16, 0);
    readonly TextBox _ident = new() { Width = 160, Font = Ui.Base, PlaceholderText = "(モデルキーのまま)" };
    readonly TextBox _out = Ui.Multi(readOnly: true);
    readonly List<Control> _busyControls = [];

    public LocalModelsPage(AppServices svc)
    {
        _svc = svc;
        Text = "ローカルモデル";
        Padding = new Padding(6);
        _gpu.Items.AddRange(["自動", "max", "off", "0.25", "0.5", "0.75"]);
        _out.Font = Ui.Mono;

        var start = Ui.Button("サーバー起動", async (_, _) => await Busy("サーバー起動", () => _svc.Lms.StartServerAsync((int)_port.Value, default)));
        var stop = Ui.Button("サーバー停止", async (_, _) => await Busy("サーバー停止", () => _svc.Lms.StopServerAsync(default)));
        var refresh = Ui.Button("最新の状態に更新", async (_, _) => await RefreshAsync(), primary: true);
        var estimate = Ui.Button("必要メモリを見積る", async (_, _) => await Busy("見積り", async () =>
        {
            var e = await _svc.Lms.EstimateAsync(SelectedKey(), Options(), default);
            return $"GPU {e.GpuGiB?.ToString("0.00") ?? "?"} GiB / 合計 {e.TotalGiB?.ToString("0.00") ?? "?"} GiB  → {(e.Fits ? "読み込める見込み" : "読み込めない可能性")}\n{e.Raw}";
        }, refreshAfter: false));
        var load = Ui.Button("この設定で読み込む", async (_, _) => await Busy("読み込み", () => _svc.Lms.LoadAsync(SelectedKey(), Options(), default)), primary: true);
        var unload = Ui.Button("選んだモデルを外す", async (_, _) =>
        {
            if (_loaded.CurrentRow?.Cells[0].Value is not string id) return;
            await Busy("取り外し", () => _svc.Lms.UnloadAsync(id, default));
        });
        var unloadAll = Ui.Button("すべて外す (メモリ解放)", async (_, _) => await Busy("全取り外し", () => _svc.Lms.UnloadAllAsync(default)));
        _busyControls.AddRange([start, stop, refresh, estimate, load, unload, unloadAll]);

        var top = Ui.Row(_server, Ui.Label("ポート"), _port, start, stop, refresh);

        var loadBox = new GroupBox { Text = "読み込み設定 (下の一覧で選んだモデルに適用)", Dock = DockStyle.Top, AutoSize = true, Font = Ui.Bold };
        var loadRow = Ui.Row(
            Ui.Label("コンテキスト長"), _ctx,
            Ui.Label("GPU オフロード"), _gpu,
            Ui.Label("未使用で自動解放(秒, 0=しない)"), _ttl,
            Ui.Label("同時実行(0=既定)"), _parallel,
            Ui.Label("識別子"), _ident);
        loadRow.Font = Ui.Base;
        var loadRow2 = Ui.Row(estimate, load);
        loadBox.Controls.Add(loadRow2);
        loadBox.Controls.Add(loadRow);

        var dlGroup = new GroupBox { Text = "ダウンロード済みモデル", Dock = DockStyle.Fill, Font = Ui.Bold };
        dlGroup.Controls.Add(_downloaded);
        var ldGroup = new GroupBox { Text = "読み込み済み (メモリ上)", Dock = DockStyle.Fill, Font = Ui.Bold };
        ldGroup.Controls.Add(_loaded);
        ldGroup.Controls.Add(Ui.Row(unload, unloadAll));
        var outGroup = new GroupBox { Text = "lms の出力", Dock = DockStyle.Fill, Font = Ui.Bold };
        outGroup.Controls.Add(_out);

        var grids = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        grids.RowStyles.Add(new RowStyle(SizeType.Percent, 35));
        grids.RowStyles.Add(new RowStyle(SizeType.Percent, 35));
        grids.RowStyles.Add(new RowStyle(SizeType.Percent, 30));
        grids.Controls.Add(dlGroup, 0, 0);
        grids.Controls.Add(ldGroup, 0, 1);
        grids.Controls.Add(outGroup, 0, 2);

        Controls.Add(grids);
        Controls.Add(loadBox);
        Controls.Add(top);

        _downloaded.SelectionChanged += (_, _) =>
        {
            if (_downloaded.CurrentRow?.Cells["最大長"].Value is int max) _ctx.Maximum = Math.Max(512, max);
        };
    }

    string SelectedKey() =>
        _downloaded.CurrentRow?.Cells[0].Value as string ?? throw new InvalidOperationException("ダウンロード済みモデルの一覧から 1 つ選ぶ");

    LoadOptions Options() => new(
        (int)_ctx.Value,
        _gpu.Text is "自動" or "" ? null : _gpu.Text,
        _ttl.Value > 0 ? (int)_ttl.Value : null,
        _parallel.Value > 0 ? (int)_parallel.Value : null,
        string.IsNullOrWhiteSpace(_ident.Text) ? null : _ident.Text.Trim());

    async Task Busy(string what, Func<Task<string>> action, bool refreshAfter = true)
    {
        foreach (var c in _busyControls) c.Enabled = false;
        UseWaitCursor = true;
        _out.AppendText($"[{DateTime.Now:HH:mm:ss}] {what} …\r\n");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var text = await Task.Run(action);
            _out.AppendText(text.Trim().Replace("\n", "\r\n") + $"\r\n({sw.Elapsed.TotalSeconds:0.0} 秒)\r\n\r\n");
        }
        catch (Exception ex)
        {
            _out.AppendText("失敗: " + ex.Message + "\r\n\r\n");
        }
        finally
        {
            foreach (var c in _busyControls) c.Enabled = true;
            UseWaitCursor = false;
        }
        if (refreshAfter) await RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        try
        {
            var (running, port) = await Task.Run(() => _svc.Lms.ServerStatusAsync(default));
            _server.Text = running ? $"サーバー: 起動中 (ポート {port})" : "サーバー: 停止中";
            _server.ForeColor = running ? Ui.Ok : Ui.Bad;
            if (port is { } p) _port.Value = p;

            var dl = await Task.Run(() => _svc.Lms.ListDownloadedAsync(default));
            var selected = _downloaded.CurrentRow?.Cells[0].Value as string;
            _downloaded.DataSource = dl.Select(m => new
            {
                モデルキー = m.ModelKey, 名前 = m.DisplayName, 種類 = m.Type, パラメーター = m.Params, 量子化 = m.Quant,
                サイズ = Ui.Size(m.SizeBytes), 最大長 = m.MaxContext, 画像 = m.Vision ? "○" : "", ツール = m.ToolUse ? "○" : "",
            }).ToList();
            foreach (DataGridViewRow r in _downloaded.Rows)
                if (r.Cells[0].Value as string == selected) _downloaded.CurrentCell = r.Cells[0];

            await _svc.RefreshLoadedAsync();
            _loaded.DataSource = _svc.Loaded.Select(m => new
            {
                識別子 = m.Identifier, モデルキー = m.ModelKey, コンテキスト長 = m.ContextLength, 状態 = m.Status,
                同時実行 = m.Parallel, サイズ = Ui.Size(m.SizeBytes), 自動解放 = m.TtlMs is { } t ? $"{t / 1000} 秒" : "しない",
            }).ToList();
            foreach (var key in _svc.Loaded.Select(l => l.Identifier).Concat(dl.Select(d => d.ModelKey)))
                if (!ModelChoices.Known.Contains(key)) ModelChoices.Known.Add(key);
        }
        catch (Exception ex)
        {
            _server.Text = "lms を実行できない: " + ex.Message;
            _server.ForeColor = Ui.Bad;
        }
    }
}
