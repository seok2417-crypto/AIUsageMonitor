# AIUsageMonitor 아이콘 + 제목 글자 색 시안 생성 스크립트
# 실행: powershell -NoProfile -STA -ExecutionPolicy Bypass -File .\planning\icon-drafts\generate-drafts.ps1
param(
    [string]$OutRoot = $PSScriptRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName PresentationCore
Add-Type -AssemblyName PresentationFramework
Add-Type -AssemblyName WindowsBase

$csharpCode = @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace IconDraftGenerator
{
    public struct Rgba
    {
        public double R, G, B, A;

        public Rgba(double r, double g, double b, double a = 1.0)
        {
            R = r; G = g; B = b; A = a;
        }

        public static Rgba Hex(string hex, double alpha = 1.0)
        {
            hex = hex.TrimStart('#');
            int r = Convert.ToInt32(hex.Substring(0, 2), 16);
            int g = Convert.ToInt32(hex.Substring(2, 2), 16);
            int b = Convert.ToInt32(hex.Substring(4, 2), 16);
            return new Rgba(r / 255.0, g / 255.0, b / 255.0, alpha);
        }

        public static Rgba Lerp(Rgba c1, Rgba c2, double t)
        {
            t = Clamp01(t);
            return new Rgba(
                c1.R + (c2.R - c1.R) * t,
                c1.G + (c2.G - c1.G) * t,
                c1.B + (c2.B - c1.B) * t,
                c1.A + (c2.A - c1.A) * t);
        }

        public static double Clamp01(double v) { return v < 0 ? 0 : (v > 1 ? 1 : v); }
    }

    public class PixelCanvas
    {
        public readonly int Width;
        public readonly int Height;
        private readonly double[] _r;
        private readonly double[] _g;
        private readonly double[] _b;
        private readonly double[] _a;

        public PixelCanvas(int w, int h)
        {
            Width = w;
            Height = h;
            int n = w * h;
            _r = new double[n];
            _g = new double[n];
            _b = new double[n];
            _a = new double[n];
        }

        public void BlendPixel(int x, int y, Rgba src, double coverage = 1.0)
        {
            if (x < 0 || x >= Width || y < 0 || y >= Height) return;
            double sa = src.A * Rgba.Clamp01(coverage);
            if (sa <= 0.0001) return;
            int idx = y * Width + x;
            double inv = 1.0 - sa;
            _r[idx] = src.R * sa + _r[idx] * inv;
            _g[idx] = src.G * sa + _g[idx] * inv;
            _b[idx] = src.B * sa + _b[idx] * inv;
            _a[idx] = sa + _a[idx] * inv;
        }

        public void FillExactRect(int x0, int y0, int w, int h, Func<double, double, Rgba> colorFn)
        {
            int x1 = x0 + w;
            int y1 = y0 + h;
            for (int y = y0; y < y1; y++)
            {
                double ty = h > 1 ? (y - y0) / (double)(h - 1) : 0.0;
                for (int x = x0; x < x1; x++)
                {
                    double tx = w > 1 ? (x - x0) / (double)(w - 1) : 0.0;
                    BlendPixel(x, y, colorFn(tx, ty), 1.0);
                }
            }
        }

        public static double SdfRoundRect(double px, double py, double x0, double y0, double x1, double y1, double r)
        {
            double cx = (x0 + x1) * 0.5;
            double cy = (y0 + y1) * 0.5;
            double hx = (x1 - x0) * 0.5;
            double hy = (y1 - y0) * 0.5;
            r = Math.Min(r, Math.Min(hx, hy));
            double qx = Math.Abs(px - cx) - (hx - r);
            double qy = Math.Abs(py - cy) - (hy - r);
            double outD = Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0));
            double inD = Math.Min(Math.Max(qx, qy), 0);
            return outD + inD - r;
        }

        public static double SdfTopRoundRect(double px, double py, double x0, double y0, double x1, double y1, double rTop, double rBot)
        {
            double cy = (y0 + y1) * 0.5;
            double r = py < cy ? rTop : rBot;
            return SdfRoundRect(px, py, x0, y0, x1, y1, r);
        }

        public static double SdfSpark4(double px, double py, double cx, double cy, double radius, double pinch)
        {
            double dx = Math.Abs(px - cx) / radius;
            double dy = Math.Abs(py - cy) / radius;
            double d = Math.Pow(dx, pinch) + Math.Pow(dy, pinch) - 1.0;
            return d * radius * 0.55;
        }

        public void FillSdf(Func<double, double, double> sdf, Func<double, double, Rgba> colorFn, int aa = 4)
        {
            double step = 1.0 / aa;
            double half = 0.5 * step;
            double invSamples = 1.0 / (aa * aa);

            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    double dc = sdf(x + 0.5, y + 0.5);
                    if (dc > 1.6) continue;
                    if (dc < -1.6)
                    {
                        BlendPixel(x, y, colorFn(x + 0.5, y + 0.5), 1.0);
                        continue;
                    }
                    int hits = 0;
                    for (int sy = 0; sy < aa; sy++)
                    {
                        double py = y + half + sy * step;
                        for (int sx = 0; sx < aa; sx++)
                        {
                            double px = x + half + sx * step;
                            if (sdf(px, py) <= 0.0) hits++;
                        }
                    }
                    if (hits > 0)
                    {
                        BlendPixel(x, y, colorFn(x + 0.5, y + 0.5), hits * invSamples);
                    }
                }
            }
        }

        public void DrawTile(double margin, double radius, Rgba topColor, Rgba botColor, Rgba rimTop, Rgba rimBot, double rimWidth)
        {
            double x0 = margin, y0 = margin, x1 = Width - margin, y1 = Height - margin;
            double inner = rimWidth;
            int aa = Width <= 32 ? 8 : 4;
            FillSdf(
                (px, py) => SdfRoundRect(px, py, x0, y0, x1, y1, radius),
                (px, py) =>
                {
                    double t = Rgba.Clamp01((py - y0) / Math.Max(1.0, y1 - y0));
                    double dInner = SdfRoundRect(px, py, x0 + inner, y0 + inner, x1 - inner, y1 - inner, Math.Max(0.5, radius - inner));
                    Rgba fill = Rgba.Lerp(topColor, botColor, t);
                    if (inner > 0 && dInner > -0.5)
                    {
                        Rgba rim = Rgba.Lerp(rimTop, rimBot, t);
                        double blend = Rgba.Clamp01(dInner + 0.5);
                        return Rgba.Lerp(fill, rim, blend);
                    }
                    return fill;
                },
                aa
            );
        }

        public void DrawBar(double x0, double y0, double x1, double y1, double rTop, double rBot, Rgba topColor, Rgba botColor)
        {
            if (rTop <= 0.01 && rBot <= 0.01)
            {
                FillExactRect((int)Math.Round(x0), (int)Math.Round(y0),
                              (int)Math.Round(x1 - x0), (int)Math.Round(y1 - y0),
                              (tx, ty) => Rgba.Lerp(topColor, botColor, ty));
                return;
            }
            int aa = Width <= 32 ? 8 : 4;
            FillSdf(
                (px, py) => SdfTopRoundRect(px, py, x0, y0, x1, y1, rTop, rBot),
                (px, py) =>
                {
                    double t = Rgba.Clamp01((py - y0) / Math.Max(1.0, y1 - y0));
                    return Rgba.Lerp(topColor, botColor, t);
                },
                aa
            );
        }

        public void DrawHorizontalPill(double x0, double y0, double x1, double y1, double radius, Rgba leftColor, Rgba rightColor)
        {
            if (radius <= 0.01)
            {
                FillExactRect((int)Math.Round(x0), (int)Math.Round(y0),
                              (int)Math.Round(x1 - x0), (int)Math.Round(y1 - y0),
                              (tx, ty) => Rgba.Lerp(leftColor, rightColor, tx));
                return;
            }
            int aa = Width <= 32 ? 8 : 4;
            FillSdf(
                (px, py) => SdfRoundRect(px, py, x0, y0, x1, y1, radius),
                (px, py) =>
                {
                    double t = Rgba.Clamp01((px - x0) / Math.Max(1.0, x1 - x0));
                    return Rgba.Lerp(leftColor, rightColor, t);
                },
                aa
            );
        }

        public void DrawArc(double cx, double cy, double midR, double thickness, double startDeg, double endDeg, Rgba cStart, Rgba cEnd)
        {
            double halfT = thickness * 0.5;
            double sRad = startDeg * Math.PI / 180.0;
            double eRad = endDeg * Math.PI / 180.0;
            double span = eRad - sRad;
            double sx0 = cx + Math.Cos(sRad) * midR;
            double sy0 = cy + Math.Sin(sRad) * midR;
            double ex0 = cx + Math.Cos(eRad) * midR;
            double ey0 = cy + Math.Sin(eRad) * midR;

            Func<double, double, double> angleProgress = (px, py) =>
            {
                double ang = Math.Atan2(py - cy, px - cx);
                while (ang < sRad - 0.5) ang += 2 * Math.PI;
                while (ang > eRad + 0.5) ang -= 2 * Math.PI;
                return Rgba.Clamp01((ang - sRad) / Math.Max(0.001, span));
            };

            int aa = Width <= 32 ? 8 : 4;
            FillSdf(
                (px, py) =>
                {
                    double dx = px - cx;
                    double dy = py - cy;
                    double dist = Math.Sqrt(dx * dx + dy * dy);
                    double ang = Math.Atan2(dy, dx);
                    double rel = ang - sRad;
                    while (rel < 0) rel += 2 * Math.PI;
                    while (rel >= 2 * Math.PI) rel -= 2 * Math.PI;

                    if (rel <= span)
                    {
                        return Math.Abs(dist - midR) - halfT;
                    }
                    double d1 = Math.Sqrt((px - sx0) * (px - sx0) + (py - sy0) * (py - sy0)) - halfT;
                    double d2 = Math.Sqrt((px - ex0) * (px - ex0) + (py - ey0) * (py - ey0)) - halfT;
                    return Math.Min(d1, d2);
                },
                (px, py) => Rgba.Lerp(cStart, cEnd, angleProgress(px, py)),
                aa
            );
        }

        public void DrawSpark(double cx, double cy, double radius, Rgba centerColor, Rgba tipColor, double pinch = 0.58)
        {
            int aa = Width <= 32 ? 8 : 4;
            FillSdf(
                (px, py) => SdfSpark4(px, py, cx, cy, radius, pinch),
                (px, py) =>
                {
                    double dist = Math.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy)) / Math.Max(0.5, radius);
                    return Rgba.Lerp(centerColor, tipColor, Rgba.Clamp01(dist));
                },
                aa
            );
        }

        public void DrawGlow(double cx, double cy, double radius, Rgba color)
        {
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    double dx = (x + 0.5) - cx;
                    double dy = (y + 0.5) - cy;
                    double t = Math.Sqrt(dx * dx + dy * dy) / radius;
                    if (t >= 1.0) continue;
                    double f = (1.0 - t) * (1.0 - t);
                    BlendPixel(x, y, new Rgba(color.R, color.G, color.B, color.A * f), 1.0);
                }
            }
        }

        public Bitmap ToBitmap()
        {
            var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppArgb);
            var data = bmp.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            byte[] buf = new byte[Width * Height * 4];
            for (int i = 0; i < Width * Height; i++)
            {
                double a = Rgba.Clamp01(_a[i]);
                double r = a > 0.0001 ? Rgba.Clamp01(_r[i] / a) : 0.0;
                double g = a > 0.0001 ? Rgba.Clamp01(_g[i] / a) : 0.0;
                double b = a > 0.0001 ? Rgba.Clamp01(_b[i] / a) : 0.0;
                buf[i * 4 + 0] = (byte)Math.Round(b * 255.0);
                buf[i * 4 + 1] = (byte)Math.Round(g * 255.0);
                buf[i * 4 + 2] = (byte)Math.Round(r * 255.0);
                buf[i * 4 + 3] = (byte)Math.Round(a * 255.0);
            }
            Marshal.Copy(buf, 0, data.Scan0, buf.Length);
            bmp.UnlockBits(data);
            return bmp;
        }

        public void SavePng(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var bmp = ToBitmap())
            {
                bmp.Save(path, ImageFormat.Png);
            }
        }
    }

    public static class IconFactory
    {
        // Baseline: Current app.ico replica (from tools/make-icon.ps1) for overview comparison
        public static Bitmap RenderCurrent(int s)
        {
            var bmp = new Bitmap(s, s, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                int r = Math.Max(2, (int)(s * 0.22));
                int w = s - 1;
                using (var path = new GraphicsPath())
                {
                    path.AddArc(0, 0, r * 2, r * 2, 180, 90);
                    path.AddArc(w - r * 2, 0, r * 2, r * 2, 270, 90);
                    path.AddArc(w - r * 2, w - r * 2, r * 2, r * 2, 0, 90);
                    path.AddArc(0, w - r * 2, r * 2, r * 2, 90, 90);
                    path.CloseFigure();
                    using (var bg = new SolidBrush(Color.FromArgb(255, 21, 94, 69)))
                        g.FillPath(bg, path);
                }
                var brushes = new[]
                {
                    new SolidBrush(Color.FromArgb(255, 74, 222, 160)),
                    new SolidBrush(Color.FromArgb(255, 240, 253, 244)),
                    new SolidBrush(Color.FromArgb(255, 251, 146, 60))
                };
                double pad = s * 0.2;
                double bw = (s - 2 * pad) / 3.6;
                double gap = bw * 0.3;
                double baseline = s - pad;
                double[] hs = { 0.38, 0.62, 0.86 };
                for (int i = 0; i < 3; i++)
                {
                    double h = (s - 2 * pad) * hs[i];
                    double x = pad + i * (bw + gap);
                    g.FillRectangle(brushes[i], (float)x, (float)(baseline - h), (float)bw, (float)h);
                    brushes[i].Dispose();
                }
            }
            return bmp;
        }

        // Draft 1: Tri-Color Quota Bars (Codex Emerald / Claude Orange / Antigravity Violet)
        public static PixelCanvas Render01TricolorBars(int s)
        {
            var c = new PixelCanvas(s, s);
            double tileR = s == 16 ? 3.0 : s == 20 ? 4.0 : s == 24 ? 5.0 : s == 32 ? 7.0 : s == 48 ? 10.5 : 54.0;
            double rim = s <= 24 ? 1.0 : (s <= 48 ? 1.2 : 4.0);
            c.DrawTile(0, tileR, Rgba.Hex("#1E2630"), Rgba.Hex("#11161C"), Rgba.Hex("#3E4C5C"), Rgba.Hex("#232C36"), rim);

            Rgba gTop = Rgba.Hex("#4FE6A2"), gBot = Rgba.Hex("#22A36B");
            Rgba oTop = Rgba.Hex("#FFA057"), oBot = Rgba.Hex("#D96220");
            Rgba vTop = Rgba.Hex("#A89FFF"), vBot = Rgba.Hex("#645AD6");
            Rgba track = Rgba.Hex("#27323F");

            int[] xs; int bw; int yTopTrack; int yBot; int[] hs; double brTop; double brBot; bool showTrack;
            if (s == 16)
            {
                xs = new[] { 3, 7, 11 }; bw = 2; yTopTrack = 3; yBot = 13; hs = new[] { 5, 10, 7 }; brTop = 0; brBot = 0; showTrack = false;
            }
            else if (s == 20)
            {
                xs = new[] { 3, 8, 13 }; bw = 4; yTopTrack = 4; yBot = 16; hs = new[] { 6, 12, 9 }; brTop = 0; brBot = 0; showTrack = false;
            }
            else if (s == 24)
            {
                xs = new[] { 4, 10, 16 }; bw = 4; yTopTrack = 5; yBot = 19; hs = new[] { 7, 14, 10 }; brTop = 1.0; brBot = 0.5; showTrack = false;
            }
            else if (s == 32)
            {
                xs = new[] { 5, 13, 21 }; bw = 6; yTopTrack = 6; yBot = 26; hs = new[] { 10, 20, 14 }; brTop = 2.0; brBot = 1.0; showTrack = true;
            }
            else if (s == 48)
            {
                xs = new[] { 8, 20, 32 }; bw = 8; yTopTrack = 9; yBot = 39; hs = new[] { 14, 30, 21 }; brTop = 3.0; brBot = 1.5; showTrack = true;
            }
            else
            {
                xs = new[] { 44, 106, 168 }; bw = 44; yTopTrack = 48; yBot = 208; hs = new[] { 76, 160, 112 }; brTop = 14.0; brBot = 8.0; showTrack = true;
            }

            if (showTrack)
            {
                for (int i = 0; i < 3; i++)
                {
                    c.DrawBar(xs[i], yTopTrack, xs[i] + bw, yBot, brTop, brBot, track, Rgba.Hex("#202933"));
                }
            }

            Rgba[] tops = { gTop, oTop, vTop };
            Rgba[] bots = { gBot, oBot, vBot };
            for (int i = 0; i < 3; i++)
            {
                c.DrawBar(xs[i], yBot - hs[i], xs[i] + bw, yBot, brTop, brBot, tops[i], bots[i]);
            }
            return c;
        }

        // Draft 2: Emerald Signal + AI Spark (Refined Evolution of Original Green Icon)
        public static PixelCanvas Render02EmeraldSignal(int s)
        {
            var c = new PixelCanvas(s, s);
            double tileR = s == 16 ? 3.0 : s == 20 ? 4.0 : s == 24 ? 5.0 : s == 32 ? 7.0 : s == 48 ? 10.5 : 54.0;
            double rim = s <= 24 ? 1.0 : (s <= 48 ? 1.2 : 4.0);
            c.DrawTile(0, tileR, Rgba.Hex("#197754"), Rgba.Hex("#0B422E"), Rgba.Hex("#39B382"), Rgba.Hex("#145940"), rim);

            Rgba mTop = Rgba.Hex("#69F2B8"), mBot = Rgba.Hex("#34C989");
            Rgba wTop = Rgba.Hex("#FFFFFF"), wBot = Rgba.Hex("#D5F5E6");
            Rgba aTop = Rgba.Hex("#FFB366"), aBot = Rgba.Hex("#EE7930");

            int[] xs; int bw; int yBot; int[] hs; double brTop; double brBot;
            if (s == 16)
            {
                xs = new[] { 3, 7, 11 }; bw = 2; yBot = 13; hs = new[] { 4, 7, 10 }; brTop = 0; brBot = 0;
            }
            else if (s == 20)
            {
                xs = new[] { 3, 8, 13 }; bw = 4; yBot = 16; hs = new[] { 5, 9, 12 }; brTop = 0; brBot = 0;
            }
            else if (s == 24)
            {
                xs = new[] { 4, 10, 16 }; bw = 4; yBot = 19; hs = new[] { 6, 10, 14 }; brTop = 1.0; brBot = 0.5;
            }
            else if (s == 32)
            {
                xs = new[] { 5, 13, 21 }; bw = 6; yBot = 26; hs = new[] { 8, 14, 20 }; brTop = 2.0; brBot = 1.0;
            }
            else if (s == 48)
            {
                xs = new[] { 8, 20, 32 }; bw = 8; yBot = 39; hs = new[] { 12, 21, 30 }; brTop = 3.0; brBot = 1.5;
            }
            else
            {
                xs = new[] { 44, 106, 168 }; bw = 44; yBot = 208; hs = new[] { 64, 112, 160 }; brTop = 14.0; brBot = 8.0;
            }

            Rgba[] tops = { mTop, wTop, aTop };
            Rgba[] bots = { mBot, wBot, aBot };
            for (int i = 0; i < 3; i++)
            {
                c.DrawBar(xs[i], yBot - hs[i], xs[i] + bw, yBot, brTop, brBot, tops[i], bots[i]);
            }

            if (s == 16)
            {
                // Crisp 3x3 diamond-star centered at (4,4) with subtle corner gleam
                Rgba bright = Rgba.Hex("#FFFFFF");
                Rgba arm = Rgba.Hex("#BDFCE0", 0.95);
                Rgba diag = Rgba.Hex("#9EF7D1", 0.34);
                c.BlendPixel(4, 4, bright, 1.0);
                c.BlendPixel(4, 3, arm, 1.0); c.BlendPixel(4, 5, arm, 1.0);
                c.BlendPixel(3, 4, arm, 1.0); c.BlendPixel(5, 4, arm, 1.0);
                c.BlendPixel(3, 3, diag, 1.0); c.BlendPixel(5, 3, diag, 1.0);
                c.BlendPixel(3, 5, diag, 1.0); c.BlendPixel(5, 5, diag, 1.0);
            }
            else if (s == 20)
            {
                c.DrawSpark(5.0, 5.5, 2.7, Rgba.Hex("#FFFFFF"), Rgba.Hex("#B8FCE0"), 0.60);
            }
            else if (s == 24)
            {
                c.DrawSpark(6.0, 7.0, 3.2, Rgba.Hex("#FFFFFF"), Rgba.Hex("#B8FCE0"), 0.58);
            }
            else if (s == 32)
            {
                c.DrawSpark(8.0, 9.5, 4.4, Rgba.Hex("#FFFFFF"), Rgba.Hex("#B8FCE0"), 0.56);
            }
            else if (s == 48)
            {
                c.DrawGlow(12.0, 14.0, 9.0, Rgba.Hex("#88FFCE", 0.25));
                c.DrawSpark(12.0, 14.0, 6.6, Rgba.Hex("#FFFFFF"), Rgba.Hex("#B8FCE0"), 0.55);
            }
            else
            {
                c.DrawGlow(66.0, 78.0, 48.0, Rgba.Hex("#88FFCE", 0.24));
                c.DrawSpark(66.0, 78.0, 34.0, Rgba.Hex("#FFFFFF"), Rgba.Hex("#C5FFE6"), 0.54);
            }
            return c;
        }

        // Draft 3: Horizontal Quota Pills (Mirrors App Dashboard & Tray Progress Bars)
        public static PixelCanvas Render03QuotaPills(int s)
        {
            var c = new PixelCanvas(s, s);
            double tileR = s == 16 ? 3.0 : s == 20 ? 4.0 : s == 24 ? 5.0 : s == 32 ? 7.0 : s == 48 ? 10.5 : 54.0;
            double rim = s <= 24 ? 1.0 : (s <= 48 ? 1.2 : 4.0);
            c.DrawTile(0, tileR, Rgba.Hex("#1E242D"), Rgba.Hex("#12161C"), Rgba.Hex("#3E4A59"), Rgba.Hex("#242C36"), rim);

            Rgba trackL = Rgba.Hex("#2F3946"), trackR = Rgba.Hex("#27303B");
            Rgba[] lefts = { Rgba.Hex("#28B87D"), Rgba.Hex("#E36B26"), Rgba.Hex("#6C63DF") };
            Rgba[] rights = { Rgba.Hex("#58EBAC"), Rgba.Hex("#FFA55C"), Rgba.Hex("#B0A8FF") };

            int x0, wFull; int[] ys; int bh; int[] ws; double pr;
            if (s == 16)
            {
                x0 = 2; wFull = 12; ys = new[] { 3, 7, 11 }; bh = 2; ws = new[] { 6, 10, 8 }; pr = 0;
            }
            else if (s == 20)
            {
                x0 = 3; wFull = 14; ys = new[] { 3, 8, 13 }; bh = 3; ws = new[] { 7, 12, 9 }; pr = 0;
            }
            else if (s == 24)
            {
                x0 = 4; wFull = 16; ys = new[] { 4, 10, 16 }; bh = 4; ws = new[] { 8, 13, 10 }; pr = 2.0;
            }
            else if (s == 32)
            {
                x0 = 5; wFull = 22; ys = new[] { 5, 13, 21 }; bh = 6; ws = new[] { 10, 18, 14 }; pr = 3.0;
            }
            else if (s == 48)
            {
                x0 = 8; wFull = 32; ys = new[] { 8, 20, 32 }; bh = 8; ws = new[] { 15, 26, 20 }; pr = 4.0;
            }
            else
            {
                x0 = 40; wFull = 176; ys = new[] { 44, 106, 168 }; bh = 44; ws = new[] { 84, 144, 112 }; pr = 22.0;
            }

            for (int i = 0; i < 3; i++)
            {
                c.DrawHorizontalPill(x0, ys[i], x0 + wFull, ys[i] + bh, pr, trackL, trackR);
                c.DrawHorizontalPill(x0, ys[i], x0 + ws[i], ys[i] + bh, pr, lefts[i], rights[i]);
            }
            return c;
        }

        // Draft 4: Tri-Arc Radial Gauge (Quota Meter Ring + Center AI Spark)
        public static PixelCanvas Render04RadialGauge(int s)
        {
            var c = new PixelCanvas(s, s);
            double tileR = s == 16 ? 3.0 : s == 20 ? 4.0 : s == 24 ? 5.0 : s == 32 ? 7.0 : s == 48 ? 10.5 : 54.0;
            double rim = s <= 24 ? 1.0 : (s <= 48 ? 1.2 : 4.0);
            c.DrawTile(0, tileR, Rgba.Hex("#18202E"), Rgba.Hex("#0F131C"), Rgba.Hex("#384761"), Rgba.Hex("#20293A"), rim);

            double cx = s * 0.5;
            double cy = s * 0.5 + (s >= 48 ? s * 0.015 : 0.0);
            double midR = s == 16 ? 5.1 : s == 20 ? 6.5 : s == 24 ? 7.9 : s == 32 ? 10.7 : s == 48 ? 16.2 : 86.0;
            double thick = s == 16 ? 2.1 : s == 20 ? 2.6 : s == 24 ? 3.1 : s == 32 ? 4.1 : s == 48 ? 6.0 : 28.0;

            if (s >= 32)
            {
                c.DrawArc(cx, cy, midR, thick, 134, 406, Rgba.Hex("#242F42"), Rgba.Hex("#242F42"));
            }

            // Account for rounded cap angular protrusion so all 3 arcs have crisp dark separation at every size
            double capDeg = Math.Asin(Math.Min(0.8, (thick * 0.5) / midR)) * 180.0 / Math.PI;
            double gapDeg = capDeg * 2.0 + (s <= 20 ? 15.0 : 12.0);
            double j1 = 224.0;
            double j2 = 316.0;

            c.DrawArc(cx, cy, midR, thick, 134, j1 - gapDeg * 0.5, Rgba.Hex("#2BC485"), Rgba.Hex("#5AF0B2"));
            c.DrawArc(cx, cy, midR, thick, j1 + gapDeg * 0.5, j2 - gapDeg * 0.5, Rgba.Hex("#7E75F2"), Rgba.Hex("#B6AEFF"));
            c.DrawArc(cx, cy, midR, thick, j2 + gapDeg * 0.5, 406, Rgba.Hex("#FFA35C"), Rgba.Hex("#E86E29"));

            if (s == 16)
            {
                c.FillExactRect(7, 7, 2, 2, (tx, ty) => Rgba.Hex("#F5FAFF"));
            }
            else if (s == 20)
            {
                c.DrawSpark(cx, cy, 2.8, Rgba.Hex("#FFFFFF"), Rgba.Hex("#C5E4FF"), 0.62);
            }
            else if (s == 24)
            {
                c.DrawSpark(cx, cy, 3.4, Rgba.Hex("#FFFFFF"), Rgba.Hex("#C5E4FF"), 0.58);
            }
            else if (s == 32)
            {
                c.DrawSpark(cx, cy, 4.6, Rgba.Hex("#FFFFFF"), Rgba.Hex("#C5E4FF"), 0.56);
            }
            else if (s == 48)
            {
                c.DrawGlow(cx, cy, 9.0, Rgba.Hex("#9CC8FF", 0.22));
                c.DrawSpark(cx, cy, 7.0, Rgba.Hex("#FFFFFF"), Rgba.Hex("#D4EAFF"), 0.55);
            }
            else
            {
                c.DrawGlow(cx, cy, 52.0, Rgba.Hex("#9CC8FF", 0.20));
                c.DrawSpark(cx, cy, 38.0, Rgba.Hex("#FFFFFF"), Rgba.Hex("#D4EAFF"), 0.54);
            }

            if (s >= 32)
            {
                double pipR = s == 32 ? 1.4 : s == 48 ? 2.0 : 10.0;
                double py = cy + midR * 0.78;
                c.FillSdf(
                    (x, y) => Math.Sqrt((x - cx) * (x - cx) + (y - py) * (y - py)) - pipR,
                    (x, y) => Rgba.Hex("#586A87"),
                    4
                );
            }
            return c;
        }

        // Draft 5: Frameless AI Spark Meter (Open Silhouette — Native Win11 Tray Feel)
        public static PixelCanvas Render05AiSparkMeter(int s)
        {
            var c = new PixelCanvas(s, s);
            Rgba gTop = Rgba.Hex("#28C986"), gBot = Rgba.Hex("#179964");
            Rgba oTop = Rgba.Hex("#F5853B"), oBot = Rgba.Hex("#D45A1B");
            Rgba vTop = Rgba.Hex("#8278F5"), vBot = Rgba.Hex("#5A50C9");
            Rgba spC = Rgba.Hex("#18B0A0"), spT = Rgba.Hex("#149082");

            int[] xs; int bw; int yBot; int[] hs; double rTop; double rBot;
            if (s == 16)
            {
                xs = new[] { 1, 6, 11 }; bw = 4; yBot = 15; hs = new[] { 6, 10, 14 }; rTop = 0; rBot = 0;
            }
            else if (s == 20)
            {
                xs = new[] { 2, 8, 14 }; bw = 4; yBot = 18; hs = new[] { 7, 12, 16 }; rTop = 0.8; rBot = 0.8;
            }
            else if (s == 24)
            {
                xs = new[] { 1, 9, 17 }; bw = 6; yBot = 22; hs = new[] { 8, 14, 20 }; rTop = 1.5; rBot = 1.5;
            }
            else if (s == 32)
            {
                xs = new[] { 2, 12, 22 }; bw = 8; yBot = 29; hs = new[] { 11, 19, 26 }; rTop = 2.5; rBot = 2.5;
            }
            else if (s == 48)
            {
                xs = new[] { 3, 18, 33 }; bw = 12; yBot = 44; hs = new[] { 16, 28, 40 }; rTop = 4.0; rBot = 4.0;
            }
            else
            {
                xs = new[] { 16, 96, 176 }; bw = 64; yBot = 238; hs = new[] { 86, 152, 216 }; rTop = 20.0; rBot = 20.0;
            }

            Rgba[] tops = { gTop, oTop, vTop };
            Rgba[] bots = { gBot, oBot, vBot };
            for (int i = 0; i < 3; i++)
            {
                c.DrawBar(xs[i], yBot - hs[i], xs[i] + bw, yBot, rTop, rBot, tops[i], bots[i]);
            }

            if (s == 16)
            {
                // Crisp 4-point AI star diamond above Bar 1 (centered at 3.0, 4.0) with clear margin from Bar 2
                c.DrawSpark(3.0, 4.0, 2.6, Rgba.Hex("#28D1BE"), Rgba.Hex("#15998A"), 0.62);
            }
            else if (s == 20)
            {
                c.DrawSpark(4.0, 5.0, 3.2, Rgba.Hex("#25C9B7"), spT, 0.58);
            }
            else if (s == 24)
            {
                c.DrawSpark(4.2, 6.2, 4.0, Rgba.Hex("#25C9B7"), spT, 0.56);
            }
            else if (s == 32)
            {
                c.DrawSpark(6.0, 8.5, 5.4, Rgba.Hex("#25C9B7"), spT, 0.55);
            }
            else if (s == 48)
            {
                c.DrawSpark(9.0, 13.0, 8.0, Rgba.Hex("#25C9B7"), spT, 0.54);
            }
            else
            {
                c.DrawSpark(48.0, 68.0, 42.0, Rgba.Hex("#2BD1BE"), spC, 0.54);
            }
            return c;
        }

        // Draft 6: Segmented LED Matrix (Hi-Fi Developer VU Meter)
        public static PixelCanvas Render06LedMatrix(int s)
        {
            var c = new PixelCanvas(s, s);
            double tileR = s == 16 ? 3.0 : s == 20 ? 4.0 : s == 24 ? 5.0 : s == 32 ? 7.0 : s == 48 ? 10.5 : 54.0;
            double rim = s <= 24 ? 1.0 : (s <= 48 ? 1.2 : 4.0);
            c.DrawTile(0, tileR, Rgba.Hex("#12242E"), Rgba.Hex("#0A141A"), Rgba.Hex("#2F5569"), Rgba.Hex("#1A313E"), rim);

            Rgba offSlot = Rgba.Hex("#1D3340");
            Rgba[] col1 = { Rgba.Hex("#28B57B"), Rgba.Hex("#47E09E"), Rgba.Hex("#6CF5BA"), Rgba.Hex("#8DFFCE") };
            Rgba[] col2 = { Rgba.Hex("#DB621E"), Rgba.Hex("#ED7B32"), Rgba.Hex("#FA9648"), Rgba.Hex("#FFB766") };
            Rgba[] col3 = { Rgba.Hex("#6359D4"), Rgba.Hex("#7D73EB"), Rgba.Hex("#9C93FF"), Rgba.Hex("#BDB7FF") };
            Rgba[][] palettes = { col1, col2, col3 };

            if (s == 16)
            {
                int[] xs = { 3, 7, 11 };
                int[] ys = { 10, 7, 4 };
                int[] lit = { 1, 3, 2 };
                for (int col = 0; col < 3; col++)
                {
                    for (int lv = 0; lv < 3; lv++)
                    {
                        Rgba colr = lv < lit[col] ? palettes[col][lv + 1] : offSlot;
                        c.DrawBar(xs[col], ys[lv], xs[col] + 2, ys[lv] + 2, 0, 0, colr, colr);
                    }
                }
                return c;
            }

            int[] cx; int bw; int[] cy; int bh; double br;
            int[] lit4 = { 2, 4, 3 };
            if (s == 20)
            {
                cx = new[] { 3, 8, 13 }; bw = 4;
                cy = new[] { 15, 11, 7, 3 }; bh = 2; br = 0;
            }
            else if (s == 24)
            {
                cx = new[] { 4, 10, 16 }; bw = 4;
                cy = new[] { 18, 13, 8, 3 }; bh = 3; br = 0;
            }
            else if (s == 32)
            {
                cx = new[] { 5, 13, 21 }; bw = 6;
                cy = new[] { 23, 17, 11, 5 }; bh = 4; br = 1.0;
            }
            else if (s == 48)
            {
                cx = new[] { 8, 20, 32 }; bw = 8;
                cy = new[] { 36, 26, 16, 6 }; bh = 6; br = 1.8;
            }
            else
            {
                cx = new[] { 44, 106, 168 }; bw = 44;
                cy = new[] { 179, 135, 91, 47 }; bh = 30; br = 9.0;
            }

            for (int col = 0; col < 3; col++)
            {
                for (int lv = 0; lv < 4; lv++)
                {
                    bool isLit = lv < lit4[col];
                    Rgba topC = isLit ? palettes[col][lv] : offSlot;
                    Rgba botC = isLit ? Rgba.Lerp(palettes[col][lv], Rgba.Hex("#0B161C"), 0.14) : Rgba.Hex("#172A35");
                    c.DrawBar(cx[col], cy[lv], cx[col] + bw, cy[lv] + bh, br, br, topC, botC);
                }
            }
            return c;
        }

        public static void GenerateAllIcons(string iconsDir)
        {
            int[] sizes = { 16, 20, 24, 32, 48, 256 };
            var generators = new Dictionary<string, Func<int, PixelCanvas>>
            {
                { "01-tricolor-bars", Render01TricolorBars },
                { "02-emerald-signal", Render02EmeraldSignal },
                { "03-quota-pills", Render03QuotaPills },
                { "04-radial-gauge", Render04RadialGauge },
                { "05-ai-spark-meter", Render05AiSparkMeter },
                { "06-led-matrix", Render06LedMatrix },
            };

            foreach (var kv in generators)
            {
                string dir = Path.Combine(iconsDir, kv.Key);
                Directory.CreateDirectory(dir);
                foreach (int s in sizes)
                {
                    var canvas = kv.Value(s);
                    canvas.SavePng(Path.Combine(dir, "icon-" + s + ".png"));
                }
            }
        }

        // Convert System.Drawing.Bitmap to PNG byte[] for WPF BitmapImage
        public static byte[] RenderCurrentPngBytes(int s)
        {
            using (var bmp = RenderCurrent(s))
            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }

        // WCAG 2.1 contrast ratio helper
        private static double RelativeLuminance(string hex)
        {
            var c = Rgba.Hex(hex);
            Func<double, double> lin = v => v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            return 0.2126 * lin(c.R) + 0.7152 * lin(c.G) + 0.0722 * lin(c.B);
        }

        public static double ContrastRatio(string fgHex, string bgHex)
        {
            double l1 = RelativeLuminance(fgHex);
            double l2 = RelativeLuminance(bgHex);
            if (l1 < l2) { double t = l1; l1 = l2; l2 = t; }
            return (l1 + 0.05) / (l2 + 0.05);
        }
    }
}
'@

