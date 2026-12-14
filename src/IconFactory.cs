using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace TitleScroll
{
    internal static class IconFactory
    {
        public static Bitmap RenderIconBitmap(int size, bool active)
        {
            Bitmap bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);

                float s = size;
                float pad = Math.Max(1f, s * 0.08f);
                float w = s - pad * 2f;
                float h = s - pad * 2f;
                float r = Math.Max(2f, s * 0.16f);
                float headerH = Math.Max(4f, h * 0.34f);

                Color accent = active ? Color.FromArgb(255, 0, 120, 212) : Color.FromArgb(255, 130, 136, 144);
                Color bodyFill = active ? Color.FromArgb(255, 245, 249, 255) : Color.FromArgb(255, 232, 234, 237);
                Color border = active ? Color.FromArgb(255, 0, 90, 168) : Color.FromArgb(255, 96, 102, 110);
                Color arrowColor = active ? Color.FromArgb(255, 0, 102, 184) : Color.FromArgb(255, 110, 115, 122);

                RectangleF outer = new RectangleF(pad, pad, w, h);
                using (GraphicsPath outerPath = CreateRoundedRect(outer, r))
                {
                    using (SolidBrush bodyBrush = new SolidBrush(bodyFill))
                    {
                        g.FillPath(bodyBrush, outerPath);
                    }

                    Region oldClip = g.Clip;
                    g.SetClip(outerPath);
                    using (SolidBrush headerBrush = new SolidBrush(accent))
                    {
                        g.FillRectangle(headerBrush, pad, pad, w, headerH);
                    }
                    g.Clip = oldClip;

                    // Three tiny window dots in titlebar when size >= 24
                    if (size >= 24)
                    {
                        float dotR = Math.Max(1.2f, s * 0.045f);
                        float dotY = pad + headerH * 0.5f;
                        float startX = pad + s * 0.14f;
                        float stepX = dotR * 3.1f;
                        using (SolidBrush dotBrush = new SolidBrush(Color.FromArgb(230, 255, 255, 255)))
                        {
                            for (int i = 0; i < 3; i++)
                            {
                                float cx = startX + i * stepX;
                                g.FillEllipse(dotBrush, cx - dotR, dotY - dotR, dotR * 2f, dotR * 2f);
                            }
                        }
                    }

                    // Draw up/down scroll arrows in window body
                    float bodyTop = pad + headerH;
                    float bodyH = h - headerH;
                    float midX = pad + w * 0.5f;
                    float arrowW = w * 0.44f;
                    float arrowH = bodyH * 0.28f;
                    float gap = Math.Max(1.2f, bodyH * 0.12f);
                    float centerY = bodyTop + bodyH * 0.5f;

                    using (SolidBrush arrowBrush = new SolidBrush(arrowColor))
                    {
                        PointF[] upTri = new PointF[]
                        {
                            new PointF(midX, centerY - gap * 0.5f - arrowH),
                            new PointF(midX - arrowW * 0.5f, centerY - gap * 0.5f),
                            new PointF(midX + arrowW * 0.5f, centerY - gap * 0.5f)
                        };
                        g.FillPolygon(arrowBrush, upTri);

                        PointF[] downTri = new PointF[]
                        {
                            new PointF(midX, centerY + gap * 0.5f + arrowH),
                            new PointF(midX - arrowW * 0.5f, centerY + gap * 0.5f),
                            new PointF(midX + arrowW * 0.5f, centerY + gap * 0.5f)
                        };
                        g.FillPolygon(arrowBrush, downTri);
                    }

                    float penWidth = Math.Max(1f, s * 0.06f);
                    using (Pen borderPen = new Pen(border, penWidth))
                    {
                        g.DrawPath(borderPen, outerPath);
                    }
                }
            }
            return bmp;
        }

        public static Icon CreateTrayIcon(bool active)
        {
            using (Bitmap bmp = RenderIconBitmap(32, active))
            {
                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (Icon temp = Icon.FromHandle(hIcon))
                    {
                        return (Icon)temp.Clone();
                    }
                }
                finally
                {
                    NativeMethods.DestroyIcon(hIcon);
                }
            }
        }

        public static void SaveMultiSizeIco(string outputPath)
        {
            int[] sizes = new int[] { 16, 24, 32, 48, 256 };
            byte[][] pngImages = new byte[sizes.Length][];

            for (int i = 0; i < sizes.Length; i++)
            {
                using (Bitmap bmp = RenderIconBitmap(sizes[i], true))
                using (MemoryStream ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    pngImages[i] = ms.ToArray();
                }
            }

            using (FileStream fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write))
            using (BinaryWriter bw = new BinaryWriter(fs))
            {
                // ICONDIR header
                bw.Write((ushort)0);               // Reserved
                bw.Write((ushort)1);               // Type: Icon
                bw.Write((ushort)sizes.Length);    // Count

                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    int sz = sizes[i];
                    bw.Write((byte)(sz >= 256 ? 0 : sz)); // Width (0 means 256)
                    bw.Write((byte)(sz >= 256 ? 0 : sz)); // Height
                    bw.Write((byte)0);                    // Color count
                    bw.Write((byte)0);                    // Reserved
                    bw.Write((ushort)1);                  // Planes
                    bw.Write((ushort)32);                 // BitCount
                    bw.Write((uint)pngImages[i].Length);  // BytesInRes
                    bw.Write((uint)offset);               // ImageOffset
                    offset += pngImages[i].Length;
                }

                for (int i = 0; i < sizes.Length; i++)
                {
                    bw.Write(pngImages[i]);
                }
            }
        }

        private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
        {
            float d = radius * 2f;
            GraphicsPath path = new GraphicsPath();
            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
