using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace HomeAvServer;

/// <summary>
/// 桌面端统一视觉主题（纯外观层）。
/// 只改颜色 / 按钮 / 标签页 / 菜单 / 标题栏等观感，不触碰布局、事件与任何业务逻辑。
/// 调用 <see cref="Apply"/> 后，运行时动态加入的控件（PlayCard、AvItem、搜索卡片等）
/// 会经 <see cref="Control.ControlAdded"/> 自动继承主题。
/// 调色板与 web-ui 门户的设计令牌保持一致（暗色 + 品牌粉）。
/// </summary>
public static partial class UiTheme
{
    // ── 调色板（纯外观常量，勿改逻辑引用）────────────────────────
    public static readonly Color Window       = Color.FromArgb(0x0E, 0x11, 0x17); // 窗体/标签页头
    public static readonly Color Page         = Color.FromArgb(0x11, 0x16, 0x1E); // 页面内容
    public static readonly Color Card         = Color.FromArgb(0x18, 0x1E, 0x28); // 卡片/按钮/升高面
    public static readonly Color CardHover    = Color.FromArgb(0x22, 0x2A, 0x38); // 悬停面
    public static readonly Color Input        = Color.FromArgb(0x0A, 0x0D, 0x13); // 输入框
    public static readonly Color Accent       = Color.FromArgb(0xF4, 0x54, 0x8C); // 品牌粉
    public static readonly Color AccentDark   = Color.FromArgb(0x4A, 0x1E, 0x32); // 深粉（繁忙/按下提示）
    public static readonly Color Text         = Color.FromArgb(0xE8, 0xEC, 0xF2);
    public static readonly Color Muted        = Color.FromArgb(0x8E, 0x96, 0xA4);
    public static readonly Color Border       = Color.FromArgb(0x26, 0x2F, 0x3E);
    public static readonly Color BorderStrong = Color.FromArgb(0x3A, 0x44, 0x56);
    public static readonly Color RowGreen     = Color.FromArgb(0x1A, 0x37, 0x24); // 列表「已播放」行（深绿）
    public static readonly Color NodeGreen    = Color.FromArgb(0x14, 0x30, 0x1F); // 树节点「待改名」（深绿）

    private static readonly HashSet<Form> HookedForms = new();
    private static readonly HashSet<TabControl> HookedTabs = new();
    private static readonly HashSet<ListView> HookedLists = new();
    private static readonly HashSet<TreeView> HookedTrees = new();
    private static readonly HashSet<ComboBox> HookedCombos = new();

    /// <summary>给窗体及其全部（含未来动态加入的）控件应用主题。</summary>
    public static void Apply(Form form)
    {
        try
        {
            if (form == null) return;
            form.BackColor = Window;
            form.ForeColor = Text;

            if (HookedForms.Add(form))
            {
                form.ControlAdded += (s, e) => ThemeSubtree(e.Control);
                form.HandleCreated += (s, e) => TryDarkTitleBar(form);
            }
            ThemeSubtree(form);
        }
        catch
        {
            // 主题纯装饰，任何失败都不影响程序运行
        }
    }

    /// <summary>给右键菜单 / 菜单条上色（非窗体控件的 ContextMenuStrip 需手动调用）。</summary>
    public static void ThemeMenu(ToolStrip menu)
    {
        if (menu == null) return;
        try
        {
            menu.BackColor = Card;
            menu.ForeColor = Text;
            menu.Renderer = new UiMenuRenderer();
        }
        catch
        {
            // ignore
        }
    }

    private static void ThemeSubtree(Control root)
    {
        try
        {
            ThemeNode(root, null);
            foreach (Control child in root.Controls) ThemeSubtree(child);
        }
        catch
        {
            // ignore
        }
    }

