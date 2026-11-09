using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MhtmlPreviewHandler;

public partial class MhtmlPreviewHandlerImpl
{
    public void DoPreview()
    {
        Log.Write($"DoPreview start file='{_filePath}' parent=0x{_parentHwnd.ToInt64():X}");
        try
        {
            _panel = new Panel
            {
                BackColor = _bgColor,
                Location = new Point(_bounds.Left, _bounds.Top),
                Size = new Size(_bounds.Right - _bounds.Left, _bounds.Bottom - _bounds.Top)
            };

            _label = new Label
            {
                Text = "MHTML Preview (stub)\n\n" + (_filePath ?? "(no file)"),
                ForeColor = _fgColor,
                AutoSize = false,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 10f)
            };
            _panel.Controls.Add(_label);

            var handle = _panel.Handle;
            Log.Write($"DoPreview panel handle=0x{handle.ToInt64():X}");
            SetParent(handle, _parentHwnd);
            MoveWindow(handle, _bounds.Left, _bounds.Top,
                _bounds.Right - _bounds.Left, _bounds.Bottom - _bounds.Top, true);
            ShowWindow(handle, 5);
            Log.Write("DoPreview done");
        }
        catch (Exception ex)
        {
            Log.Write($"DoPreview EXCEPTION: {ex}");
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}
