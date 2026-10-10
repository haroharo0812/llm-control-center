using System.ComponentModel;
using LlmControl.Core;

namespace LlmControl.App;

public sealed class ProviderChoices() : ChoiceConverter(() => ["lmstudio", "anthropic", "sim"]);
public sealed class EffortChoices() : ChoiceConverter(() => ["", "low", "medium", "high", "xhigh", "max"]);
public sealed class ModelChoices() : ChoiceConverter(() => [.. Known]) { public static List<string> Known { get; } = []; }

/// <summary>プロパティグリッドに出すための日本語の包み。中身は <see cref="ModelProfile"/> を直接書き換える。</summary>
public sealed class ProfileEditor(ModelProfile p)
{
    [Browsable(false)] public ModelProfile Profile => p;

    [Category("1 基本"), DisplayName("名前"), Description("ルーティングの行き先として使う名前")]
    public string Name { get => p.Name; set => p.Name = value.Trim(); }

    [Category("1 基本"), DisplayName("提供元"), Description("lmstudio = ローカル / anthropic = Claude / sim = シミュレーター")]
    [TypeConverter(typeof(ProviderChoices))]
    public string Provider { get => p.ProviderId; set => p.ProviderId = value.Trim(); }

    [Category("1 基本"), DisplayName("モデル"), Description("LM Studio はモデルキーか読み込み時の識別子。Claude は claude-opus-5-5 など")]
    [TypeConverter(typeof(ModelChoices))]
    public string Model { get => p.Model; set => p.Model = value.Trim(); }

    [Category("1 基本"), DisplayName("システムプロンプト"), Description("モデルの役割や口調の指示")]
    [Editor("System.ComponentModel.Design.MultilineStringEditor, System.Design", typeof(System.Drawing.Design.UITypeEditor))]
    public string System { get => p.System ?? ""; set => p.System = string.IsNullOrWhiteSpace(value) ? null : value; }

    [Category("2 生成"), DisplayName("temperature"), Description("ばらつき (0 = 毎回ほぼ同じ)。空欄 = モデル既定。新しい Claude には送られない")]
    public string Temperature { get => p.Temperature?.ToString() ?? ""; set => p.Temperature = ParseD(value); }

    [Category("2 生成"), DisplayName("top_p"), Description("上位何割の候補から選ぶか。空欄 = 既定")]
    public string TopP { get => p.TopP?.ToString() ?? ""; set => p.TopP = ParseD(value); }

    [Category("2 生成"), DisplayName("出力上限 (max_tokens)")]
    public int MaxTokens { get => p.MaxTokens; set => p.MaxTokens = value; }

    [Category("2 生成"), DisplayName("seed"), Description("同じ値なら同じ出力に近づく (ローカルのみ)。空欄 = なし")]
    public string Seed { get => p.Seed?.ToString() ?? ""; set => p.Seed = int.TryParse(value, out var v) ? v : null; }

    [Category("2 生成"), DisplayName("停止語"), Description("この文字列が出たら止める。カンマ区切り")]
    public string Stop
    {
        get => string.Join(",", p.StopSequences);
        set => p.StopSequences = [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries)];
    }

    [Category("3 Claude"), DisplayName("effort (思考の深さ)"), Description("low〜max。空欄 = モデル既定")]
    [TypeConverter(typeof(EffortChoices))]
    public string Effort { get => p.Effort ?? ""; set => p.Effort = string.IsNullOrWhiteSpace(value) ? null : value; }

    [Category("3 Claude"), DisplayName("思考の要約を表示")]
    public bool ShowThinking { get => p.ShowThinking; set => p.ShowThinking = value; }

    static double? ParseD(string s) =>
        double.TryParse(s, global::System.Globalization.NumberStyles.Float, global::System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
}