Add-Type -TypeDefinition $csharpCode -ReferencedAssemblies System.Drawing

# 1. Generate all 6 icon drafts (16, 20, 24, 32, 48, 256px)
$iconsDir = Join-Path $OutRoot "icons"
[IconDraftGenerator.IconFactory]::GenerateAllIcons($iconsDir)
Write-Output "아이콘 PNG 36종 생성 완료: $iconsDir"

# 2. WPF Helper Functions for crisp comparison overview sheets
function New-SolidBrush([string]$hex) {
    $c = [System.Windows.Media.ColorConverter]::ConvertFromString($hex)
    $b = New-Object System.Windows.Media.SolidColorBrush $c
    $b.Freeze()
    return $b
}

function New-LinearGradient([string[]]$hexes, [double[]]$offsets) {
    $g = New-Object System.Windows.Media.LinearGradientBrush
    $g.StartPoint = New-Object System.Windows.Point(0, 0.5)
    $g.EndPoint = New-Object System.Windows.Point(1, 0.5)
    for ($i = 0; $i -lt $hexes.Count; $i++) {
        $c = [System.Windows.Media.ColorConverter]::ConvertFromString($hexes[$i])
        $g.GradientStops.Add((New-Object System.Windows.Media.GradientStop($c, $offsets[$i])))
    }
    $g.Freeze()
    return $g
}

