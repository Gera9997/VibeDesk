using System;
using System.Drawing;
using System.Drawing.Imaging;
using VibeDesk.Native;

namespace VibeDesk.Capture
{
    public class GdiScreenCapture : IScreenCapturer
    {
        public string Name => "GDI+ (Win32)";
        public bool HasNewFrame => true;
        public int ScreenWidth { get; private set; }
        public int ScreenHeight { get; private set; }
        public int MonitorLeft { get; private set; }
        public int MonitorTop { get; private set; }
        public int MonitorIndex { get; }

        private Bitmap? _reusableBitmap;

        public GdiScreenCapture(int monitorIndex = 0)
        {
            MonitorIndex = monitorIndex;
        }

        public bool Initialize()
        {
            var mon = MonitorHelper.GetMonitor(MonitorIndex);
            ScreenWidth = mon.Width;
            ScreenHeight = mon.Height;
            MonitorLeft = mon.Left;
            MonitorTop = mon.Top;

            if (ScreenWidth <= 0 || ScreenHeight <= 0)
            {
                ScreenWidth = 1920;
                ScreenHeight = 1080;
            }

            _reusableBitmap?.Dispose();
            _reusableBitmap = new Bitmap(ScreenWidth, ScreenHeight, PixelFormat.Format32bppRgb);
            return true;
        }

        public Bitmap? Capture()
        {
            if (_reusableBitmap == null)
            {
                if (!Initialize()) return null;
            }

            try
            {
                using (var g = Graphics.FromImage(_reusableBitmap!))
                {
                    g.CopyFromScreen(MonitorLeft, MonitorTop, 0, 0, new Size(ScreenWidth, ScreenHeight), CopyPixelOperation.SourceCopy);
                }
                return _reusableBitmap;
            }
            catch
            {
                // Fallback: Direct GDI DC copy
                IntPtr hdcSrc = IntPtr.Zero;
                IntPtr hdcDest = IntPtr.Zero;
                IntPtr hBmp = IntPtr.Zero;
                IntPtr hOld = IntPtr.Zero;
                try
                {
                    hdcSrc = Win32.GetDC(IntPtr.Zero);
                    hdcDest = Win32.CreateCompatibleDC(hdcSrc);
                    hBmp = Win32.CreateCompatibleBitmap(hdcSrc, ScreenWidth, ScreenHeight);
                    hOld = Win32.SelectObject(hdcDest, hBmp);

                    Win32.BitBlt(hdcDest, 0, 0, ScreenWidth, ScreenHeight, hdcSrc, MonitorLeft, MonitorTop, Win32.SRCCOPY);

                    using (var captured = Image.FromHbitmap(hBmp))
                    using (var g = Graphics.FromImage(_reusableBitmap!))
                    {
                        g.DrawImage(captured, 0, 0, ScreenWidth, ScreenHeight);
                    }

                    return _reusableBitmap;
                }
                catch
                {
                    return null;
                }
                finally
                {
                    if (hOld != IntPtr.Zero && hdcDest != IntPtr.Zero) Win32.SelectObject(hdcDest, hOld);
                    if (hBmp != IntPtr.Zero) Win32.DeleteObject(hBmp);
                    if (hdcDest != IntPtr.Zero) Win32.DeleteDC(hdcDest);
                    if (hdcSrc != IntPtr.Zero) Win32.ReleaseDC(IntPtr.Zero, hdcSrc);
                }
            }
        }

        public void Dispose()
        {
            _reusableBitmap?.Dispose();
            _reusableBitmap = null;
        }
    }
}
