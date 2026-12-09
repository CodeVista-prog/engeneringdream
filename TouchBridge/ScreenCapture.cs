using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TouchBridge;

internal static class ScreenCapture
{
    private const int VirtualScreenX = 76;
    private const int VirtualScreenY = 77;
    private const int VirtualScreenWidth = 78;
    private const int VirtualScreenHeight = 79;
    private const uint SourceCopy = 0x00CC0020;
    private const uint DibRgbColors = 0;
    private const uint BitmapRgb = 0;
    private const int Halftone = 4;

    public static byte[] CaptureJpeg()
    {
        int sourceX = GetSystemMetrics(VirtualScreenX);
        int sourceY = GetSystemMetrics(VirtualScreenY);
        int sourceWidth = GetSystemMetrics(VirtualScreenWidth);
        int sourceHeight = GetSystemMetrics(VirtualScreenHeight);
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            throw new InvalidOperationException("Die Bildschirmabmessungen konnten nicht ermittelt werden.");
        }

        double scale = Math.Min(1, Math.Min(1280d / sourceWidth, 800d / sourceHeight));
        int width = Math.Max(1, (int)Math.Round(sourceWidth * scale));
        int height = Math.Max(1, (int)Math.Round(sourceHeight * scale));
        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Bildschirmzugriff fehlgeschlagen.");
        }

        IntPtr memoryDc = IntPtr.Zero;
        IntPtr bitmap = IntPtr.Zero;
        IntPtr originalBitmap = IntPtr.Zero;
        try
        {
            memoryDc = CreateCompatibleDC(screenDc);
            bitmap = CreateCompatibleBitmap(screenDc, width, height);
            if (memoryDc == IntPtr.Zero || bitmap == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Bildschirmabbild konnte nicht angelegt werden.");
            }

            originalBitmap = SelectObject(memoryDc, bitmap);
            if (originalBitmap == IntPtr.Zero || originalBitmap == new IntPtr(-1))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Bildschirmabbild konnte nicht aktiviert werden.");
            }

            SetStretchBltMode(memoryDc, Halftone);
            if (!StretchBlt(
                    memoryDc, 0, 0, width, height,
                    screenDc, sourceX, sourceY, sourceWidth, sourceHeight,
                    SourceCopy))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Bildschirm konnte nicht aufgenommen werden.");
            }

            SelectObject(memoryDc, originalBitmap);
            originalBitmap = IntPtr.Zero;

            var info = new BitmapInfo
            {
                Header = new BitmapInfoHeader
                {
                    Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    Width = width,
                    Height = -height,
                    Planes = 1,
                    BitCount = 32,
                    Compression = BitmapRgb,
                    ImageSize = (uint)(width * height * 4)
                }
            };
            byte[] pixels = new byte[width * height * 4];
            if (GetDIBits(memoryDc, bitmap, 0, (uint)height, pixels, ref info, DibRgbColors) == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Bildschirmdaten konnten nicht gelesen werden.");
            }

            BitmapSource source = BitmapSource.Create(
                width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            source.Freeze();
            var encoder = new JpegBitmapEncoder { QualityLevel = 54 };
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var output = new MemoryStream();
            encoder.Save(output);
            return output.ToArray();
        }
        finally
        {
            if (originalBitmap != IntPtr.Zero)
            {
                SelectObject(memoryDc, originalBitmap);
            }

            if (bitmap != IntPtr.Zero)
            {
                DeleteObject(bitmap);
            }

            if (memoryDc != IntPtr.Zero)
            {
                DeleteDC(memoryDc);
            }

            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int ReleaseDC(IntPtr window, IntPtr deviceContext);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr deviceContext);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(IntPtr deviceContext);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr deviceContext, int width, int height);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr deviceContext, IntPtr graphicsObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr graphicsObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool StretchBlt(
        IntPtr destinationDc, int destinationX, int destinationY, int destinationWidth, int destinationHeight,
        IntPtr sourceDc, int sourceX, int sourceY, int sourceWidth, int sourceHeight, uint rasterOperation);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int SetStretchBltMode(IntPtr deviceContext, int stretchMode);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetDIBits(
        IntPtr deviceContext, IntPtr bitmap, uint startScanLine, uint scanLineCount,
        byte[] bits, ref BitmapInfo bitmapInfo, uint usage);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint ImageSize;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ColorsUsed;
        public uint ColorsImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Color;
    }
}