function Load-PngImage([string]$path) {
    $bi = New-Object System.Windows.Media.Imaging.BitmapImage
    $bi.BeginInit()
    $bi.CacheOption = [System.Windows.Media.Imaging.BitmapCacheOption]::OnLoad
    $bi.UriSource = New-Object System.Uri($path)
    $bi.EndInit()
    $bi.Freeze()
    return $bi
}

function Load-BytesImage([byte[]]$bytes) {
    $ms = New-Object System.IO.MemoryStream(,$bytes)
    $bi = New-Object System.Windows.Media.Imaging.BitmapImage
    $bi.BeginInit()
    $bi.CacheOption = [System.Windows.Media.Imaging.BitmapCacheOption]::OnLoad
    $bi.StreamSource = $ms
    $bi.EndInit()
    $bi.Freeze()
    $ms.Dispose()
    return $bi
}

function New-CrispImage($src, [double]$w, [double]$h, [bool]$nearest = $true) {
    $img = New-Object System.Windows.Controls.Image
    $img.Source = $src
    $img.Width = $w
    $img.Height = $h
    $img.SnapsToDevicePixels = $true
    if ($nearest) {
        [System.Windows.Media.RenderOptions]::SetBitmapScalingMode($img, [System.Windows.Media.BitmapScalingMode]::NearestNeighbor)
    } else {
        [System.Windows.Media.RenderOptions]::SetBitmapScalingMode($img, [System.Windows.Media.BitmapScalingMode]::HighQuality)
    }
    return $img
}

