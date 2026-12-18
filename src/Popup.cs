using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CodexUsageOverlay
{
    internal static class Card
    {
        internal const int Margin = 6;
        private const int Width = 174, Height = 74;
        private const float TextSize = 13f;
        private static readonly string[] Labels = { "今日", "累计", "速率" };
        private static readonly Color Background = Color.FromArgb(43, 42, 40);

        // Let a long counter widen the card instead of shrinking a single row.
        private static int BodyWidth(Totals value)
        {
            if (value == null) return Width;
            int length = Math.Max(value.Caption(true).Length, value.Caption(false).Length);
            return Width + Math.Max(0, length - 13) * 8;
        }
        internal static int ViewDpi(Rectangle button, int windowDpi)
        {
            // The desktop app supports page zoom in addition to the monitor DPI.
            int byButton = (int)Math.Round(button.Width * 96.0 / 36);
            return Math.Max(windowDpi * 3 / 4, Math.Min(windowDpi * 3 / 2, byButton));
        }
        internal static Rectangle Place(Rectangle button, Rectangle work, int dpi, Totals value = null)
        {
            int width = CodexWindow.Scale(BodyWidth(value) + 2 * Margin, dpi);
            int height = CodexWindow.Scale(Height + 2 * Margin, dpi);
            int center = button.Left + button.Width / 2;
            // Reserve the original one-line quota tooltip and a small gap.
            int y = button.Top - CodexWindow.Scale(32, dpi) - height;
            if (y < work.Top)
                y = button.Bottom + CodexWindow.Scale(32, dpi);
            return CodexWindow.KeepOnScreen(new Rectangle(center - width / 2, y, width, height), work);
        }

        private static GraphicsPath Rounded(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = radius * 2;
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // GDI+ aligns character advances. The visible edges of k and s can differ by a pixel.
        private static int UnitEdge(Bitmap image, RectangleF cell, int dpi)
        {
            float scale = dpi / 96f;
            int top = (int)(cell.Top * scale), bottom = (int)(cell.Bottom * scale);
            for (int x = (int)((cell.Right + 2) * scale); x >= (cell.Right - 6) * scale; x--)
                for (int y = top; y < bottom; y++)
                    if (image.GetPixel(x, y).R >= 115) return x;
            return -1;
        }

        internal static Bitmap Draw(Totals value, int dpi, bool failed)
        {
            int width = BodyWidth(value);
            int w = CodexWindow.Scale(width + 2 * Margin, dpi);
            int h = CodexWindow.Scale(Height + 2 * Margin, dpi);
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                g.ScaleTransform(dpi / 96f, dpi / 96f);
                RectangleF body = new RectangleF(Margin, Margin, width, Height);
                for (int i = 5; i >= 1; i--)
                {
                    var r = body;
                    r.Inflate(i, i);
                    r.Offset(0, 1);
                    using (var path = Rounded(r, 11 + i))
                    using (var shadow = new SolidBrush(Color.FromArgb(4 + (5 - i) * 3, 0, 0, 0)))
                        g.FillPath(shadow, path);
                }
                using (var path = Rounded(body, 11))
                using (var fill = new SolidBrush(Background))
                using (var edge = new Pen(Color.FromArgb(64, 62, 59), .67f))
                {
                    g.FillPath(fill, path);
                    g.DrawPath(edge, path);
                }
                // With this face GDI+ rounds 13px Han glyphs down at 150% scaling.
                // A small optical adjustment keeps their ink height at the native tooltip's 19px.
                using (var font = new Font("Noto Sans SC", TextSize, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var label = new Font(font.FontFamily, TextSize + .1f, font.Style, GraphicsUnit.Pixel))
                using (var ink = new SolidBrush(Color.FromArgb(224, 221, 215)))
                using (var align = new StringFormat(StringFormat.GenericTypographic))
                {
                    align.FormatFlags |= StringFormatFlags.NoWrap;
                    align.LineAlignment = StringAlignment.Center;
                    if (value == null || failed)
                    {
                        align.Alignment = StringAlignment.Center;
                        g.DrawString(failed ? "暂时无法读取用量" : "正在统计本机用量…", font, ink, body, align);
                    }
                    else
                    {
                        int right = -1;
                        for (int i = 0; i < Labels.Length; i++)
                        {
                            float y = Margin + 6.1f + 20 * i;
                            align.Alignment = StringAlignment.Near;
                            g.DrawString(Labels[i], label, ink,
                                new RectangleF(Margin + 12, y + .3f, 32, 20), align);
                            align.Alignment = StringAlignment.Far;
                            string text = i == 2 ? value.RateCaption() : value.Caption(i == 0) + " tok";
                            var cell = new RectangleF(Margin + 42, y, width - 54, 20);
                            g.DrawString(text, font, ink, cell, align);
                            int end = UnitEdge(bmp, cell, dpi);
                            if (i == 0) right = end;
                            if (end >= 0 && right >= 0 && end != right)
                            {
                                using (var erase = new SolidBrush(Background))
                                    g.FillRectangle(erase, cell.X - 2, cell.Y, cell.Width + 4, cell.Height);
                                cell.X += (right - end) * 96f / dpi;
                                g.DrawString(text, font, ink, cell, align);
                            }
                        }
                    }
                }
            }
            return bmp;
        }
    }

    // Per-pixel transparency and hit-test transparency are independent. Both matter:
    // the card must not take focus or dismiss the app's own tooltip.
    internal sealed class Popup : NativeWindow, IDisposable
    {
        internal const int Styles = 0x08000000 | 0x00080000 | 0x00000020 | 0x00000080;
        private Rectangle last;
        private Totals previous;
        private bool previousFailed;
        internal bool Shown { get; private set; }

        internal Popup(IntPtr owner)
        {
            // For WS_POPUP, Parent is the owner HWND. An unowned non-activating
            // window launched by Task Scheduler can end up behind the foreground app.
            CreateHandle(new CreateParams { Caption = "Codex Token Hover", ExStyle = Styles,
                Parent = owner, Style = unchecked((int)0x80000000) });
        }

        internal void Present(Rectangle where, int dpi, Totals value, bool failed)
        {
            if (Shown && where == last && value == previous && failed == previousFailed) return;
            using (var image = Card.Draw(value, dpi, failed)) Paint(where.Location, image);
            const int showWithoutActivateOrReorder = 0x0040 | 0x0010 | 0x0004 | 0x0002 | 0x0001 | 0x0200;
            if (!Shown && !SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, showWithoutActivateOrReorder))
                throw new Win32Exception();
            Shown = true;
            last = where;
            previous = value;
            previousFailed = failed;
        }

        internal void Paint(Point target, Bitmap image)
        {
            var source = Point.Empty;
            var sz = image.Size;
            var blend = new Blend { Op = 0, Alpha = 255, Format = 1 };
            IntPtr mem = CreateCompatibleDC(IntPtr.Zero);
            if (mem == IntPtr.Zero) throw new Win32Exception();
            IntPtr bitmap = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                bitmap = image.GetHbitmap(Color.FromArgb(0));
                old = SelectObject(mem, bitmap);
                if (!UpdateLayeredWindow(Handle, IntPtr.Zero, ref target, ref sz, mem, ref source, 0, ref blend, 2))
                    throw new Win32Exception();
            }
            finally
            {
                if (old != IntPtr.Zero) SelectObject(mem, old);
                if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
                DeleteDC(mem);
            }
        }
        internal void Hide()
        {
            if (Shown && Handle != IntPtr.Zero) ShowWindow(Handle, 0);
            Shown = false;
        }
        public void Dispose() { Hide(); if (Handle != IntPtr.Zero) DestroyHandle(); }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct Blend { public byte Op, Flags, Alpha, Format; }
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dc, ref Point to, ref Size size,
            IntPtr source, ref Point from, int key, ref Blend blend, int flags);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int size, int flags);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int mode);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr what);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr what);
    }
}
