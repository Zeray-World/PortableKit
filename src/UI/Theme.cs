using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace PortableKit.UI
{
    /// <summary>
    /// 视觉主题。对齐参考设计的浅色系：白卡片 + 淡灰底 + 蓝色强调。
    /// 所有颜色集中在这里，改主题只改这一个文件。
    /// </summary>
    public static class Theme
    {
        // 底色
        public static Color Bg = Color.FromArgb(246, 248, 251);
        public static Color CardBg = Color.White;
        public static Color SidebarBg = Color.FromArgb(252, 253, 255);
        public static Color Border = Color.FromArgb(232, 236, 244);

        // 文字
        public static Color TextPrimary = Color.FromArgb(24, 31, 48);
        public static Color TextSecondary = Color.FromArgb(112, 122, 143);
        public static Color TextMuted = Color.FromArgb(160, 170, 188);

        // 主色
        public static Color Primary = Color.FromArgb(59, 118, 246);
        public static Color PrimaryHover = Color.FromArgb(42, 100, 226);
        public static Color PrimaryLight = Color.FromArgb(235, 242, 255);

        // 状态色
        public static Color Success = Color.FromArgb(34, 174, 106);
        public static Color SuccessLight = Color.FromArgb(232, 248, 240);
        public static Color Warning = Color.FromArgb(240, 158, 40);
        public static Color WarningLight = Color.FromArgb(255, 247, 235);
        public static Color Danger = Color.FromArgb(233, 74, 74);
        public static Color DangerLight = Color.FromArgb(254, 238, 238);
        public static Color Info = Color.FromArgb(120, 100, 240);
        public static Color InfoLight = Color.FromArgb(243, 240, 255);

        public static Font FontTitle = new Font("Microsoft YaHei UI", 20f, FontStyle.Bold);
        public static Font FontH2 = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold);
        public static Font FontH3 = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
        public static Font FontBody = new Font("Microsoft YaHei UI", 9.5f);
        public static Font FontSmall = new Font("Microsoft YaHei UI", 8.5f);
        public static Font FontMetric = new Font("Microsoft YaHei UI", 26f, FontStyle.Bold);
        public static Font FontMono = new Font("Consolas", 9f);

        public static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            if (r.Width <= 0 || r.Height <= 0)
            {
                path.AddRectangle(new Rectangle(0, 0, Math.Max(1, r.Width), Math.Max(1, r.Height)));
                return path;
            }

            // 半径必须同时小于宽和高的一半，否则 AddArc 会抛"参数无效"
            int maxR = Math.Min(r.Width, r.Height) / 2;
            int d = Math.Min(radius, maxR) * 2;
            if (d <= 1)
            {
                path.AddRectangle(r);
                return path;
            }

            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static void FillRounded(Graphics g, Rectangle r, int radius, Color color)
        {
            using (var p = RoundedRect(r, radius))
            using (var b = new SolidBrush(color))
                g.FillPath(b, p);
        }

        public static void DrawRoundedBorder(Graphics g, Rectangle r, int radius, Color color, float width = 1f)
        {
            using (var p = RoundedRect(r, radius))
            using (var pen = new Pen(color, width))
                g.DrawPath(pen, p);
        }

        public static void EnableSmoothing(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        }
    }

    /// <summary>圆角白卡片容器。用 Paint 事件画背景，不用重写 OnPaint，避免干扰子控件布局。</summary>
    public class CardPanel : Panel
    {
        public int Radius = 12;
        public Color FillColor = Theme.CardBg;
        public Color BorderColor = Theme.Border;
        public bool ShowBorder = true;

        public CardPanel()
        {
            // 注意：不要开 UserPaint —— 它会让背景绘制覆盖子控件。
            // 只开双缓冲 + 透明支持，背景由 Paint 事件画在子控件之下。
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Theme.CardBg;
            DoubleBuffered = true;

            Paint += (s, e) =>
            {
                var g = e.Graphics;
                Theme.EnableSmoothing(g);
                var r = new Rectangle(0, 0, Width - 1, Height - 1);
                Theme.FillRounded(g, r, Radius, FillColor);
                if (ShowBorder) Theme.DrawRoundedBorder(g, r, Radius, BorderColor);
            };
        }
    }

    /// <summary>圆角按钮。</summary>
    public class RoundedButton : Button
    {
        public int Radius = 8;
        public Color NormalColor = Theme.Primary;
        public Color HoverColor = Theme.PrimaryHover;
        public Color TextColor = Color.White;
        public bool Outline = false;

        bool _hover, _down;

        public RoundedButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = Color.Transparent;
            ForeColor = TextColor;
            Font = Theme.FontBody;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Theme.EnableSmoothing(g);
            var r = new Rectangle(0, 0, Width - 1, Height - 1);

            Color fill, text;
            if (Outline)
            {
                fill = _hover ? Theme.PrimaryLight : Color.White;
                text = Theme.Primary;
                Theme.DrawRoundedBorder(g, r, Radius, Theme.Primary);
            }
            else
            {
                fill = !Enabled ? Color.FromArgb(205, 212, 224) : (_down ? HoverColor : (_hover ? HoverColor : NormalColor));
                text = TextColor;
            }

            Theme.FillRounded(g, r, Radius, fill);

            TextRenderer.DrawText(g, Text, Font, r, text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    /// <summary>带颜色条目的徽标（严重度/状态）。</summary>
    public class Pill : Control
    {
        public Color FillColor = Theme.PrimaryLight;
        public Color ForeColorCustom = Theme.Primary;
        public int Radius = 9;

        public Pill()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Font = Theme.FontSmall;
            Height = 22;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Theme.EnableSmoothing(g);
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            if (r.Width <= 1 || r.Height <= 1) return;

            // 半径不超过高度的一半，避免尺寸被压缩时 AddArc 抛"参数无效"
            int radius = Math.Min(Radius, Math.Min(r.Width, r.Height) / 2);
            Theme.FillRounded(g, r, radius, FillColor);
            TextRenderer.DrawText(g, Text, Font, r, ForeColorCustom,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }
}