$UiFont = New-Object System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI, Malgun Gothic")
$DisplayFont = New-Object System.Windows.Media.FontFamily("Segoe UI Variable Display, Segoe UI, Malgun Gothic")
$MonoFont = New-Object System.Windows.Media.FontFamily("Cascadia Mono, Consolas, Courier New")
$IconFont = New-Object System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets")

# Title Color Schemes (exact WPF brushes + Light/Dark hex)
$TitleDrafts = @(
    @{
        Id = "T0"; IsBaseline = $true
        Name = "현재 (기본 단색)"
        Kind = "SolidColorBrush (TextPrimary)"
        LightDesc = "#15171A"
        DarkDesc  = "#ECEEF1"
        LightSwatches = @("#15171A")
        DarkSwatches  = @("#ECEEF1")
        Build = { param($isDark, $font, $size)
            $tb = New-Object System.Windows.Controls.TextBlock
            $tb.FontFamily = $font; $tb.FontSize = $size; $tb.FontWeight = [System.Windows.FontWeights]::Bold
            $tb.Text = "AIUsageMonitor"
            $tb.Foreground = New-SolidBrush $(if ($isDark) { "#ECEEF1" } else { "#15171A" })
            return $tb
        }
    },
    @{
        Id = "T1"; IsBaseline = $false
        Name = "AI 에메랄드 포인트"
        Kind = "Run 분리 (AI 강조 + 기본 잉크)"
        LightDesc = "AI #127A4E / 본문 #15171A"
        DarkDesc  = "AI #4CE0A0 / 본문 #ECEEF1"
        LightSwatches = @("#127A4E", "#15171A")
        DarkSwatches  = @("#4CE0A0", "#ECEEF1")
        Build = { param($isDark, $font, $size)
            $tb = New-Object System.Windows.Controls.TextBlock
            $tb.FontFamily = $font; $tb.FontSize = $size; $tb.FontWeight = [System.Windows.FontWeights]::Bold
            $r1 = New-Object System.Windows.Documents.Run("AI")
            $r1.Foreground = New-SolidBrush $(if ($isDark) { "#4CE0A0" } else { "#127A4E" })
            $r2 = New-Object System.Windows.Documents.Run("UsageMonitor")
            $r2.Foreground = New-SolidBrush $(if ($isDark) { "#ECEEF1" } else { "#15171A" })
            $tb.Inlines.Add($r1); $tb.Inlines.Add($r2)
            return $tb
        }
    },
    @{
        Id = "T2"; IsBaseline = $false
        Name = "에메랄드→인디고 그라데이션"
        Kind = "LinearGradientBrush (3-stop)"
        LightDesc = "#0F754D → #215FB8 → #5446B8"
        DarkDesc  = "#4EE0A2 → #74AEFF → #AEA4FF"
        LightSwatches = @("#0F754D", "#215FB8", "#5446B8")
        DarkSwatches  = @("#4EE0A2", "#74AEFF", "#AEA4FF")
        Build = { param($isDark, $font, $size)
            $tb = New-Object System.Windows.Controls.TextBlock
            $tb.FontFamily = $font; $tb.FontSize = $size; $tb.FontWeight = [System.Windows.FontWeights]::Bold
            $tb.Text = "AIUsageMonitor"
            if ($isDark) {
                $tb.Foreground = New-LinearGradient @("#4EE0A2", "#74AEFF", "#AEA4FF") @(0.0, 0.52, 1.0)
            } else {
                $tb.Foreground = New-LinearGradient @("#0F754D", "#215FB8", "#5446B8") @(0.0, 0.52, 1.0)
            }
            return $tb
        }
    },
    @{
        Id = "T3"; IsBaseline = $false
        Name = "3단 계층 (AI 테라코타 + 뮤트)"
        Kind = "Run 3분할 (AI / Usage / Monitor)"
        LightDesc = "AI #BD4E12 / Usage #15171A / Monitor #555D68"
        DarkDesc  = "AI #F59352 / Usage #ECEEF1 / Monitor #9EA7B3"
        LightSwatches = @("#BD4E12", "#15171A", "#555D68")
        DarkSwatches  = @("#F59352", "#ECEEF1", "#9EA7B3")
        Build = { param($isDark, $font, $size)
            $tb = New-Object System.Windows.Controls.TextBlock
            $tb.FontFamily = $font; $tb.FontSize = $size; $tb.FontWeight = [System.Windows.FontWeights]::Bold
            $r1 = New-Object System.Windows.Documents.Run("AI")
            $r1.Foreground = New-SolidBrush $(if ($isDark) { "#F59352" } else { "#BD4E12" })
            $r2 = New-Object System.Windows.Documents.Run("Usage")
            $r2.Foreground = New-SolidBrush $(if ($isDark) { "#ECEEF1" } else { "#15171A" })
            $r3 = New-Object System.Windows.Documents.Run("Monitor")
            $r3.FontWeight = [System.Windows.FontWeights]::SemiBold
            $r3.Foreground = New-SolidBrush $(if ($isDark) { "#9EA7B3" } else { "#555D68" })
            $tb.Inlines.Add($r1); $tb.Inlines.Add($r2); $tb.Inlines.Add($r3)
            return $tb
        }
    },
    @{
        Id = "T4"; IsBaseline = $false
        Name = "트라이-서비스 브랜드 그라데이션"
        Kind = "LinearGradientBrush (Codex→AG→Claude)"
        LightDesc = "#10764E → #4F45B3 → #BC4E12"
        DarkDesc  = "#4CDFA0 → #A59BFF → #F79659"
        LightSwatches = @("#10764E", "#4F45B3", "#BC4E12")
        DarkSwatches  = @("#4CDFA0", "#A59BFF", "#F79659")
        Build = { param($isDark, $font, $size)
            $tb = New-Object System.Windows.Controls.TextBlock
            $tb.FontFamily = $font; $tb.FontSize = $size; $tb.FontWeight = [System.Windows.FontWeights]::Bold
            $tb.Text = "AIUsageMonitor"
            if ($isDark) {
                $tb.Foreground = New-LinearGradient @("#4CDFA0", "#A59BFF", "#F79659") @(0.0, 0.50, 1.0)
            } else {
                $tb.Foreground = New-LinearGradient @("#10764E", "#4F45B3", "#BC4E12") @(0.0, 0.50, 1.0)
            }
            return $tb
        }
    },
    @{
        Id = "T5"; IsBaseline = $false
        Name = "딥 파인 / 민트 단색 포인트"
        Kind = "SolidColorBrush (브랜드 단색)"
        LightDesc = "#125E40 (PrimaryFg 계열)"
        DarkDesc  = "#6AE0AC (CodexStrong 계열)"
        LightSwatches = @("#125E40")
        DarkSwatches  = @("#6AE0AC")
        Build = { param($isDark, $font, $size)
            $tb = New-Object System.Windows.Controls.TextBlock
            $tb.FontFamily = $font; $tb.FontSize = $size; $tb.FontWeight = [System.Windows.FontWeights]::Bold
            $tb.Text = "AIUsageMonitor"
            $tb.Foreground = New-SolidBrush $(if ($isDark) { "#6AE0AC" } else { "#125E40" })
            return $tb
        }
    },
    @{
        Id = "T6"; IsBaseline = $false
        Name = "AI 듀오 그라데이션 + 계층 본문"
        Kind = "Run 분리 (AI 그라데이션 + Usage/Monitor)"
        LightDesc = "AI #107A50→#5245BA / #15171A / #4B535E"
        DarkDesc  = "AI #4CE0A2→#A89EFF / #ECEEF1 / #A3ACB8"
        LightSwatches = @("#107A50", "#5245BA", "#15171A", "#4B535E")
        DarkSwatches  = @("#4CE0A2", "#A89EFF", "#ECEEF1", "#A3ACB8")
        Build = { param($isDark, $font, $size)
            $tb = New-Object System.Windows.Controls.TextBlock
            $tb.FontFamily = $font; $tb.FontSize = $size; $tb.FontWeight = [System.Windows.FontWeights]::Bold
            $r1 = New-Object System.Windows.Documents.Run("AI")
            if ($isDark) {
                $r1.Foreground = New-LinearGradient @("#4CE0A2", "#A89EFF") @(0.0, 1.0)
            } else {
                $r1.Foreground = New-LinearGradient @("#107A50", "#5245BA") @(0.0, 1.0)
            }
            $r2 = New-Object System.Windows.Documents.Run("Usage")
            $r2.Foreground = New-SolidBrush $(if ($isDark) { "#ECEEF1" } else { "#15171A" })
            $r3 = New-Object System.Windows.Documents.Run("Monitor")
            $r3.FontWeight = [System.Windows.FontWeights]::SemiBold
            $r3.Foreground = New-SolidBrush $(if ($isDark) { "#A3ACB8" } else { "#4B535E" })
            $tb.Inlines.Add($r1); $tb.Inlines.Add($r2); $tb.Inlines.Add($r3)
            return $tb
        }
    }
)

