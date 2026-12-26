using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using PortableKit.Analyzer;

namespace PortableKit.UI
{
    /// <summary>
    /// 左侧导航条。模仿参考设计：图标 + 文字 + 淡蓝选中态。
    /// </summary>
    public class SideNav : Panel
    {
        public event Action<int> Selected;

        class Item
        {
            public string Text;
            public string Glyph;
        }

        readonly List<Item> _items = new List<Item>();
        int _selected = 0;
        int _hover = -1;
        const int RowH = 44;
        const int PadTop = 96;

        public SideNav()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Theme.SidebarBg;
            Width = 208;

            _items.Add(new Item { Text = "分析", Glyph = "◈" });
            _items.Add(new Item { Text = "打包", Glyph = "▣" });
            _items.Add(new Item { Text = "日志", Glyph = "≡" });
            _items.Add(new Item { Text = "设置", Glyph = "⚙" });
        }

        public void Select(int i)
        {
            if (i < 0 || i >= _items.Count) return;
            if (_selected == i && _suppressEvent) return;
            _selected = i;
            Invalidate();
            if (Selected != null && !_suppressEvent) Selected(i);
        }

        bool _suppressEvent;

        /// <summary>
        /// 仅更新选中外观，不触发 Selected 事件。
        /// 供外部在"由代码切换页面"时调用，避免 Select→事件→再Select 的无限递归。
        /// </summary>
        public void SetSelectedQuiet(int i)
        {
            if (i < 0 || i >= _items.Count) return;
            _suppressEvent = true;
            try
            {
                _selected = i;
                Invalidate();
            }
            finally { _suppressEvent = false; }
        }

