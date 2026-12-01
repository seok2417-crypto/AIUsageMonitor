# AIUsageMonitor 아이콘(.ico) 생성 스크립트 — 시안 #1 (트라이컬러 쿼터 바)
# 크기별(16, 20, 24, 32, 40, 48, 64, 256) 정수 픽셀 격자 정렬 PNG 프레임을 하나의 ICO로 묶는다.
param([string]$Out = "$PSScriptRoot\..\src\AIUsageMonitor\Assets\app.ico")

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing

$rendererCode = @'
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace AppIconBuilder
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

    public sealed class PixelCanvas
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

        public void FillSdf(Func<double, double, double> sdf, Func<double, double, Rgba> colorFn, int aa)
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

        public byte[] ToPngBytes()
        {
            using (var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppArgb))
            {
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
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    return ms.ToArray();
                }
            }
        }
    }

    public static class TricolorBarsIcon
    {
        public static byte[] RenderPngFrame(int s)
        {
            var c = new PixelCanvas(s, s);
            double tileR;
            double rim;
            int[] xs;
            int bw;
            int yTopTrack;
            int yBot;
            int[] hs;
            double brTop;
            double brBot;
            bool showTrack;

            if (s == 16)
            {
                // 3 + 2 + 2 + 2 + 2 + 2 + 3 = 16
                tileR = 3.0; rim = 1.0;
                xs = new[] { 3, 7, 11 }; bw = 2; yTopTrack = 3; yBot = 13; hs = new[] { 5, 10, 7 };
                brTop = 0; brBot = 0; showTrack = false;
            }
            else if (s == 20)
            {
                // 3 + 4 + 1 + 4 + 1 + 4 + 3 = 20
                tileR = 4.0; rim = 1.0;
                xs = new[] { 3, 8, 13 }; bw = 4; yTopTrack = 4; yBot = 16; hs = new[] { 6, 12, 9 };
                brTop = 0; brBot = 0; showTrack = false;
            }
            else if (s == 24)
            {
                // 4 + 4 + 2 + 4 + 2 + 4 + 4 = 24
                tileR = 5.0; rim = 1.0;
                xs = new[] { 4, 10, 16 }; bw = 4; yTopTrack = 5; yBot = 19; hs = new[] { 7, 14, 10 };
                brTop = 1.0; brBot = 0.5; showTrack = false;
            }
            else if (s == 32)
            {
                // 5 + 6 + 2 + 6 + 2 + 6 + 5 = 32
                tileR = 7.0; rim = 1.2;
                xs = new[] { 5, 13, 21 }; bw = 6; yTopTrack = 6; yBot = 26; hs = new[] { 10, 20, 14 };
                brTop = 2.0; brBot = 1.0; showTrack = true;
            }
            else if (s == 40)
            {
                // 6 + 8 + 2 + 8 + 2 + 8 + 6 = 40
                tileR = 8.8; rim = 1.2;
                xs = new[] { 6, 16, 26 }; bw = 8; yTopTrack = 8; yBot = 32; hs = new[] { 12, 24, 17 };
                brTop = 2.5; brBot = 1.2; showTrack = true;
            }
            else if (s == 48)
            {
                // 8 + 8 + 4 + 8 + 4 + 8 + 8 = 48
                tileR = 10.5; rim = 1.2;
                xs = new[] { 8, 20, 32 }; bw = 8; yTopTrack = 9; yBot = 39; hs = new[] { 14, 30, 21 };
                brTop = 3.0; brBot = 1.5; showTrack = true;
            }
            else if (s == 64)
            {
                // 10 + 12 + 4 + 12 + 4 + 12 + 10 = 64
                tileR = 14.0; rim = 1.6;
                xs = new[] { 10, 26, 42 }; bw = 12; yTopTrack = 12; yBot = 52; hs = new[] { 19, 40, 28 };
                brTop = 3.8; brBot = 2.0; showTrack = true;
            }
            else // 256
            {
                // 44 + 44 + 18 + 44 + 18 + 44 + 44 = 256
                tileR = 54.0; rim = 4.0;
                xs = new[] { 44, 106, 168 }; bw = 44; yTopTrack = 48; yBot = 208; hs = new[] { 76, 160, 112 };
                brTop = 14.0; brBot = 8.0; showTrack = true;
            }

            c.DrawTile(0, tileR, Rgba.Hex("#1E2630"), Rgba.Hex("#11161C"), Rgba.Hex("#3E4C5C"), Rgba.Hex("#232C36"), rim);

            if (showTrack)
            {
                Rgba trackTop = Rgba.Hex("#27323F");
                Rgba trackBot = Rgba.Hex("#202933");
                for (int i = 0; i < 3; i++)
                {
                    c.DrawBar(xs[i], yTopTrack, xs[i] + bw, yBot, brTop, brBot, trackTop, trackBot);
                }
            }

            Rgba[] tops = { Rgba.Hex("#4FE6A2"), Rgba.Hex("#FFA057"), Rgba.Hex("#A89FFF") };
            Rgba[] bots = { Rgba.Hex("#22A36B"), Rgba.Hex("#D96220"), Rgba.Hex("#645AD6") };
            for (int i = 0; i < 3; i++)
            {
                c.DrawBar(xs[i], yBot - hs[i], xs[i] + bw, yBot, brTop, brBot, tops[i], bots[i]);
            }

            return c.ToPngBytes();
        }
    }
}
'@

if (-not ('AppIconBuilder.TricolorBarsIcon' -as [type])) {
    Add-Type -TypeDefinition $rendererCode -ReferencedAssemblies System.Drawing
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$frames = $sizes | ForEach-Object { , ([AppIconBuilder.TricolorBarsIcon]::RenderPngFrame($_)) }

$outDir = Split-Path -Parent $Out
if ($outDir -and -not (Test-Path $outDir)) {
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
}

$fs = [System.IO.File]::Create($Out)
try {
    $bw = New-Object System.IO.BinaryWriter $fs
    $bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $s = $sizes[$i]; $d = $frames[$i]
        $dim = [byte]($(if ($s -ge 256) { 0 } else { $s }))
        $bw.Write($dim); $bw.Write($dim)
        $bw.Write([byte]0); $bw.Write([byte]0)
        $bw.Write([UInt16]1); $bw.Write([UInt16]32)
        $bw.Write([UInt32]$d.Length); $bw.Write([UInt32]$offset)
        $offset += $d.Length
    }
    foreach ($d in $frames) { $bw.Write($d) }
    $bw.Flush()
} finally {
    $fs.Dispose()
}

Write-Output "생성: $Out (프레임: $($sizes -join ', '))"