# Verify WCAG Contrast Ratios
Write-Output "=== WCAG 2.1 대비비 검증 ==="
$contrastChecks = @(
    @("T1 Light AI", "#127A4E", "#F6F5F2"),
    @("T1 Dark AI",  "#4CE0A0", "#202328"),
    @("T2 Light start", "#0F754D", "#F6F5F2"),
    @("T2 Light mid",   "#215FB8", "#F6F5F2"),
    @("T2 Light end",   "#5446B8", "#F6F5F2"),
    @("T2 Dark start",  "#4EE0A2", "#202328"),
    @("T2 Dark mid",    "#74AEFF", "#202328"),
    @("T2 Dark end",    "#AEA4FF", "#202328"),
    @("T3 Light AI",    "#BD4E12", "#F6F5F2"),
    @("T3 Light Mon",   "#555D68", "#F6F5F2"),
    @("T3 Dark AI",     "#F59352", "#202328"),
    @("T3 Dark Mon",    "#9EA7B3", "#202328"),
    @("T4 Light C1",    "#10764E", "#F6F5F2"),
    @("T4 Light C2",    "#4F45B3", "#F6F5F2"),
    @("T4 Light C3",    "#BC4E12", "#F6F5F2"),
    @("T4 Dark C1",     "#4CDFA0", "#202328"),
    @("T4 Dark C2",     "#A59BFF", "#202328"),
    @("T4 Dark C3",     "#F79659", "#202328"),
    @("T5 Light",       "#125E40", "#F6F5F2"),
    @("T5 Dark",        "#6AE0AC", "#202328"),
    @("T6 Light AI1",   "#107A50", "#F6F5F2"),
    @("T6 Light AI2",   "#5245BA", "#F6F5F2"),
    @("T6 Light Mon",   "#4B535E", "#F6F5F2"),
    @("T6 Dark AI1",    "#4CE0A2", "#202328"),
    @("T6 Dark AI2",    "#A89EFF", "#202328"),
    @("T6 Dark Mon",    "#A3ACB8", "#202328")
)
foreach ($chk in $contrastChecks) {
    $ratio = [IconDraftGenerator.IconFactory]::ContrastRatio($chk[1], $chk[2])
    Write-Output ("  {0,-16} {1} on {2} -> {3:F2}:1" -f $chk[0], $chk[1], $chk[2], $ratio)
}

$IconDrafts = @(
    @{ Num = "현재"; Folder = $null; Name = "현재 아이콘 (Before)"; Sub = "make-icon.ps1 — 소수점 번짐 비교 기준" },
    @{ Num = "1"; Folder = "01-tricolor-bars"; Name = "트라이컬러 쿼터 바"; Sub = "3서비스 색(Codex·Claude·AG) + 다크 타일" },
    @{ Num = "2"; Folder = "02-emerald-signal"; Name = "에메랄드 시그널 + AI 스파크"; Sub = "기존 초록 정체성 진화 + 4각 AI 스파크" },
    @{ Num = "3"; Folder = "03-quota-pills"; Name = "호라이즌 쿼터 필"; Sub = "앱 UI의 가로 진행 막대 3단 미니 카드" },
    @{ Num = "4"; Folder = "04-radial-gauge"; Name = "트라이-아크 게이지"; Sub = "3색 270도 계기판 링 + 중앙 AI 스파크" },
    @{ Num = "5"; Folder = "05-ai-spark-meter"; Name = "오픈 실루엣 스파크 미터"; Sub = "배경 박스 없는 Win11 트레이 네이티브형" },
    @{ Num = "6"; Folder = "06-led-matrix"; Name = "세그먼트 LED 미터"; Sub = "픽셀 격자 네이티브 3열 VU LED 매트릭스" }
)

function Get-IconBitmapSource($folder, [int]$s) {
    if ($null -eq $folder) {
        return Load-BytesImage ([IconDraftGenerator.IconFactory]::RenderCurrentPngBytes($s))
    }
    $p = Join-Path (Join-Path $iconsDir $folder) "icon-$s.png"
    return Load-PngImage $p
}

