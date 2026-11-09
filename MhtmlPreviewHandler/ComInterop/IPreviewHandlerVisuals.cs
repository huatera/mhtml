using System.Runtime.InteropServices;

namespace MhtmlPreviewHandler.ComInterop;

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("196bf9a5-b346-4ef0-aa1e-5dcdb76768b1")]
public interface IPreviewHandlerVisuals
{
    void SetBackgroundColor(COLORREF color);
    void SetFont(ref LOGFONT plf);
    void SetTextColor(COLORREF color);
}

[StructLayout(LayoutKind.Sequential)]
public struct COLORREF
{
    public uint Value;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct LOGFONT
{
    public int LfHeight;
    public int LfWidth;
    public int LfEscapement;
    public int LfOrientation;
    public int LfWeight;
    public byte LfItalic;
    public byte LfUnderline;
    public byte LfStrikeOut;
    public byte LfCharSet;
    public byte LfOutPrecision;
    public byte LfClipPrecision;
    public byte LfQuality;
    public byte LfPitchAndFamily;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
    public string LfFaceName;
}
