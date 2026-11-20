using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TaskbarMonitor;

/// <summary>A transparent WPF surface placed over the shell taskbar band.</summary>
internal sealed class TaskbarSurface : IDisposable
{
    private readonly HwndSource _source;
    private readonly SurfaceWindow _window;
    private readonly UIElement _content;
    private int _width;
    private int _height;

    public TaskbarSurface(UIElement content, Action openMenu, Action<int> leftDragStart, Action<int> leftDragMove, Action leftDragEnd)
    {
        _content = content;
        var parameters = new HwndSourceParameters("TaskbarMonitorSurface")
        {
            WindowStyle = unchecked((int)0x80000000), // hidden WPF rendering host
            Width = 1,
            Height = 1,
        };
        _source = new HwndSource(parameters) { RootVisual = content };
        _source.CompositionTarget.BackgroundColor = Colors.Transparent;
        _window = new SurfaceWindow(openMenu, leftDragStart, leftDragMove, leftDragEnd);
        // Top-level, not a child of Shell_TrayWnd: a child window owned by another
        // process receives no mouse input (no WM_LBUTTONDOWN/WM_MOUSEMOVE at all),
        // so the drag and the context menu never fire. Placed over the band instead.
        _window.CreateHandle(new System.Windows.Forms.CreateParams
        {
            Style = unchecked((int)0x90000000), // WS_POPUP | WS_VISIBLE
            ExStyle = 0x08080080, // WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
            Caption = "TaskbarMonitorSurface",
            Width = 1,
            Height = 1,
        });
    }

    public IntPtr Handle => _window.Handle;

    public bool IsAlive => Handle != IntPtr.Zero && IsWindow(Handle);

    public void Hide() => ShowWindow(Handle, 0);

    public void Place(int x, int y, int width, int height)
    {
        // Topmost: the shell re-raises itself, and a buried strip also stops taking input.
        if (!SetWindowPos(Handle, new IntPtr(-1), x, y, width, height, 0x0010 | 0x0040))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        _width = width;
        _height = height;
    }

    public void Render()
    {
        if (_width <= 0 || _height <= 0 || !IsAlive) return;
        var dpi = VisualTreeHelper.GetDpi(_content);
        _content.Measure(new Size(_width / dpi.DpiScaleX, _height / dpi.DpiScaleY));
        _content.Arrange(new Rect(0, 0, _width / dpi.DpiScaleX, _height / dpi.DpiScaleY));
        _content.UpdateLayout();
        var image = new RenderTargetBitmap(_width, _height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        image.Render(_content);
        using var bitmap = new System.Drawing.Bitmap(_width, _height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        var data = bitmap.LockBits(new System.Drawing.Rectangle(0, 0, _width, _height), System.Drawing.Imaging.ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try
        {
            image.CopyPixels(Int32Rect.Empty, data.Scan0, data.Stride * _height, data.Stride);
        }
        finally { bitmap.UnlockBits(data); }
        var dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        var handle = IntPtr.Zero;
        var previous = IntPtr.Zero;
        try
        {
            handle = bitmap.GetHbitmap(System.Drawing.Color.FromArgb(0));
            previous = SelectObject(dc, handle);
            if (previous == IntPtr.Zero || previous == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var size = new System.Drawing.Size(_width, _height);
            var origin = System.Drawing.Point.Empty;
            var blend = new Blend { Alpha = 255, Format = 1 };
            if (!UpdateLayeredWindow(Handle, IntPtr.Zero, IntPtr.Zero, ref size, dc, ref origin, 0, ref blend, 2))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            if (previous != IntPtr.Zero && previous != new IntPtr(-1)) SelectObject(dc, previous);
            if (handle != IntPtr.Zero) DeleteObject(handle);
            DeleteDC(dc);
        }
    }

    public void Dispose()
    {
        _source.RootVisual = null;
        _source.Dispose();
        _window.DestroyHandle();
    }

    private sealed class SurfaceWindow(Action openMenu, Action<int> leftDown, Action<int> leftMove, Action leftUp) : System.Windows.Forms.NativeWindow
    {
        private bool _dragging;

        protected override void WndProc(ref System.Windows.Forms.Message message)
        {
            switch (message.Msg)
            {
                // The window class is registered without a cursor, so DefWindowProc leaves
                // the busy cursor the shell had and the pointer turns to an hourglass over
                // the strip. Own the cursor instead of inheriting it.
                case 0x0020: // WM_SETCURSOR
                    System.Windows.Forms.Cursor.Current = System.Windows.Forms.Cursors.Default;
                    message.Result = new IntPtr(1);
                    return;
                case 0x0205: // WM_RBUTTONUP
                    openMenu();
                    return;
                case 0x0201: // WM_LBUTTONDOWN
                    SetCapture(message.HWnd);
                    _dragging = true;
                    leftDown(System.Windows.Forms.Cursor.Position.X);
                    return;
                case 0x0200: // WM_MOUSEMOVE
                    if (_dragging)
                    {
                        leftMove(System.Windows.Forms.Cursor.Position.X);
                    }
                    break;
                case 0x0202: // WM_LBUTTONUP
                    EndDrag();
                    return;
                case 0x0215: // WM_CAPTURECHANGED
                    if (_dragging)
                    {
                        _dragging = false;
                        leftUp();
                    }
                    break;
            }
            base.WndProc(ref message);

            void EndDrag()
            {
                if (!_dragging)
                {
                    return;
                }

                _dragging = false;
                ReleaseCapture();
                leftUp();
            }
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [StructLayout(LayoutKind.Sequential)]
    private struct Blend { public byte Operation, Flags, Alpha, Format; }
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr destination, IntPtr position, ref System.Drawing.Size size, IntPtr source, ref System.Drawing.Point origin, uint key, ref Blend blend, uint flags);
}