function Render-OverviewSheet([bool]$isDark, [string]$outPng) {
    # Theme tokens matching Light.xaml / Dark.xaml + Windows 11 Taskbar
    $sheetBg     = New-SolidBrush $(if ($isDark) { "#121417" } else { "#F5F3EF" })
    $cardBg      = New-SolidBrush $(if ($isDark) { "#1C1F24" } else { "#FFFFFF" })
    $cardBorder  = New-SolidBrush $(if ($isDark) { "#2D323A" } else { "#E6E1D9" })
    $subSurface  = New-SolidBrush $(if ($isDark) { "#23272E" } else { "#F7F6F3" })
    $textPrimary = New-SolidBrush $(if ($isDark) { "#ECEEF1" } else { "#15171A" })
    $textSec     = New-SolidBrush $(if ($isDark) { "#AEB5BF" } else { "#5B626C" })
    $textTert    = New-SolidBrush $(if ($isDark) { "#7F8894" } else { "#7A828C" })
    $badgeBg     = New-SolidBrush $(if ($isDark) { "#20392E" } else { "#E6F4EC" })
    $badgeFg     = New-SolidBrush $(if ($isDark) { "#6CE0AD" } else { "#13603F" })
    $baseBadgeBg = New-SolidBrush $(if ($isDark) { "#322A24" } else { "#F5ECE5" })
    $baseBadgeFg = New-SolidBrush $(if ($isDark) { "#F2A572" } else { "#A04614" })
    $navBg       = New-SolidBrush $(if ($isDark) { "#1A1D21" } else { "#F6F5F2" })
    $popupBg     = New-SolidBrush $(if ($isDark) { "#202328" } else { "#FFFFFF" })
    $popupBorder = New-SolidBrush $(if ($isDark) { "#363A41" } else { "#E3E0DA" })
    $taskbarBg   = New-SolidBrush $(if ($isDark) { "#1E2024" } else { "#E9EEF5" })
    $taskbarLine = New-SolidBrush $(if ($isDark) { "#343840" } else { "#CDD5DF" })
    $taskbarFg   = New-SolidBrush $(if ($isDark) { "#E6E9EE" } else { "#1C2128" })
    $trayHover   = New-SolidBrush $(if ($isDark) { "#2C3037" } else { "#DAE2EC" })
    $divider     = New-SolidBrush $(if ($isDark) { "#2A2F37" } else { "#EFEBE5" })

    $root = New-Object System.Windows.Controls.Border
    $root.Width = 1480
    $root.Background = $sheetBg
    $root.Padding = New-Object System.Windows.Thickness(32, 28, 32, 32)
    $root.UseLayoutRounding = $true
    [System.Windows.Media.TextOptions]::SetTextFormattingMode($root, [System.Windows.Media.TextFormattingMode]::Display)

    $stack = New-Object System.Windows.Controls.StackPanel
    $root.Child = $stack

    # Header
    $hdrGrid = New-Object System.Windows.Controls.Grid
    $hdrGrid.Margin = New-Object System.Windows.Thickness(0, 0, 0, 20)
    $c1 = New-Object System.Windows.Controls.ColumnDefinition; $c1.Width = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
    $c2 = New-Object System.Windows.Controls.ColumnDefinition; $c2.Width = [System.Windows.GridLength]::Auto
    $hdrGrid.ColumnDefinitions.Add($c1); $hdrGrid.ColumnDefinitions.Add($c2)

    $hdrLeft = New-Object System.Windows.Controls.StackPanel
    $titleTb = New-Object System.Windows.Controls.TextBlock
    $titleTb.Text = "AIUsageMonitor 아이콘 & 제목 글자 색 시안 비교 — " + $(if ($isDark) { "다크 테마" } else { "라이트 테마" })
    $titleTb.FontFamily = $DisplayFont; $titleTb.FontSize = 24; $titleTb.FontWeight = [System.Windows.FontWeights]::Bold
    $titleTb.Foreground = $textPrimary
    $subTb = New-Object System.Windows.Controls.TextBlock
    $subTb.Text = "모든 작은 아이콘(16/20/24/32/48px)은 1:1 원본 픽셀(NearestNeighbor)로 배치했습니다. 4× 확대 컷으로 픽셀 격자 선명도를 직접 비교하세요."
    $subTb.FontFamily = $UiFont; $subTb.FontSize = 13; $subTb.Foreground = $textSec; $subTb.Margin = New-Object System.Windows.Thickness(0, 4, 0, 0)
    $hdrLeft.Children.Add($titleTb) | Out-Null; $hdrLeft.Children.Add($subTb) | Out-Null
    $hdrGrid.Children.Add($hdrLeft) | Out-Null

    $themePill = New-Object System.Windows.Controls.Border
    $themePill.Background = $badgeBg; $themePill.CornerRadius = New-Object System.Windows.CornerRadius(14)
    $themePill.Padding = New-Object System.Windows.Thickness(14, 6, 14, 6); $themePill.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    $tpText = New-Object System.Windows.Controls.TextBlock
    $tpText.Text = $(if ($isDark) { "DARK THEME · #16181B / #1A1D21" } else { "LIGHT THEME · #FBFAF8 / #F6F5F2" })
    $tpText.FontFamily = $MonoFont; $tpText.FontSize = 11.5; $tpText.FontWeight = [System.Windows.FontWeights]::SemiBold; $tpText.Foreground = $badgeFg
    $themePill.Child = $tpText
    [System.Windows.Controls.Grid]::SetColumn($themePill, 1)
    $hdrGrid.Children.Add($themePill) | Out-Null
    $stack.Children.Add($hdrGrid) | Out-Null

    # ==========================================================
    # SECTION 1: ICON DRAFTS TABLE
    # ==========================================================
    $sec1Title = New-Object System.Windows.Controls.TextBlock
    $sec1Title.Text = "1. 앱 아이콘 시안 (1~6번) · 실제 크기 및 Windows 11 트레이 / 작업 표시줄 미리보기"
    $sec1Title.FontFamily = $DisplayFont; $sec1Title.FontSize = 16; $sec1Title.FontWeight = [System.Windows.FontWeights]::Bold
    $sec1Title.Foreground = $textPrimary; $sec1Title.Margin = New-Object System.Windows.Thickness(2, 0, 0, 10)
    $stack.Children.Add($sec1Title) | Out-Null

    $iconCard = New-Object System.Windows.Controls.Border
    $iconCard.Background = $cardBg; $iconCard.BorderBrush = $cardBorder; $iconCard.BorderThickness = New-Object System.Windows.Thickness(1)
    $iconCard.CornerRadius = New-Object System.Windows.CornerRadius(14); $iconCard.Padding = New-Object System.Windows.Thickness(16, 12, 16, 12)
    $iconCard.Margin = New-Object System.Windows.Thickness(0, 0, 0, 24)
    $iconTable = New-Object System.Windows.Controls.StackPanel
    $iconCard.Child = $iconTable

    # Column Header Row
    $colWidths = @(306, 78, 246, 88, 114, 256, 266)
    $colLabels = @("시안", "큰 보기 (64)", "실제 픽셀 크기 (48 · 32 · 24 · 20 · 16px)", "16px 4× 확대", "작업 표시줄 (24)", "Windows 11 트레이 (16px 실제 크기)", "사이드바 헤더 미리보기 (22px)")

    function New-RowGrid([double[]]$ws) {
        $g = New-Object System.Windows.Controls.Grid
        foreach ($w in $ws) {
            $cd = New-Object System.Windows.Controls.ColumnDefinition
            $cd.Width = New-Object System.Windows.GridLength($w)
            $g.ColumnDefinitions.Add($cd)
        }
        return $g
    }

    $hdrRow = New-RowGrid $colWidths
    $hdrRow.Margin = New-Object System.Windows.Thickness(0, 0, 0, 8)
    for ($i = 0; $i -lt $colLabels.Count; $i++) {
        $tb = New-Object System.Windows.Controls.TextBlock
        $tb.Text = $colLabels[$i]; $tb.FontFamily = $UiFont; $tb.FontSize = 11.5; $tb.FontWeight = [System.Windows.FontWeights]::SemiBold
        $tb.Foreground = $textTert; $tb.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        if ($i -gt 0) { $tb.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center }
        [System.Windows.Controls.Grid]::SetColumn($tb, $i)
        $hdrRow.Children.Add($tb) | Out-Null
    }
    $iconTable.Children.Add($hdrRow) | Out-Null

    $rowIdx = 0
    foreach ($d in $IconDrafts) {
        if ($rowIdx -gt 0) {
            $sep = New-Object System.Windows.Controls.Border
            $sep.Height = 1; $sep.Background = $divider; $sep.Margin = New-Object System.Windows.Thickness(0, 4, 0, 4)
            $iconTable.Children.Add($sep) | Out-Null
        }
        $rowIdx++

        $rg = New-RowGrid $colWidths
        $rg.Height = 76
        if ($null -eq $d.Folder) {
            $rg.Background = $subSurface
        }

        # Col 0: Number badge + Name + Sub
        $c0 = New-Object System.Windows.Controls.StackPanel
        $c0.Orientation = [System.Windows.Controls.Orientation]::Horizontal
        $c0.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $c0.Margin = New-Object System.Windows.Thickness(6, 0, 8, 0)

        $nb = New-Object System.Windows.Controls.Border
        $nb.Width = 38; $nb.Height = 28; $nb.CornerRadius = New-Object System.Windows.CornerRadius(8)
        $nb.Background = $(if ($null -eq $d.Folder) { $baseBadgeBg } else { $badgeBg })
        $nb.Margin = New-Object System.Windows.Thickness(0, 0, 12, 0)
        $nbTxt = New-Object System.Windows.Controls.TextBlock
        $nbTxt.Text = $(if ($null -eq $d.Folder) { "현재" } else { "#" + $d.Num })
        $nbTxt.FontFamily = $DisplayFont; $nbTxt.FontSize = 13; $nbTxt.FontWeight = [System.Windows.FontWeights]::Bold
        $nbTxt.Foreground = $(if ($null -eq $d.Folder) { $baseBadgeFg } else { $badgeFg })
        $nbTxt.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center
        $nbTxt.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $nb.Child = $nbTxt
        $c0.Children.Add($nb) | Out-Null

        $lblStack = New-Object System.Windows.Controls.StackPanel
        $lblStack.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $t1 = New-Object System.Windows.Controls.TextBlock
        $t1.Text = $d.Name; $t1.FontFamily = $UiFont; $t1.FontSize = 13.5; $t1.FontWeight = [System.Windows.FontWeights]::Bold; $t1.Foreground = $textPrimary
        $t2 = New-Object System.Windows.Controls.TextBlock
        $t2.Text = $d.Sub; $t2.FontFamily = $UiFont; $t2.FontSize = 11; $t2.Foreground = $textSec; $t2.Margin = New-Object System.Windows.Thickness(0, 2, 0, 0)
        $lblStack.Children.Add($t1) | Out-Null; $lblStack.Children.Add($t2) | Out-Null
        $c0.Children.Add($lblStack) | Out-Null
        [System.Windows.Controls.Grid]::SetColumn($c0, 0)
        $rg.Children.Add($c0) | Out-Null

        # Col 1: 64px preview from 256px
        $src256 = Get-IconBitmapSource $d.Folder 256
        $img64 = New-CrispImage $src256 58 58 $false
        $img64.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center
        $img64.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        [System.Windows.Controls.Grid]::SetColumn($img64, 1)
        $rg.Children.Add($img64) | Out-Null

        # Col 2: Exact 1:1 pixel sizes (48, 32, 24, 20, 16)
        $sizesPanel = New-Object System.Windows.Controls.StackPanel
        $sizesPanel.Orientation = [System.Windows.Controls.Orientation]::Horizontal
        $sizesPanel.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center
        $sizesPanel.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        foreach ($sz in @(48, 32, 24, 20, 16)) {
            $cell = New-Object System.Windows.Controls.StackPanel
            $cell.Margin = New-Object System.Windows.Thickness(6, 0, 6, 0)
            $cell.VerticalAlignment = [System.Windows.VerticalAlignment]::Bottom
            $srcSz = Get-IconBitmapSource $d.Folder $sz
            $im = New-CrispImage $srcSz $sz $sz $true
            $im.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center
            $lb = New-Object System.Windows.Controls.TextBlock
            $lb.Text = "$sz"; $lb.FontFamily = $MonoFont; $lb.FontSize = 9.5; $lb.Foreground = $textTert
            $lb.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $lb.Margin = New-Object System.Windows.Thickness(0, 3, 0, 0)
            $cell.Children.Add($im) | Out-Null; $cell.Children.Add($lb) | Out-Null
            $sizesPanel.Children.Add($cell) | Out-Null
        }
        [System.Windows.Controls.Grid]::SetColumn($sizesPanel, 2)
        $rg.Children.Add($sizesPanel) | Out-Null

        # Col 3: 4x zoomed 16px pixel-grid view (64x64 NearestNeighbor)
        $src16 = Get-IconBitmapSource $d.Folder 16
        $zoomBorder = New-Object System.Windows.Controls.Border
        $zoomBorder.Width = 66; $zoomBorder.Height = 66; $zoomBorder.CornerRadius = New-Object System.Windows.CornerRadius(6)
        $zoomBorder.Background = $taskbarBg; $zoomBorder.BorderBrush = $taskbarLine; $zoomBorder.BorderThickness = New-Object System.Windows.Thickness(1)
        $zoomBorder.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $zoomBorder.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $zoomBorder.Child = New-CrispImage $src16 64 64 $true
        [System.Windows.Controls.Grid]::SetColumn($zoomBorder, 3)
        $rg.Children.Add($zoomBorder) | Out-Null

        # Col 4: Taskbar 24px pinned app slot
        $tbSlotWrap = New-Object System.Windows.Controls.Border
        $tbSlotWrap.Width = 96; $tbSlotWrap.Height = 46; $tbSlotWrap.CornerRadius = New-Object System.Windows.CornerRadius(8)
        $tbSlotWrap.Background = $taskbarBg; $tbSlotWrap.BorderBrush = $taskbarLine; $tbSlotWrap.BorderThickness = New-Object System.Windows.Thickness(1)
        $tbSlotWrap.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $tbSlotWrap.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $tbInner = New-Object System.Windows.Controls.StackPanel
        $tbInner.Orientation = [System.Windows.Controls.Orientation]::Horizontal
        $tbInner.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $tbInner.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $activeBox = New-Object System.Windows.Controls.Border
        $activeBox.Width = 40; $activeBox.Height = 36; $activeBox.CornerRadius = New-Object System.Windows.CornerRadius(5)
        $activeBox.Background = $trayHover
        $activeStack = New-Object System.Windows.Controls.StackPanel
        $activeStack.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $src24 = Get-IconBitmapSource $d.Folder 24
        $im24 = New-CrispImage $src24 24 24 $true
        $im24.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center
        $pillDot = New-Object System.Windows.Controls.Border
        $pillDot.Width = 14; $pillDot.Height = 2.5; $pillDot.CornerRadius = New-Object System.Windows.CornerRadius(1.5)
        $pillDot.Background = New-SolidBrush $(if ($isDark) { "#4CE0A0" } else { "#178C5C" })
        $pillDot.Margin = New-Object System.Windows.Thickness(0, 3, 0, 0); $pillDot.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center
        $activeStack.Children.Add($im24) | Out-Null; $activeStack.Children.Add($pillDot) | Out-Null
        $activeBox.Child = $activeStack
        $tbInner.Children.Add($activeBox) | Out-Null
        $tbSlotWrap.Child = $tbInner
        [System.Windows.Controls.Grid]::SetColumn($tbSlotWrap, 4)
        $rg.Children.Add($tbSlotWrap) | Out-Null

        # Col 5: Realistic Windows 11 System Tray Strip (16px icon next to chevron, wifi, volume, clock)
        $trayBar = New-Object System.Windows.Controls.Border
        $trayBar.Width = 236; $trayBar.Height = 42; $trayBar.CornerRadius = New-Object System.Windows.CornerRadius(8)
        $trayBar.Background = $taskbarBg; $trayBar.BorderBrush = $taskbarLine; $trayBar.BorderThickness = New-Object System.Windows.Thickness(1)
        $trayBar.Padding = New-Object System.Windows.Thickness(12, 0, 12, 0)
        $trayBar.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $trayBar.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $trayItems = New-Object System.Windows.Controls.StackPanel
        $trayItems.Orientation = [System.Windows.Controls.Orientation]::Horizontal
        $trayItems.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right
        $trayItems.VerticalAlignment = [System.Windows.VerticalAlignment]::Center

        $chev = New-Object System.Windows.Controls.TextBlock
        $chev.Text = [char]0xE70E; $chev.FontFamily = $IconFont; $chev.FontSize = 11; $chev.Foreground = $taskbarFg
        $chev.VerticalAlignment = [System.Windows.VerticalAlignment]::Center; $chev.Margin = New-Object System.Windows.Thickness(0, 0, 10, 0)
        $trayItems.Children.Add($chev) | Out-Null

        $traySlot = New-Object System.Windows.Controls.Border
        $traySlot.Width = 28; $traySlot.Height = 28; $traySlot.CornerRadius = New-Object System.Windows.CornerRadius(4)
        $traySlot.Background = $trayHover; $traySlot.Margin = New-Object System.Windows.Thickness(0, 0, 10, 0)
        $traySlot.Child = New-CrispImage $src16 16 16 $true
        $trayItems.Children.Add($traySlot) | Out-Null

        foreach ($glyph in @([char]0xE701, [char]0xE767)) {
            $gTb = New-Object System.Windows.Controls.TextBlock
            $gTb.Text = $glyph; $gTb.FontFamily = $IconFont; $gTb.FontSize = 13; $gTb.Foreground = $taskbarFg
            $gTb.VerticalAlignment = [System.Windows.VerticalAlignment]::Center; $gTb.Margin = New-Object System.Windows.Thickness(0, 0, 10, 0)
            $trayItems.Children.Add($gTb) | Out-Null
        }

        $clk = New-Object System.Windows.Controls.StackPanel
        $clk.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $clk1 = New-Object System.Windows.Controls.TextBlock
        $clk1.Text = "오후 4:00"; $clk1.FontFamily = $UiFont; $clk1.FontSize = 10.5; $clk1.Foreground = $taskbarFg; $clk1.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right
        $clk2 = New-Object System.Windows.Controls.TextBlock
        $clk2.Text = "2026-12-02"; $clk2.FontFamily = $UiFont; $clk2.FontSize = 10; $clk2.Foreground = $taskbarFg; $clk2.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right
        $clk.Children.Add($clk1) | Out-Null; $clk.Children.Add($clk2) | Out-Null
        $trayItems.Children.Add($clk) | Out-Null
        $trayBar.Child = $trayItems
        [System.Windows.Controls.Grid]::SetColumn($trayBar, 5)
        $rg.Children.Add($trayBar) | Out-Null

        # Col 6: Sidebar Header Mockup (22px icon + AIUsageMonitor in MainWindow NavBg)
        $navMock = New-Object System.Windows.Controls.Border
        $navMock.Width = 240; $navMock.Height = 46; $navMock.CornerRadius = New-Object System.Windows.CornerRadius(8)
        $navMock.Background = $navBg; $navMock.BorderBrush = $cardBorder; $navMock.BorderThickness = New-Object System.Windows.Thickness(1)
        $navMock.Padding = New-Object System.Windows.Thickness(16, 0, 14, 0)
        $navMock.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $navMock.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $navRow = New-Object System.Windows.Controls.StackPanel
        $navRow.Orientation = [System.Windows.Controls.Orientation]::Horizontal; $navRow.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $im22 = New-CrispImage $src24 22 22 $false
        $im22.Margin = New-Object System.Windows.Thickness(0, 0, 10, 0)
        $navRow.Children.Add($im22) | Out-Null
        # Use T1 for preview of drafts 1..6 and T0 for current
        $tPreview = $(if ($null -eq $d.Folder) { $TitleDrafts[0] } else { $TitleDrafts[1] })
        $tElem = & $tPreview.Build $isDark $UiFont 16
        $tElem.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $navRow.Children.Add($tElem) | Out-Null
        $navMock.Child = $navRow
        [System.Windows.Controls.Grid]::SetColumn($navMock, 6)
        $rg.Children.Add($navMock) | Out-Null

        $iconTable.Children.Add($rg) | Out-Null
    }
    $stack.Children.Add($iconCard) | Out-Null

    # ==========================================================
    # SECTION 2: TITLE TEXT COLOR DRAFTS (T1 ~ T6 + Current)
    # ==========================================================
    $sec2Title = New-Object System.Windows.Controls.TextBlock
    $sec2Title.Text = "2. 제목 'AIUsageMonitor' 글자 색 시안 (T1~T6) · WPF 브러시 실제 렌더링 (모든 색 WCAG AA 4.5:1+ 검증)"
    $sec2Title.FontFamily = $DisplayFont; $sec2Title.FontSize = 16; $sec2Title.FontWeight = [System.Windows.FontWeights]::Bold
    $sec2Title.Foreground = $textPrimary; $sec2Title.Margin = New-Object System.Windows.Thickness(2, 0, 0, 10)
    $stack.Children.Add($sec2Title) | Out-Null

    $titleCard = New-Object System.Windows.Controls.Border
    $titleCard.Background = $cardBg; $titleCard.BorderBrush = $cardBorder; $titleCard.BorderThickness = New-Object System.Windows.Thickness(1)
    $titleCard.CornerRadius = New-Object System.Windows.CornerRadius(14); $titleCard.Padding = New-Object System.Windows.Thickness(16, 12, 16, 12)
    $titleCard.Margin = New-Object System.Windows.Thickness(0, 0, 0, 24)
    $titleTable = New-Object System.Windows.Controls.StackPanel
    $titleCard.Child = $titleTable

    $tColWidths = @(300, 320, 340, 400)
    $tColLabels = @("제목 시안", "MainWindow 사이드바 (16px Bold · NavBg)", "TrayPopup 헤더 (17px Bold DisplayFont · PopupBg)", "색상 스와치 & WPF Hex 값")
    $tHdr = New-RowGrid $tColWidths
    $tHdr.Margin = New-Object System.Windows.Thickness(0, 0, 0, 8)
    for ($i = 0; $i -lt $tColLabels.Count; $i++) {
        $tb = New-Object System.Windows.Controls.TextBlock
        $tb.Text = $tColLabels[$i]; $tb.FontFamily = $UiFont; $tb.FontSize = 11.5; $tb.FontWeight = [System.Windows.FontWeights]::SemiBold
        $tb.Foreground = $textTert; $tb.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        if ($i -eq 1 -or $i -eq 2) { $tb.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center }
        [System.Windows.Controls.Grid]::SetColumn($tb, $i)
        $tHdr.Children.Add($tb) | Out-Null
    }
    $titleTable.Children.Add($tHdr) | Out-Null

    $icon1Src24 = Get-IconBitmapSource "01-tricolor-bars" 24
    $tRowIdx = 0
    foreach ($td in $TitleDrafts) {
        if ($tRowIdx -gt 0) {
            $sep = New-Object System.Windows.Controls.Border
            $sep.Height = 1; $sep.Background = $divider; $sep.Margin = New-Object System.Windows.Thickness(0, 4, 0, 4)
            $titleTable.Children.Add($sep) | Out-Null
        }
        $tRowIdx++

        $rg = New-RowGrid $tColWidths
        $rg.Height = 60
        if ($td.IsBaseline) { $rg.Background = $subSurface }

        # Col 0: Badge + Name + Kind
        $c0 = New-Object System.Windows.Controls.StackPanel
        $c0.Orientation = [System.Windows.Controls.Orientation]::Horizontal
        $c0.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $c0.Margin = New-Object System.Windows.Thickness(6, 0, 8, 0)

        $nb = New-Object System.Windows.Controls.Border
        $nb.Width = 38; $nb.Height = 26; $nb.CornerRadius = New-Object System.Windows.CornerRadius(7)
        $nb.Background = $(if ($td.IsBaseline) { $baseBadgeBg } else { $badgeBg })
        $nb.Margin = New-Object System.Windows.Thickness(0, 0, 12, 0)
        $nbTxt = New-Object System.Windows.Controls.TextBlock
        $nbTxt.Text = $(if ($td.IsBaseline) { "현재" } else { $td.Id })
        $nbTxt.FontFamily = $DisplayFont; $nbTxt.FontSize = 12.5; $nbTxt.FontWeight = [System.Windows.FontWeights]::Bold
        $nbTxt.Foreground = $(if ($td.IsBaseline) { $baseBadgeFg } else { $badgeFg })
        $nbTxt.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $nbTxt.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $nb.Child = $nbTxt
        $c0.Children.Add($nb) | Out-Null

        $ls = New-Object System.Windows.Controls.StackPanel
        $ls.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $n1 = New-Object System.Windows.Controls.TextBlock
        $n1.Text = $td.Name; $n1.FontFamily = $UiFont; $n1.FontSize = 13; $n1.FontWeight = [System.Windows.FontWeights]::Bold; $n1.Foreground = $textPrimary
        $n2 = New-Object System.Windows.Controls.TextBlock
        $n2.Text = $td.Kind; $n2.FontFamily = $UiFont; $n2.FontSize = 11; $n2.Foreground = $textSec; $n2.Margin = New-Object System.Windows.Thickness(0, 1, 0, 0)
        $ls.Children.Add($n1) | Out-Null; $ls.Children.Add($n2) | Out-Null
        $c0.Children.Add($ls) | Out-Null
        [System.Windows.Controls.Grid]::SetColumn($c0, 0)
        $rg.Children.Add($c0) | Out-Null

        # Col 1: MainWindow Sidebar Header
        $mwBox = New-Object System.Windows.Controls.Border
        $mwBox.Width = 276; $mwBox.Height = 44; $mwBox.CornerRadius = New-Object System.Windows.CornerRadius(8)
        $mwBox.Background = $navBg; $mwBox.BorderBrush = $cardBorder; $mwBox.BorderThickness = New-Object System.Windows.Thickness(1)
        $mwBox.Padding = New-Object System.Windows.Thickness(16, 0, 14, 0)
        $mwBox.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $mwBox.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $mwRow = New-Object System.Windows.Controls.StackPanel
        $mwRow.Orientation = [System.Windows.Controls.Orientation]::Horizontal; $mwRow.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $mwIcon = New-CrispImage $icon1Src24 22 22 $false
        $mwIcon.Margin = New-Object System.Windows.Thickness(0, 0, 10, 0)
        $mwRow.Children.Add($mwIcon) | Out-Null
        $mwText = & $td.Build $isDark $UiFont 16
        $mwText.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $mwRow.Children.Add($mwText) | Out-Null
        $mwBox.Child = $mwRow
        [System.Windows.Controls.Grid]::SetColumn($mwBox, 1)
        $rg.Children.Add($mwBox) | Out-Null

        # Col 2: TrayPopup Header
        $tpBox = New-Object System.Windows.Controls.Border
        $tpBox.Width = 304; $tpBox.Height = 46; $tpBox.CornerRadius = New-Object System.Windows.CornerRadius(10)
        $tpBox.Background = $popupBg; $tpBox.BorderBrush = $popupBorder; $tpBox.BorderThickness = New-Object System.Windows.Thickness(1)
        $tpBox.Padding = New-Object System.Windows.Thickness(16, 0, 12, 0)
        $tpBox.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $tpBox.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $tpGrid = New-Object System.Windows.Controls.Grid
        $tc1 = New-Object System.Windows.Controls.ColumnDefinition; $tc1.Width = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
        $tc2 = New-Object System.Windows.Controls.ColumnDefinition; $tc2.Width = [System.Windows.GridLength]::Auto
        $tpGrid.ColumnDefinitions.Add($tc1); $tpGrid.ColumnDefinitions.Add($tc2)
        $tpText = & $td.Build $isDark $DisplayFont 17
        $tpText.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $tpGrid.Children.Add($tpText) | Out-Null
        $tpBtns = New-Object System.Windows.Controls.StackPanel
        $tpBtns.Orientation = [System.Windows.Controls.Orientation]::Horizontal; $tpBtns.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        foreach ($gl in @([char]0xE72C, [char]0xE713)) {
            $bt = New-Object System.Windows.Controls.TextBlock
            $bt.Text = $gl; $bt.FontFamily = $IconFont; $bt.FontSize = 13; $bt.Foreground = $textSec
            $bt.Margin = New-Object System.Windows.Thickness(10, 0, 0, 0); $bt.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
            $tpBtns.Children.Add($bt) | Out-Null
        }
        [System.Windows.Controls.Grid]::SetColumn($tpBtns, 1)
        $tpGrid.Children.Add($tpBtns) | Out-Null
        $tpBox.Child = $tpGrid
        [System.Windows.Controls.Grid]::SetColumn($tpBox, 2)
        $rg.Children.Add($tpBox) | Out-Null

        # Col 3: Swatches + Hex text
        $swPanel = New-Object System.Windows.Controls.StackPanel
        $swPanel.Orientation = [System.Windows.Controls.Orientation]::Horizontal
        $swPanel.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $swPanel.Margin = New-Object System.Windows.Thickness(12, 0, 0, 0)
        $swList = $(if ($isDark) { $td.DarkSwatches } else { $td.LightSwatches })
        foreach ($hx in $swList) {
            $dot = New-Object System.Windows.Controls.Border
            $dot.Width = 14; $dot.Height = 14; $dot.CornerRadius = New-Object System.Windows.CornerRadius(4)
            $dot.Background = New-SolidBrush $hx; $dot.BorderBrush = $cardBorder; $dot.BorderThickness = New-Object System.Windows.Thickness(1)
            $dot.Margin = New-Object System.Windows.Thickness(0, 0, 5, 0)
            $swPanel.Children.Add($dot) | Out-Null
        }
        $hxTb = New-Object System.Windows.Controls.TextBlock
        $hxTb.Text = $(if ($isDark) { $td.DarkDesc } else { $td.LightDesc })
        $hxTb.FontFamily = $MonoFont; $hxTb.FontSize = 11.5; $hxTb.Foreground = $textSec
        $hxTb.Margin = New-Object System.Windows.Thickness(6, 0, 0, 0); $hxTb.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $swPanel.Children.Add($hxTb) | Out-Null
        [System.Windows.Controls.Grid]::SetColumn($swPanel, 3)
        $rg.Children.Add($swPanel) | Out-Null

        $titleTable.Children.Add($rg) | Out-Null
    }
    $stack.Children.Add($titleCard) | Out-Null

    # ==========================================================
    # SECTION 3: RECOMMENDED PAIRINGS (Icon + Title Together)
    # ==========================================================
    $sec3Title = New-Object System.Windows.Controls.TextBlock
    $sec3Title.Text = "3. 추천 조합 미리보기 (아이콘 + 제목 헤더 조합)"
    $sec3Title.FontFamily = $DisplayFont; $sec3Title.FontSize = 16; $sec3Title.FontWeight = [System.Windows.FontWeights]::Bold
    $sec3Title.Foreground = $textPrimary; $sec3Title.Margin = New-Object System.Windows.Thickness(2, 0, 0, 10)
    $stack.Children.Add($sec3Title) | Out-Null

    $pairGrid = New-Object System.Windows.Controls.Grid
    for ($i = 0; $i -lt 3; $i++) {
        $pc = New-Object System.Windows.Controls.ColumnDefinition
        $pc.Width = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
        $pairGrid.ColumnDefinitions.Add($pc)
    }

    $pairings = @(
        @{ Tag = "추천 1 · 가장 균형 잡힌 업그레이드"; Label = "아이콘 #1 (트라이컬러 바) + 제목 T6 (AI 듀오 그라데이션)"; Folder = "01-tricolor-bars"; TitleIdx = 6 },
        @{ Tag = "추천 2 · 앱 UI 정체성 일체형"; Label = "아이콘 #3 (호라이즌 쿼터 필) + 제목 T1 (AI 에메랄드)"; Folder = "03-quota-pills"; TitleIdx = 1 },
        @{ Tag = "대안 · 네이티브 트레이 감성"; Label = "아이콘 #5 (오픈 실루엣) + 제목 T2 (에메랄드→인디고)"; Folder = "05-ai-spark-meter"; TitleIdx = 2 }
    )

    for ($p = 0; $p -lt $pairings.Count; $p++) {
        $pr = $pairings[$p]
        $pCard = New-Object System.Windows.Controls.Border
        $pCard.Background = $cardBg; $pCard.BorderBrush = $cardBorder; $pCard.BorderThickness = New-Object System.Windows.Thickness(1)
        $pCard.CornerRadius = New-Object System.Windows.CornerRadius(12); $pCard.Padding = New-Object System.Windows.Thickness(18, 14, 18, 16)
        $pCard.Margin = New-Object System.Windows.Thickness($(if ($p -eq 0) { 0 } else { 8 }), 0, $(if ($p -eq 2) { 0 } else { 8 }), 0)

        $ps = New-Object System.Windows.Controls.StackPanel
        $tagTb = New-Object System.Windows.Controls.TextBlock
        $tagTb.Text = $pr.Tag; $tagTb.FontFamily = $UiFont; $tagTb.FontSize = 11.5; $tagTb.FontWeight = [System.Windows.FontWeights]::Bold; $tagTb.Foreground = $badgeFg
        $lblTb = New-Object System.Windows.Controls.TextBlock
        $lblTb.Text = $pr.Label; $lblTb.FontFamily = $UiFont; $lblTb.FontSize = 12.5; $lblTb.Foreground = $textSec; $lblTb.Margin = New-Object System.Windows.Thickness(0, 2, 0, 12)
        $ps.Children.Add($tagTb) | Out-Null; $ps.Children.Add($lblTb) | Out-Null

        # Mock combined app header bar + tray pill
        $mockWrap = New-Object System.Windows.Controls.Border
        $mockWrap.Background = $navBg; $mockWrap.BorderBrush = $cardBorder; $mockWrap.BorderThickness = New-Object System.Windows.Thickness(1)
        $mockWrap.CornerRadius = New-Object System.Windows.CornerRadius(10); $mockWrap.Padding = New-Object System.Windows.Thickness(14, 12, 14, 12)
        $mockRow = New-Object System.Windows.Controls.Grid
        $mc1 = New-Object System.Windows.Controls.ColumnDefinition; $mc1.Width = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
        $mc2 = New-Object System.Windows.Controls.ColumnDefinition; $mc2.Width = [System.Windows.GridLength]::Auto
        $mockRow.ColumnDefinitions.Add($mc1); $mockRow.ColumnDefinitions.Add($mc2)

        $hLeft = New-Object System.Windows.Controls.StackPanel
        $hLeft.Orientation = [System.Windows.Controls.Orientation]::Horizontal; $hLeft.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $pSrc32 = Get-IconBitmapSource $pr.Folder 32
        $pIm24 = New-CrispImage $pSrc32 24 24 $false
        $pIm24.Margin = New-Object System.Windows.Thickness(0, 0, 10, 0)
        $hLeft.Children.Add($pIm24) | Out-Null
        $pTitle = & ($TitleDrafts[$pr.TitleIdx].Build) $isDark $DisplayFont 17
        $pTitle.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $hLeft.Children.Add($pTitle) | Out-Null
        $mockRow.Children.Add($hLeft) | Out-Null

        # Mini tray preview on right
        $miniTray = New-Object System.Windows.Controls.Border
        $miniTray.Background = $taskbarBg; $miniTray.BorderBrush = $taskbarLine; $miniTray.BorderThickness = New-Object System.Windows.Thickness(1)
        $miniTray.CornerRadius = New-Object System.Windows.CornerRadius(6); $miniTray.Padding = New-Object System.Windows.Thickness(8, 5, 8, 5)
        $mtRow = New-Object System.Windows.Controls.StackPanel
        $mtRow.Orientation = [System.Windows.Controls.Orientation]::Horizontal; $mtRow.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $pSrc16 = Get-IconBitmapSource $pr.Folder 16
        $mtRow.Children.Add((New-CrispImage $pSrc16 16 16 $true)) | Out-Null
        $mtLbl = New-Object System.Windows.Controls.TextBlock
        $mtLbl.Text = "16px"; $mtLbl.FontFamily = $MonoFont; $mtLbl.FontSize = 10; $mtLbl.Foreground = $textTert
        $mtLbl.Margin = New-Object System.Windows.Thickness(6, 0, 0, 0); $mtLbl.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $mtRow.Children.Add($mtLbl) | Out-Null
        $miniTray.Child = $mtRow
        [System.Windows.Controls.Grid]::SetColumn($miniTray, 1)
        $mockRow.Children.Add($miniTray) | Out-Null

        $mockWrap.Child = $mockRow
        $ps.Children.Add($mockWrap) | Out-Null
        $pCard.Child = $ps

        [System.Windows.Controls.Grid]::SetColumn($pCard, $p)
        $pairGrid.Children.Add($pCard) | Out-Null
    }
    $stack.Children.Add($pairGrid) | Out-Null

    # Measure, Arrange & Render to PNG
    $root.Measure((New-Object System.Windows.Size(1480, 4000)))
    $finalH = [int][Math]::Ceiling($root.DesiredSize.Height)
    $root.Arrange((New-Object System.Windows.Rect(0, 0, 1480, $finalH)))
    $root.UpdateLayout()

    $rtb = New-Object System.Windows.Media.Imaging.RenderTargetBitmap(1480, $finalH, 96, 96, [System.Windows.Media.PixelFormats]::Pbgra32)
    $rtb.Render($root)

    $enc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($rtb))
    $fs = [System.IO.File]::Create($outPng)
    try { $enc.Save($fs) } finally { $fs.Dispose() }
    Write-Output ("비교 시트 생성 완료: {0} ({1}x{2})" -f $outPng, 1480, $finalH)
}

Render-OverviewSheet $false (Join-Path $OutRoot "overview-light.png")
Render-OverviewSheet $true  (Join-Path $OutRoot "overview-dark.png")
