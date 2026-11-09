using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace MhtmlShellHelper;

public static class ThumbnailScaler
{
    public static Bitmap Scale(Bitmap src, int cx, string method)
    {
        double srcAspect = (double)src.Width / src.Height;
        int dw, dh;
        if (srcAspect >= 1.0) { dw = cx; dh = (int)(cx / srcAspect); }
        else { dh = cx; dw = (int)(cx * srcAspect); }
        if (dw < 1) dw = 1;
        if (dh < 1) dh = 1;
        int dx = (cx - dw) / 2;
        int dy = (cx - dh) / 2;

        var dst = new Bitmap(cx, cx);
        using (var g = Graphics.FromImage(dst))
        {
            g.Clear(Color.White);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            if (method == "firefox2x")
            {
                // Firefox PageThumbUtils approach: render to 2x target first, then downscale 50%.
                // Reduces jaggies vs direct one-step scaling.
                int midW = Math.Max(1, dw * 2);
                int midH = Math.Max(1, dh * 2);
                using var mid = new Bitmap(midW, midH);
                using (var mg = Graphics.FromImage(mid))
                {
                    mg.Clear(Color.White);
                    mg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    mg.SmoothingMode = SmoothingMode.HighQuality;
                    mg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    mg.DrawImage(src, 0, 0, midW, midH);
                }
                g.DrawImage(mid, dx, dy, dw, dh);
            }
            else
            {
                // direct: one-step scale from source to target
                g.DrawImage(src, dx, dy, dw, dh);
            }
        }
        return dst;
    }
}

