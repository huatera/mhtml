using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using MhtmlPreviewHandler.ComInterop;

namespace MhtmlPreviewHandler;

[ComVisible(true)]
[Guid("D3A9F1B2-4C7E-4A8B-9F2D-1E6B3A5C7D9E")]
[ClassInterface(ClassInterfaceType.None)]
[ProgId("MhtmlPreviewHandler.Handler")]
public partial class MhtmlPreviewHandlerImpl : IPreviewHandler, IInitializeWithFile, IObjectWithSite, IPreviewHandlerVisuals
{
    private IntPtr _parentHwnd;
    private RECT _bounds;
    private string? _filePath;
    private Panel? _panel;
    private Label? _label;
    private Color _bgColor = Color.White;
    private Color _fgColor = Color.Black;
    private object? _site;

    static MhtmlPreviewHandlerImpl()
    {
        Log.Write("=== MhtmlPreviewHandlerImpl static ctor (assembly loaded) ===");
    }

    public MhtmlPreviewHandlerImpl()
    {
        Log.Write("ctor");
    }

    public void Initialize(string pszFilePath, uint grfMode)
    {
        Log.Write($"Initialize file='{pszFilePath}' mode={grfMode}");
        _filePath = pszFilePath;
    }

    public void SetWindow(IntPtr hwnd, ref RECT rect)
    {
        Log.Write($"SetWindow hwnd=0x{hwnd.ToInt64():X} rect=({rect.Left},{rect.Top},{rect.Right},{rect.Bottom})");
        _parentHwnd = hwnd;
        _bounds = rect;
        if (_panel != null && _panel.IsHandleCreated)
            MoveWindow(_panel.Handle, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top, true);
    }

    public void SetRect(ref RECT rect)
    {
        Log.Write($"SetRect ({rect.Left},{rect.Top},{rect.Right},{rect.Bottom})");
        _bounds = rect;
        if (_panel != null && _panel.IsHandleCreated)
            MoveWindow(_panel.Handle, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top, true);
    }

    public void Unload()
    {
        Log.Write("Unload");
        if (_panel != null)
        {
            try { _panel.Dispose(); } catch { }
            _panel = null;
            _label = null;
        }
        _filePath = null;
    }

    public void SetFocus() { _panel?.Focus(); }
    public void QueryFocus(out IntPtr phwnd) { phwnd = _panel?.Handle ?? IntPtr.Zero; }
    public uint TranslateAccelerator(ref MSG pmsg) => 1;

    public void SetSite(object pUnkSite) { _site = pUnkSite; }
    public void GetSite(ref Guid riid, out object ppvSite) { ppvSite = _site!; }

    public void SetBackgroundColor(COLORREF color) { _bgColor = ColorFromCOLORREF(color); if (_panel != null) _panel.BackColor = _bgColor; }
    public void SetTextColor(COLORREF color) { _fgColor = ColorFromCOLORREF(color); if (_label != null) _label.ForeColor = _fgColor; }
    public void SetFont(ref LOGFONT plf) { }

    private static Color ColorFromCOLORREF(COLORREF c)
    {
        uint v = c.Value;
        return Color.FromArgb((int)(v & 0xFF), (int)((v >> 8) & 0xFF), (int)((v >> 16) & 0xFF));
    }
}
