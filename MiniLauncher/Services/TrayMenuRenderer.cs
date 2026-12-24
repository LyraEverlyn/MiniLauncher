using System.Drawing;
using System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;

namespace MiniLauncher.Services
{
    /// <summary>Draws the tray menu in the launcher's colors (Theme.xaml holds the same ones for the windows).</summary>
    internal sealed class TrayMenuRenderer : Forms.ToolStripRenderer
    {
        /// <summary>Tag of the item drawn as the red emergency button.</summary>
        public static readonly object Danger = new();

        private static readonly Color Panel = Color.FromArgb(0x2B, 0x1F, 0x4A);
        private static readonly Color Hover = Color.FromArgb(0x3D, 0x2D, 0x66);
        private static readonly Color Line = Color.FromArgb(0x4A, 0x3A, 0x75);
        private static readonly Color Accent = Color.FromArgb(0xFF, 0xD4, 0x3B);
        private static readonly Color Red = Color.FromArgb(0xA3, 0x20, 0x3C);
        private static readonly Color RedHover = Color.FromArgb(0xBD, 0x2B, 0x49);
        private static readonly Color Dimmed = Color.FromArgb(0x9A, 0x8C, 0xBD);

        // Padding is left alone: the menu keeps the room for its check marks there.
        public static Forms.ContextMenuStrip CreateMenu() => new()
        {
            Renderer = new TrayMenuRenderer(),
            BackColor = Panel,
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 9.75f),
        };

        /// <summary>A group title; it cannot be clicked.</summary>
        public static Forms.ToolStripItem Header(string text) => new Forms.ToolStripLabel(text)
        {
            ForeColor = Accent,
            Font = new Font("Segoe UI Semibold", 9f),
            Margin = new Forms.Padding(0, 4, 0, 2),
        };

        protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e) => e.Graphics.Clear(Panel);

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            bool danger = ReferenceEquals(e.Item.Tag, Danger);
            bool hot = e.Item.Selected && e.Item.Enabled;
            if (!danger && !hot) return;
            using var brush = new SolidBrush(danger ? (hot ? RedHover : Red) : Hover);
            e.Graphics.FillRectangle(brush, new Rectangle(2, 0, e.Item.Width - 4, e.Item.Height));
        }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e) =>
            Forms.TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle,
                e.Item.Enabled ? e.Item.ForeColor : Dimmed, e.TextFormat);

        protected override void OnRenderItemCheck(Forms.ToolStripItemImageRenderEventArgs e)
        {
            // At high DPI e.ImageRectangle is wider than the room left of the text and starts outside the menu, so
            // center the mark in that room instead.
            int room = e.ToolStrip is { Padding.Left: > 0 } strip ? strip.Padding.Left : e.ImageRectangle.Right;
            float size = Math.Min(room, e.Item.Height) * 0.6f;
            var box = new RectangleF((room - size) / 2f, (e.Item.Height - size) / 2f, size, size);
            float unit = size / 14f;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = new Pen(e.Item.Enabled ? Accent : Dimmed, 2f * unit)
            {
                StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round,
            };
            e.Graphics.DrawLines(pen,
            [
                new PointF(box.X + 2.5f * unit, box.Y + 7.5f * unit),
                new PointF(box.X + 5.5f * unit, box.Y + 10.5f * unit),
                new PointF(box.X + 11.5f * unit, box.Y + 3.5f * unit),
            ]);
        }

        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new Pen(Line);
            int y = e.Item.Height / 2;
            e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
        }
    }
}
