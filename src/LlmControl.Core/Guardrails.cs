using System.Text.RegularExpressions;

namespace LlmControl.Core;

public sealed record PiiFinding(string Kind, string Original, string Replacement);

/// <summary>
/// 個人情報らしき文字列を伏字にする。誤検知を減らすため、カード番号は Luhn、
/// マイナンバーはチェックデジットまで確かめてから伏せる。
/// </summary>
public static partial class PiiMasker
{
    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRx();

    // 0 始まりの日本の電話番号 (携帯・固定・フリーダイヤル)。ハイフンあり/なし
    [GeneratedRegex(@"(?<!\d)0\d{1,4}-?\d{1,4}-?\d{3,4}(?!\d)")]
    private static partial Regex PhoneRx();

    [GeneratedRegex(@"(?<!\d[ -]?)\d(?:[ -]?\d){12,18}(?![ -]?\d)")]
    private static partial Regex CardRx();

    [GeneratedRegex(@"(?<!\d[ -]?)\d{4}[ -]?\d{4}[ -]?\d{4}(?![ -]?\d)")]
    private static partial Regex MyNumberRx();

    [GeneratedRegex(@"\b(?:sk-ant-[A-Za-z0-9_\-]{10,}|sk-[A-Za-z0-9]{20,}|AKIA[0-9A-Z]{16}|ghp_[A-Za-z0-9]{30,})\b")]
    private static partial Regex SecretRx();

    public static (string masked, List<PiiFinding> findings) Mask(string text)
    {
        var findings = new List<PiiFinding>();
        string s = text;

        s = SecretRx().Replace(s, m => Add(findings, "APIキー", m.Value, "[APIキー]"));
        s = EmailRx().Replace(s, m => Add(findings, "メール", m.Value, "[メール]"));
        // マイナンバー (12 桁) はカードより先に判定する
        s = MyNumberRx().Replace(s, m =>
        {
            var digits = Digits(m.Value);
            return IsValidMyNumber(digits) ? Add(findings, "マイナンバー", m.Value, "[マイナンバー]") : m.Value;
        });
        s = CardRx().Replace(s, m =>
        {
            var digits = Digits(m.Value);
            return digits.Length is >= 13 and <= 19 && LuhnValid(digits)
                ? Add(findings, "カード番号", m.Value, "[カード番号]") : m.Value;
        });
        s = PhoneRx().Replace(s, m =>
        {
            var d = Digits(m.Value);
            return d.Length is 10 or 11 ? Add(findings, "電話番号", m.Value, "[電話番号]") : m.Value;
        });
        return (s, findings);
    }

    static string Add(List<PiiFinding> list, string kind, string original, string rep)
    {
        list.Add(new(kind, original, rep));
        return rep;
    }

    static string Digits(string s) => new(s.Where(char.IsAsciiDigit).ToArray());

    public static bool LuhnValid(string digits)
    {
        int sum = 0; bool dbl = false;
        for (int i = digits.Length - 1; i >= 0; i--)
        {
            int d = digits[i] - '0';
            if (dbl) { d *= 2; if (d > 9) d -= 9; }
            sum += d; dbl = !dbl;
        }
        return sum % 10 == 0;
    }

    /// <summary>個人番号のチェックデジット (総務省令の算式)。</summary>
    public static bool IsValidMyNumber(string digits)
    {
        if (digits.Length != 12 || !digits.All(char.IsAsciiDigit)) return false;
        int sum = 0;
        for (int n = 1; n <= 11; n++)
        {
            int p = digits[11 - n] - '0';
            int q = n <= 6 ? n + 1 : n - 5;
            sum += p * q;
        }
        int r = sum % 11;
        int check = r <= 1 ? 0 : 11 - r;
        return check == digits[11] - '0';
    }
}

public sealed class GuardrailPolicy
{
    public bool MaskPiiInInput { get; set; } = true;
    public bool MaskPiiInOutput { get; set; } = true;
    public int MaxInputChars { get; set; } = 20_000;
    /// <summary>含まれていたら送信自体を止める語。</summary>
    public List<string> BlockedTerms { get; set; } = ["社外秘パスワード"];
    /// <summary>含まれていたらクラウドへ出さず、ローカルモデルだけで処理する語。</summary>
    public List<string> LocalOnlyTerms { get; set; } = ["機密", "社外秘", "個人情報"];
    /// <summary>出力に含まれていたら警告を付ける語。</summary>
    public List<string> OutputWatchTerms { get; set; } = [];
}

public sealed record GuardrailVerdict(
    bool Blocked,
    string? BlockReason,
    bool ForceLocal,
    string? ForceLocalReason,
    string Text,
    IReadOnlyList<PiiFinding> Findings);

public static class Guardrails
{
    public static GuardrailVerdict CheckInput(string text, GuardrailPolicy p)
    {
        if (text.Length > p.MaxInputChars)
            return new(true, $"入力が {text.Length:N0} 文字で、上限 {p.MaxInputChars:N0} 文字を超えている", false, null, text, []);

        var hit = p.BlockedTerms.FirstOrDefault(t => t.Length > 0 && text.Contains(t, StringComparison.OrdinalIgnoreCase));
        if (hit is not null)
            return new(true, $"禁止語「{hit}」を含むため送信しない", false, null, text, []);

        var local = p.LocalOnlyTerms.FirstOrDefault(t => t.Length > 0 && text.Contains(t, StringComparison.OrdinalIgnoreCase));

        var findings = new List<PiiFinding>();
        var outText = text;
        if (p.MaskPiiInInput)
            (outText, findings) = PiiMasker.Mask(text);

        return new(false, null, local is not null, local is null ? null : $"「{local}」を含むためローカルモデルに限定", outText, findings);
    }

    public static (string text, List<string> warnings) CheckOutput(string text, GuardrailPolicy p)
    {
        var warnings = new List<string>();
        var outText = text;
        if (p.MaskPiiInOutput)
        {
            var (masked, f) = PiiMasker.Mask(text);
            if (f.Count > 0)
            {
                warnings.Add($"出力から個人情報らしき文字列を {f.Count} 件伏せた ({string.Join("・", f.Select(x => x.Kind).Distinct())})");
                outText = masked;
            }
        }
        foreach (var t in p.OutputWatchTerms.Where(t => t.Length > 0 && text.Contains(t, StringComparison.OrdinalIgnoreCase)))
            warnings.Add($"出力に監視語「{t}」が含まれる");
        return (outText, warnings);
    }
}
