using System.ComponentModel;

namespace LlmControl.App;

/// <summary>画面部品を短く書くための小道具。</summary>
static class Ui
{
    public static readonly Font Base = new("Yu Gothic UI", 10f);
    public static readonly Font Bold = new("Yu Gothic UI", 10f, FontStyle.Bold);
    public static readonly Font Title = new("Yu Gothic UI", 13f, FontStyle.Bold);
    public static readonly Font Mono = new("BIZ UDGothic", 10f);
    public static readonly Color Accent = Color.FromArgb(37, 99, 235);
    public static readonly Color Ok = Color.FromArgb(22, 128, 61);
    public static readonly Color Warn = Color.FromArgb(180, 83, 9);
    public static readonly Color Bad = Color.FromArgb(185, 28, 28);
    public static readonly Color Muted = Color.FromArgb(100, 116, 139);
    public static readonly Color Panel = Color.FromArgb(245, 247, 250);

    public static Label Label(string text, Font? font = null, Color? color = null) => new()
    {
        Text = text, AutoSize = true, Font = font ?? Base, ForeColor = color ?? SystemColors.ControlText, Margin = new Padding(3, 7, 3, 3),
    };

    public static Button Button(string text, EventHandler onClick, bool primary = false)
    {
        var b = new Button
        {
            Text = text, AutoSize = true, Font = Base, Padding = new Padding(8, 2, 8, 2), Margin = new Padding(3),
            FlatStyle = FlatStyle.System,
        };
        if (primary) b.Font = Bold;
        b.Click += onClick;
        return b;
    }

    public static FlowLayoutPanel Row(params Control[] controls)
    {
        var f = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = true, Padding = new Padding(4) };
        f.Controls.AddRange(controls);
        return f;
    }

    public static DataGridView Grid()
    {
        var g = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.DisplayedCells, BackgroundColor = Color.White,
            Font = Base, BorderStyle = BorderStyle.FixedSingle,
        };
        g.ColumnHeadersDefaultCellStyle.Font = Bold;
        g.EnableHeadersVisualStyles = false;
        g.ColumnHeadersDefaultCellStyle.BackColor = Panel;
        return g;
    }

    public static TextBox Multi(bool readOnly = false) => new()
    {
        Multiline = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = Base, ReadOnly = readOnly,
        BackColor = readOnly ? Color.White : SystemColors.Window,
    };

    public static NumericUpDown Num(decimal min, decimal max, decimal value, int decimals = 0, decimal inc = 1) => new()
    {
        Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), DecimalPlaces = decimals, Increment = inc, Width = 100, Font = Base,
    };

    public static void Error(IWin32Window owner, Exception ex) =>
        MessageBox.Show(owner, ex.Message, "エラー", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    public static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.00} GiB" : $"{bytes / (double)(1L << 20):0.0} MiB";
}

/// <summary>プロパティグリッドで「選択肢から選ぶ」文字列項目。</summary>
public class ChoiceConverter(Func<string[]> values) : StringConverter
{
    public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;
    public override bool GetStandardValuesExclusive(ITypeDescriptorContext? context) => false;
    public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context) => new(values());
}