    private static void ThemeNode(Control c, Control parent)
    {
        switch (c)
        {
            case TabControl tc:
                tc.BackColor = Window;
                EnableDoubleBuffered(tc);
                AttachTabDraw(tc);
                break;

            case TabPage tp:
                tp.BackColor = Page;
                tp.ForeColor = Text;
                break;

            case Button b:
                ThemeButton(b);
                break;

            case TextBox tb:
                tb.BackColor = Input;
                tb.ForeColor = Text;
                if (tb.BorderStyle == BorderStyle.Fixed3D) tb.BorderStyle = BorderStyle.FixedSingle;
                break;

            case ComboBox cmb:
                ThemeCombo(cmb);
                break;

            case CheckBox cb:
                cb.BackColor = parent?.BackColor ?? Window;
                cb.ForeColor = Text;
                break;

            case RadioButton rb:
                rb.BackColor = parent?.BackColor ?? Window;
                rb.ForeColor = Text;
                break;

            case ProgressBar pb:
                pb.BackColor = Input;
                pb.ForeColor = Accent;
                pb.Style = ProgressBarStyle.Continuous;
                break;

            case ListView lv:
                ThemeListView(lv);
                break;

            case ListBox lb:
                lb.BackColor = Input;
                lb.ForeColor = Text;
                break;

            case TreeView tv:
                ThemeTreeView(tv);
                break;

            case Label lbl:
                lbl.ForeColor = Text;
                break;

            case ToolStrip ts:
                ThemeMenu(ts);
                break;

            case GroupBox gb:
                gb.BackColor = Page;
                gb.ForeColor = Text;
                break;

            case UserControl uc:
                uc.BackColor = Card; // PlayCard / AvItem 卡片
                break;

            case SplitContainer sc:
                sc.BackColor = Page;
                break;

            case Panel p:
                p.BackColor = Page;
                break;
        }

        // 任意控件上挂的右键菜单也一并上色
        if (c.ContextMenuStrip != null) ThemeMenu(c.ContextMenuStrip);
    }

    private static void ThemeButton(Button b)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.UseVisualStyleBackColor = false;
        b.BackColor = Card;
        b.ForeColor = Text;
        var fa = b.FlatAppearance;
        fa.BorderSize = 1;
        fa.BorderColor = Border;
        fa.MouseOverBackColor = CardHover;
        fa.MouseDownBackColor = Input;

