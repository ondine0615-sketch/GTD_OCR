using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenLens.Native;

namespace ScreenLens.Capture;

/// <summary>BGRA 32비트 픽셀 배열 (stride = W*4). 캡처, OCR 입력, 색 추출에 같이 쓴다.</summary>
public sealed class PixelBuffer
{
    public int W { get; }
    public int H { get; }
    public int Stride => W * 4;
    public byte[] Bgra { get; }

    public PixelBuffer(int w, int h, byte[] bgra) { W = w; H = h; Bgra = bgra; }

    /// <summary>화면의 물리 픽셀 영역을 캡처한다. 캡처 제외(WDA_EXCLUDEFROMCAPTURE) 창은 찍히지 않는다.</summary>
    internal static PixelBuffer CaptureScreen(Win32.RECT r)
    {
        using var bmp = new Bitmap(r.Width, r.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
            g.CopyFromScreen(r.Left, r.Top, 0, 0, new System.Drawing.Size(r.Width, r.Height), CopyPixelOperation.SourceCopy);
        return FromBitmap(bmp);
    }

    private static PixelBuffer FromBitmap(Bitmap bmp)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            var w = bmp.Width; var h = bmp.Height;
            var buf = new byte[w * h * 4];
            for (var y = 0; y < h; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, buf, y * w * 4, w * 4);
            for (var i = 3; i < buf.Length; i += 4) buf[i] = 255; // 알파는 항상 불투명
            return new PixelBuffer(w, h, buf);
        }
        finally { bmp.UnlockBits(data); }
    }

    public PixelBuffer Crop(int x, int y, int w, int h)
    {
        x = Math.Clamp(x, 0, W - 1); y = Math.Clamp(y, 0, H - 1);
        w = Math.Clamp(w, 1, W - x); h = Math.Clamp(h, 1, H - y);
        var buf = new byte[w * h * 4];
        for (var row = 0; row < h; row++)
            Buffer.BlockCopy(Bgra, ((y + row) * W + x) * 4, buf, row * w * 4, w * 4);
        return new PixelBuffer(w, h, buf);
    }

    /// <summary>글자가 작을 때 OCR 정확도를 올리기 위한 확대 (고품질 바이큐빅).</summary>
    public PixelBuffer Scale(double factor)
    {
        var nw = (int)Math.Round(W * factor); var nh = (int)Math.Round(H * factor);
        var handle = GCHandle.Alloc(Bgra, GCHandleType.Pinned);
        try
        {
            using var src = new Bitmap(W, H, Stride, System.Drawing.Imaging.PixelFormat.Format32bppArgb, handle.AddrOfPinnedObject());
            using var dst = new Bitmap(nw, nh, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(src, 0, 0, nw, nh);
            }
            return FromBitmap(dst);
        }
        finally { handle.Free(); }
    }

    public BitmapSource ToBitmapSource()
    {
        var bs = BitmapSource.Create(W, H, 96, 96, PixelFormats.Bgr32, null, Bgra, Stride);
        bs.Freeze();
        return bs;
    }

    public (byte B, byte G, byte R) At(int x, int y)
    {
        var i = (Math.Clamp(y, 0, H - 1) * W + Math.Clamp(x, 0, W - 1)) * 4;
        return (Bgra[i], Bgra[i + 1], Bgra[i + 2]);
    }
}