        public int SelectedIndex { get { return _selected; } }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int idx = HitTest(e.Y);
            if (idx != _hover) { _hover = idx; Invalidate(); }
            Cursor = idx >= 0 ? Cursors.Hand : Cursors.Default;
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) { _hover = -1; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            int idx = HitTest(e.Y);
            if (idx >= 0) Select(idx);
            base.OnMouseClick(e);
        }

        int HitTest(int y)
        {
            for (int i = 0; i < _items.Count; i++)
            {
                int top = PadTop + i * RowH;
                if (y >= top && y < top + RowH) return i;
            }
            return -1;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Theme.EnableSmoothing(g);

            using (var b = new SolidBrush(Theme.SidebarBg)) g.FillRectangle(b, ClientRectangle);

            // 右侧分隔线
            using (var p = new Pen(Theme.Border))
                g.DrawLine(p, Width - 1, 0, Width - 1, Height);

            // Logo
            var logoRect = new Rectangle(20, 24, 34, 34);
            Theme.FillRounded(g, logoRect, 9, Theme.Primary);
            using (var f = new Font("Segoe UI Symbol", 15f, FontStyle.Bold))
                TextRenderer.DrawText(g, "◈", f,
                    new Rectangle(logoRect.X, logoRect.Y - 1, logoRect.Width, logoRect.Height), Color.White,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            using (var f = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold))
                TextRenderer.DrawText(g, "便携工坊", f, new Point(62, 30), Theme.TextPrimary);

            // 菜单项
            for (int i = 0; i < _items.Count; i++)
            {
                var r = new Rectangle(12, PadTop + i * RowH, Width - 24, RowH - 6);
                bool sel = i == _selected;
                bool hov = i == _hover;

                if (sel) Theme.FillRounded(g, r, 9, Theme.PrimaryLight);
                else if (hov) Theme.FillRounded(g, r, 9, Color.FromArgb(244, 247, 252));

                Color fg = sel ? Theme.Primary : Theme.TextSecondary;
                using (var f = new Font("Microsoft YaHei UI", sel ? 10f : 9.5f, sel ? FontStyle.Bold : FontStyle.Regular))
                {
                    TextRenderer.DrawText(g, _items[i].Glyph, f,
                        new Rectangle(30, r.Y, 24, r.Height), fg,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
                    TextRenderer.DrawText(g, _items[i].Text, f,
                        new Rectangle(62, r.Y, r.Width - 70, r.Height), fg,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
                }
            }

            // 底部标识
            using (var f = Theme.FontSmall)
                TextRenderer.DrawText(g, "v1.0", f,
                    new Rectangle(24, Height - 36, Width - 48, 20), Theme.TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        }
    }

    /// <summary>
    /// 顶部标题栏（现在用于展示当前页标题与副标题）。
    /// </summary>
    public class PageHeader : Panel
    {
        public string Title = "";
        public string Subtitle = "";
        public string RightText = "";

        public PageHeader()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Height = 88;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Theme.EnableSmoothing(g);
            TextRenderer.DrawText(g, Title, Theme.FontTitle, new Point(0, 8), Theme.TextPrimary);
            if (!string.IsNullOrEmpty(Subtitle))
                TextRenderer.DrawText(g, Subtitle, Theme.FontBody, new Point(2, 48), Theme.TextSecondary);
            if (!string.IsNullOrEmpty(RightText))
                TextRenderer.DrawText(g, RightText, Theme.FontSmall,
                    new Rectangle(Width - 260, 14, 260, 22), Theme.TextMuted,
                    TextFormatFlags.Right);
        }
    }

    /// <summary>指标卡片：左上角小图标 + 标签，大数字，底部趋势。</summary>
    public class MetricCard : CardPanel
    {
        public string Label = "";
        public string Value = "—";
        public string Sub = "";
        public Color Accent = Theme.Primary;
        public string Glyph = "◈";
        public bool SubIsGood = true;

        public MetricCard()
        {
            Height = 104;
            Padding = new Padding(18, 14, 18, 14);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            Theme.EnableSmoothing(g);

            // 图标块
            var ic = new Rectangle(18, 16, 32, 32);
            using (var b = new SolidBrush(Lighten(Accent, 0.88f)))
                using (var p = Theme.RoundedRect(ic, 8)) g.FillPath(b, p);
            using (var f = new Font("Segoe UI Symbol", 12f, FontStyle.Bold))
                TextRenderer.DrawText(g, Glyph, f, ic, Accent,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            using (var f = Theme.FontSmall)
                TextRenderer.DrawText(g, Label, f, new Point(58, 22), Theme.TextSecondary);

            using (var f = new Font("Microsoft YaHei UI", 21f, FontStyle.Bold))
                TextRenderer.DrawText(g, Value, f, new Point(16, 46), Theme.TextPrimary);

            if (!string.IsNullOrEmpty(Sub))
                using (var f = Theme.FontSmall)
                    TextRenderer.DrawText(g, Sub, f, new Point(18, Height - 26),
                        SubIsGood ? Theme.Success : Theme.Danger);
        }

        static Color Lighten(Color c, float amount)
        {
            return Color.FromArgb(
                (int)(c.R + (255 - c.R) * amount),
                (int)(c.G + (255 - c.G) * amount),
                (int)(c.B + (255 - c.B) * amount));
        }
    }

    /// <summary>评分环形图。</summary>
    public class ScoreRing : Control
    {
        public int Score = 0;
        public string Caption = "";
        public bool HasScore = false;

        public ScoreRing()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Theme.EnableSmoothing(g);
            int size = Math.Min(Width, Height) - 16;
            if (size < 20) return;   // 尺寸过小时不画，避免异常
            var r = new Rectangle((Width - size) / 2, (Height - size) / 2, size, size);

            // 底环
            using (var bg = new Pen(Color.FromArgb(238, 242, 249), 11))
                g.DrawArc(bg, r, 0, 360);

            // 未分析（HasScore=false）时画灰色，不画进度；Score=0 是真实评分，画红环显示 0
            bool hasScore = HasScore;
            Color c = !hasScore ? Color.FromArgb(220, 227, 238)
                      : Score >= 78 ? Theme.Success
                      : Score >= 55 ? Theme.Warning
                      : Theme.Danger;

            if (hasScore)
            {
                float sweep = 360f * Math.Max(0, Math.Min(100, Score)) / 100f;
                using (var pen = new Pen(c, 11))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    g.DrawArc(pen, r, -90, sweep);
                }
            }

            string big = hasScore ? Score.ToString() : "—";
            using (var f = new Font("Microsoft YaHei UI", hasScore ? 21f : 18f, FontStyle.Bold))
                TextRenderer.DrawText(g, big, f,
                    new Rectangle(r.X, r.Y + 6, r.Width, r.Height - 12),
                    hasScore ? Theme.TextPrimary : Theme.TextMuted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            using (var f = Theme.FontSmall)
                TextRenderer.DrawText(g, Caption, f,
                    new Rectangle(0, r.Bottom - 4, Width, 18), Theme.TextMuted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.Top);
        }
    }
}