        // 悬停时描边转品牌粉（纯观感）
        b.MouseEnter -= OnButtonMouseEnter;
        b.MouseLeave -= OnButtonMouseLeave;
        b.MouseEnter += OnButtonMouseEnter;
        b.MouseLeave += OnButtonMouseLeave;
    }

    private static void OnButtonMouseEnter(object sender, EventArgs e)
    {
        if (sender is Button btn && btn.FlatAppearance.BorderColor != Accent)
        {
            btn.FlatAppearance.BorderColor = Accent;
        }
    }

    private static void OnButtonMouseLeave(object sender, EventArgs e)
    {
        if (sender is Button btn && btn.FlatAppearance.BorderColor != Border)
        {
            btn.FlatAppearance.BorderColor = Border;
        }
    }

    // ── ReadOnly 文本框：WinForms 在 ReadOnly 时 BackColor getter 强制返回浅灰
    //    （SystemColors.Control），主题层设色无效。子类把 getter 拉回实际设定值。 ────
    public sealed class ReadOnlyTextBox : TextBox
    {
        private Color _storedBack = Color.Empty;

        public override Color BackColor
        {
            get => _storedBack.IsEmpty ? base.BackColor : _storedBack;
            set { _storedBack = value; base.BackColor = value; }
        }
    }

    // ── ListView（Details）自绘：暗色列头 + 暗色行 + 选中态；已播绿行映射为深绿 ──
    private const TextFormatFlags RowFlags =
        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
    private const TextFormatFlags RowRightFlags =
        TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;

    private static void ThemeListView(ListView lv)
    {
        lv.BackColor = Input;
        lv.ForeColor = Text;
        lv.BorderStyle = BorderStyle.FixedSingle;
        if (!HookedLists.Add(lv)) return;
        EnableDoubleBuffered(lv);
        lv.OwnerDraw = true;
        lv.DrawColumnHeader += OnListDrawHeader;
        lv.DrawItem += OnListDrawItem;
        lv.DrawSubItem += OnListDrawSubItem;
    }

    private static TextFormatFlags RowAlign(string header) =>
        header is "Size" or "Played" or "Date" ? RowRightFlags : RowFlags;

    private static void OnListDrawHeader(object sender, DrawListViewColumnHeaderEventArgs e)
    {
        using (var bg = new SolidBrush(Window)) e.Graphics.FillRectangle(bg, e.Bounds);
        using (var pen = new Pen(Border))
        {
            e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            e.Graphics.DrawLine(pen, e.Bounds.Right - 1, e.Bounds.Y + 3, e.Bounds.Right - 1, e.Bounds.Bottom - 4);
        }
        TextRenderer.DrawText(e.Graphics, e.Header?.Text ?? "", e.Font,
            Rectangle.Inflate(e.Bounds, -10, 0), Muted, RowAlign(e.Header?.Text));
    }

    private static void OnListDrawItem(object sender, DrawListViewItemEventArgs e)
    {
        var selected = e.Item?.Selected == true;
        var bg = selected
            ? AccentDark
            : (e.Item != null && IsLightHighlight(e.Item.BackColor) ? RowGreen : Input);
        using (var b = new SolidBrush(bg)) e.Graphics.FillRectangle(b, e.Bounds);
        if (selected)
        {
            using var pen = new Pen(BorderStrong);
            e.Graphics.DrawRectangle(pen, e.Bounds.X, e.Bounds.Y, e.Bounds.Width - 1, e.Bounds.Height - 1);
        }
    }

    private static void OnListDrawSubItem(object sender, DrawListViewSubItemEventArgs e)
    {
        var lv = (ListView)sender;
        var column = e.ColumnIndex >= 0 && e.ColumnIndex < lv.Columns.Count ? lv.Columns[e.ColumnIndex] : null;
        var txt = e.SubItem?.Text ?? "";
        TextRenderer.DrawText(e.Graphics, txt, e.SubItem?.Font ?? lv.Font, e.Bounds, Text,
            RowAlign(column?.Text));
        if (e.ColumnIndex > 0)
        {
            using var pen = new Pen(e.Item?.Selected == true ? BorderStrong : Border);
            e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Y + 2, e.Bounds.Left, e.Bounds.Bottom - 2);
        }
    }

    /// <summary>识别业务里的高亮哨兵色（已播放 = LightGreen），绘制层映射为暗色深绿。</summary>
    private static bool IsLightHighlight(Color c) => c.ToArgb() == Color.LightGreen.ToArgb();

    // ── ComboBox 下拉列表自绘：原生下拉区不跟随 BackColor，需接管绘制 ──────────
    private static void ThemeCombo(ComboBox cmb)
    {
        cmb.BackColor = Input;
        cmb.ForeColor = Text;
        cmb.FlatStyle = FlatStyle.Flat;
        if (!HookedCombos.Add(cmb)) return;
        cmb.DrawMode = DrawMode.OwnerDrawFixed;
        cmb.DrawItem += OnComboDrawItem;
    }

    private static void OnComboDrawItem(object sender, DrawItemEventArgs e)
    {
        var cmb = (ComboBox)sender;
        if (e.Index < 0) return;
        var selected = (e.State & DrawItemState.Selected) != 0;
        using (var b = new SolidBrush(selected ? AccentDark : Input)) e.Graphics.FillRectangle(b, e.Bounds);
        var txt = e.Index < cmb.Items.Count ? cmb.Items[e.Index]?.ToString() ?? "" : "";
        TextRenderer.DrawText(e.Graphics, txt, e.Font, e.Bounds, Text, RowFlags);
    }

    // ── TreeView 节点色块自绘：业务直接把 Color.Green / Color.White 写进 Node.BackColor，
    //    绘制层改映射为暗色，语义（改名 vs 重置）不变、业务逻辑零改动 ──────────
    private static void ThemeTreeView(TreeView tv)
    {
        tv.BackColor = Input;
        tv.ForeColor = Text;
        tv.LineColor = BorderStrong;
        if (!HookedTrees.Add(tv)) return;
        EnableDoubleBuffered(tv);
        tv.DrawMode = TreeViewDrawMode.OwnerDrawText;
        tv.DrawNode += OnTreeDrawNode;
    }

    private static void OnTreeDrawNode(object sender, DrawTreeNodeEventArgs e)
    {
        var tree = (TreeView)sender;
        var back = e.Node?.BackColor ?? Color.Empty;
        Color? mapped = back.ToArgb() switch
        {
            var v when v == Color.Green.ToArgb() => NodeGreen,
            var v when v == Color.White.ToArgb() => Input,
            _ => null
        };

        if (mapped == null)
        {
            e.DrawDefault = true;
            return;
        }

        var bounds = e.Bounds;
        using (var b = new SolidBrush(mapped.Value)) e.Graphics.FillRectangle(b, bounds);
        var selected = (e.State & TreeNodeStates.Selected) != 0;
        TextRenderer.DrawText(e.Graphics, e.Node.Text, tree.Font, bounds,
            selected ? Text : tree.ForeColor, RowFlags);
        if (selected)
        {
            using var pen = new Pen(BorderStrong);
            e.Graphics.DrawRectangle(pen, bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);
        }
    }

    private static void EnableDoubleBuffered(Control c)
    {
        var prop = typeof(Control).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic);
        if (prop?.SetMethod != null) prop.SetValue(c, true);
    }

    // ── 标签页：自绘「胶囊 + accent 指示条」 ─────────────────────

    private static void AttachTabDraw(TabControl tc)
    {
        tc.DrawMode = TabDrawMode.OwnerDrawFixed;
        if (HookedTabs.Add(tc))
        {
            tc.DrawItem += OnTabDrawItem;
        }
    }

    private static void OnTabDrawItem(object sender, DrawItemEventArgs e)
    {
        var tc = (TabControl)sender;
        var rect = e.Bounds;
        using (var strip = new SolidBrush(Window))
        {
            e.Graphics.FillRectangle(strip, rect);
        }
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

        var text = tc.TabPages[e.Index].Text;
        var selected = e.Index == tc.SelectedIndex;

        if (selected)
        {
            var pill = new Rectangle(rect.X + 3, rect.Y + 5, rect.Width - 6, rect.Height - 10);
            using (var path = RoundedRect(pill, 8))
            {
                using (var fill = new SolidBrush(Card)) e.Graphics.FillPath(fill, path);
                using (var pen = new Pen(Border)) e.Graphics.DrawPath(pen, path);
            }

            var bar = new Rectangle(pill.X + 16, pill.Bottom - 5, pill.Width - 32, 2);
            using (var accent = new SolidBrush(Accent)) e.Graphics.FillRectangle(accent, bar);

            TextRenderer.DrawText(e.Graphics, text, tc.Font, pill, Accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
        else
        {
            TextRenderer.DrawText(e.Graphics, text, tc.Font, rect, Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }

        using (var pen = new Pen(Border))
        {
            e.Graphics.DrawLine(pen, rect.Left, rect.Bottom - 1, rect.Right, rect.Bottom - 1);
        }
    }

    private static GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    // ── 深色标题栏（Windows 10+，失败则静默保持系统标题栏） ───────

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int cbSize);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    private static void TryDarkTitleBar(Form form)
    {
        try
        {
            if (!form.IsHandleCreated) return;
            int on = 1;
            DwmSetWindowAttribute(form.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int));
        }
        catch
        {
            // 旧系统不支持 → 保持默认标题栏
        }
    }

    // ── 深色菜单渲染 ─────────────────────────────────────────

    private sealed class UiMenuRenderer : ToolStripProfessionalRenderer
    {
        public UiMenuRenderer() : base(new UiColorTable()) { }
    }

    private sealed class UiColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Card;
        public override Color ImageMarginGradientBegin => Card;
        public override Color ImageMarginGradientMiddle => Card;
        public override Color ImageMarginGradientEnd => Card;
        public override Color MenuStripGradientBegin => Window;
        public override Color MenuStripGradientEnd => Window;
        public override Color MenuItemSelected => CardHover;
        public override Color MenuItemBorder => Border;
        public override Color MenuItemSelectedGradientBegin => CardHover;
        public override Color MenuItemSelectedGradientEnd => CardHover;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Border;
    }
}