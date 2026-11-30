using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AMS;

/// <summary>
/// Borderless layered boot window. The frames carry a real alpha channel and are
/// blitted with UpdateLayeredWindow, so edges stay smooth (no colour key) and the
/// wipe-out can be a genuine gradient instead of punched holes.
/// </summary>
public sealed class SplashForm : Form
{
    private readonly List<Bitmap> _frames = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 33 }; // ~30fps
    private int _index;
    private bool _closing;
    private bool _finishedRaised;
    private bool _shown;
    private float _wipe;
    private readonly float _dpi;
    private Bitmap? _canvas;
    private Bitmap? _scaled;
    private byte[]? _scratch;

    public event EventHandler? Finished;

    public SplashForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = false;
        TopMost = true;
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);

        _dpi = DeviceDpi / 96f;
        LoadFrames();

        var fw = _frames.Count > 0 ? _frames[0].Width : 620;
        var fh = _frames.Count > 0 ? _frames[0].Height : 348;
        // 1:1 with the frame bitmaps — the PNGs are exported at the physical size
        // this window is shown at, so nothing is resampled and nothing blurs
        ClientSize = new Size(fw, fh);

        _timer.Tick += OnTick;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00080000; // WS_EX_LAYERED
            return cp;
        }
    }

    private void LoadFrames()
    {
        try
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "app", "splashframes");
            if (!Directory.Exists(dir)) return;
            foreach (var f in Directory.GetFiles(dir, "*.png").OrderBy(x => x, StringComparer.Ordinal))
            {
                try { _frames.Add(new Bitmap(f)); }
                catch { }
            }
        }
        catch { }
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        CenterOnScreen();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_frames.Count == 0)
        {
            Close();
            return;
        }
        _shown = true;
        CenterOnScreen();
        Render();
        _timer.Start();
    }

    protected override void WndProc(ref Message m)
    {
        // the splash can be dragged anywhere by grabbing the picture
        const int WM_NCHITTEST = 0x0084;
        const int HTCAPTION = 2;
        if (m.Msg == WM_NCHITTEST)
        {
            m.Result = (IntPtr)HTCAPTION;
            return;
        }
        base.WndProc(ref m);
    }

    private void CenterOnScreen()
    {
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Bounds = new Rectangle(
            wa.X + (wa.Width - Width) / 2,
            wa.Y + (wa.Height - Height) / 2,
            Width, Height);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!_closing)
        {
            _index++;
            if (_index >= _frames.Count) BeginClose();
        }
        else
        {
            _wipe += 0.05f;
            if (_wipe >= 1f)
            {
                _timer.Stop();
                if (!IsDisposed) Close();
                return;
            }
        }
        Render();
    }

    public void BeginClose()
    {
        if (_closing) return;
        _closing = true;
        if (_index >= _frames.Count) _index = _frames.Count - 1;
    }

    private void Render()
    {
        if (!_shown || _frames.Count == 0) return;

        var w = ClientSize.Width;
        var h = ClientSize.Height;
        if (w < 4 || h < 4) return;

        if (_canvas == null || _canvas.Width != w || _canvas.Height != h)
        {
            _canvas?.Dispose();
            _canvas = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        }

        using (var g = Graphics.FromImage(_canvas))
        {
            g.Clear(Color.Transparent);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SmoothingMode = SmoothingMode.HighQuality;
            var img = _frames[Math.Min(_index, _frames.Count - 1)];
            g.DrawImage(img, new Rectangle(0, 0, w, h));
        }

        if (_wipe > 0) ApplyWipe(_canvas, _wipe);
        Premultiply(_canvas);
        Present();
    }

    /// <summary>Fade the picture out with a soft edge sweeping right → left.</summary>
    private void ApplyWipe(Bitmap bmp, float progress)
    {
        var w = bmp.Width;
        var h = bmp.Height;
        var rect = new Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            var stride = data.Stride;
            var bytes = stride * h;
            if (_scratch == null || _scratch.Length < bytes) _scratch = new byte[bytes];
            Marshal.Copy(data.Scan0, _scratch, 0, bytes);

            var soft = Math.Max(12, w / 9);
            var edge = w * (1.0 - progress);

            for (var x = 0; x < w; x++)
            {
                double a;
                var head = edge - soft;
                if (x <= head) continue;                 // still fully visible
                else if (x >= edge) a = 0;               // already gone
                else a = 1.0 - (x - head) / soft;        // soft edge

                var mul = (int)Math.Round(a * 255.0);
                if (mul >= 255) continue;
                for (var y = 0; y < h; y++)
                {
                    var i = y * stride + x * 4 + 3;
                    _scratch[i] = (byte)(_scratch[i] * mul / 255);
                }
            }

            Marshal.Copy(_scratch, 0, data.Scan0, bytes);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    /// <summary>UpdateLayeredWindow needs premultiplied alpha.</summary>
    private void Premultiply(Bitmap bmp)
    {
        var w = bmp.Width;
        var h = bmp.Height;
        var rect = new Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            var stride = data.Stride;
            var bytes = stride * h;
            if (_scratch == null || _scratch.Length < bytes) _scratch = new byte[bytes];
            Marshal.Copy(data.Scan0, _scratch, 0, bytes);

            for (var i = 0; i < bytes; i += 4)
            {
                var a = _scratch[i + 3];
                if (a == 255) continue;
                if (a == 0)
                {
                    _scratch[i] = 0; _scratch[i + 1] = 0; _scratch[i + 2] = 0;
                    continue;
                }
                _scratch[i] = (byte)(_scratch[i] * a / 255);
                _scratch[i + 1] = (byte)(_scratch[i + 1] * a / 255);
                _scratch[i + 2] = (byte)(_scratch[i + 2] * a / 255);
            }

            Marshal.Copy(_scratch, 0, data.Scan0, bytes);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private void Present()
    {
        if (_canvas == null) return;

        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var hbmp = _canvas.GetHbitmap(Color.FromArgb(0));
        var old = SelectObject(mem, hbmp);
        try
        {
            var size = new SIZE { CX = _canvas.Width, CY = _canvas.Height };
            var src = new POINT { X = 0, Y = 0 };

            // position the layered surface itself: UpdateLayeredWindow's ptDst is
            // the final say on where the window lands, so this bypasses WinForms'
            // DPI-aware Bounds maths entirely
            var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            var px = wa.X + (wa.Width - _canvas.Width) / 2;
            var py = wa.Y + (wa.Height - _canvas.Height) / 2;
            // belt and braces: move the HWND itself, then blit at that spot
            SetWindowPos(Handle, IntPtr.Zero, px, py, _canvas.Width, _canvas.Height,
                SWP_NOZORDER | SWP_NOACTIVATE);
            var dst = new POINT { X = px, Y = py };
            var blend = new BLENDFUNCTION
            {
                BlendOp = 0,          // AC_SRC_OVER
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = 1       // AC_SRC_ALPHA
            };
            UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2);
        }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(hbmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private void RaiseFinished()
    {
        if (_finishedRaised) return;
        _finishedRaised = true;
        Finished?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        _timer.Stop();
        _timer.Dispose();
        foreach (var f in _frames) f.Dispose();
        _frames.Clear();
        _canvas?.Dispose();
        _scaled?.Dispose();
        RaiseFinished();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int CX, CY; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst,
        ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc,
        int crKey, ref BLENDFUNCTION pblend, int dwFlags);
}
