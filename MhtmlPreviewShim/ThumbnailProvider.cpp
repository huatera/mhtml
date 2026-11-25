#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <objbase.h>
#include <gdiplus.h>
#include <shlwapi.h>
#include <string>
#include "Guids.h"
#include "ThumbnailProvider.h"
#pragma comment(lib, "gdiplus.lib")

extern LONG g_cRefModule;
extern HINSTANCE g_hInst;
void ThumbDllAddRef()  { InterlockedIncrement(&g_cRefModule); }
void ThumbDllRelease() { InterlockedDecrement(&g_cRefModule); }

void ThumbLog(const char* msg)
{
    // Debug logging is opt-in: opening/closing a file on every call was both
    // slow and needless handle churn inside explorer.exe.
    static int dbgOn = -1;
    if (dbgOn < 0)
    {
        char v[8] = {0};
        dbgOn = (GetEnvironmentVariableA("MHTML_SHIM_DEBUG", v, 7) > 0 && v[0] == '1') ? 1 : 0;
    }
    if (dbgOn == 0) return;

    char path[MAX_PATH] = {0};
    DWORD n = GetTempPathA(MAX_PATH, path);
    if (n == 0 || n >= MAX_PATH) strcpy_s(path, "C:\\Windows\\Temp\\");
    std::string logPath = path; logPath += "mhtml-thumb.log";
    SYSTEMTIME st; GetLocalTime(&st);
    char prefix[128];
    wsprintfA(prefix, "[%02d:%02d:%02d.%03d] PID=%lu ",
              st.wHour, st.wMinute, st.wSecond, st.wMilliseconds, GetCurrentProcessId());
    char dbg[2048];
    wsprintfA(dbg, "MHTML-THUMB %s%s\n", prefix, msg);
    OutputDebugStringA(dbg);
    HANDLE h = CreateFileA(logPath.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE,
                           nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h != INVALID_HANDLE_VALUE) {
        DWORD w = 0;
        std::string line = prefix; line += msg; line += "\r\n";
        WriteFile(h, line.data(), (DWORD)line.size(), &w, nullptr);
        CloseHandle(h);
    }
}

// GDI+ must be initialised exactly once per process. Calling GdiplusStartup /
// GdiplusShutdown around *every* GetThumbnail call leaks a little internal
// state and creates/destroys a hook thread on each cycle -- over a long
// Explorer session with many thumbnails that is what made the host process
// grow without bound.
static ULONG_PTR g_gdiplusToken = 0;

static BOOL CALLBACK InitGdiplusOnce(PINIT_ONCE, PVOID, PVOID*)
{
    Gdiplus::GdiplusStartupInput si;
    return Gdiplus::GdiplusStartup(&g_gdiplusToken, &si, nullptr) == Gdiplus::Ok ? TRUE : FALSE;
}

static void EnsureGdiplus()
{
    static INIT_ONCE s_once = INIT_ONCE_STATIC_INIT;
    InitOnceExecuteOnce(&s_once, InitGdiplusOnce, nullptr, nullptr);
}

static std::wstring GetHelperExePath()
{
    wchar_t dllPath[MAX_PATH] = {0};
    DWORD n = GetModuleFileNameW(g_hInst, dllPath, MAX_PATH);
    DWORD gle = GetLastError();

    {
        char msg[256];
        wsprintfA(msg, "GetHelperExePath: hInst=%p n=%lu gle=%lu", g_hInst, n, gle);
        ThumbLog(msg);
    }

    PathRemoveFileSpecW(dllPath);
    std::wstring p = dllPath;
    p += L"\\MhtmlShellHelper.exe";

    {
        char utf8[1024] = {0};
        WideCharToMultiByte(CP_UTF8, 0, p.c_str(), -1, utf8, (int)sizeof(utf8), nullptr, nullptr);
        std::string s = "GetHelperExePath: helper=";
        s += utf8;
        ThumbLog(s.c_str());
    }

    return p;
}

static HBITMAP LoadPngAsHBitmap(const std::wstring& path)
{
    Gdiplus::Bitmap bmp(path.c_str());
    if (bmp.GetLastStatus() != Gdiplus::Ok) return nullptr;

    UINT w = bmp.GetWidth();
    UINT h = bmp.GetHeight();
    if (w == 0 || h == 0) return nullptr;

    // 建 32-bit top-down BGRA DIB section (Shell thumbcache 要求)
    BITMAPINFO bi = {};
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = (LONG)w;
    bi.bmiHeader.biHeight = -(LONG)h;   // 负值 = top-down
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;

    void* pBits = nullptr;
    HBITMAP hbmp = CreateDIBSection(nullptr, &bi, DIB_RGB_COLORS, &pBits, nullptr, 0);
    { char buf[128]; wsprintfA(buf, "CreateDIBSection w=%u h=%u hbmp=%p pBits=%p", w, h, hbmp, pBits); ThumbLog(buf); }
    if (!hbmp || !pBits) { if (hbmp) DeleteObject(hbmp); return nullptr; }

    // LockBits 拷贝像素 (GDI+ PixelFormat32bppPARGB = 预乘 alpha, Shell 期望这个)
    Gdiplus::Rect rc(0, 0, (INT)w, (INT)h);
    Gdiplus::BitmapData bd = {};
    bd.Width = w;
    bd.Height = h;
    bd.Stride = (INT)(w * 4);
    bd.PixelFormat = PixelFormat32bppPARGB;
    bd.Scan0 = pBits;
    if (bmp.LockBits(&rc, Gdiplus::ImageLockModeRead | Gdiplus::ImageLockModeUserInputBuf,
                     PixelFormat32bppPARGB, &bd) != Gdiplus::Ok) {
        DeleteObject(hbmp);
        return nullptr;
    }
    bmp.UnlockBits(&bd);
    ThumbLog("LoadPngAsHBitmap: DIB filled OK, returning");
    return hbmp;
}

CMhtmlThumbnailProvider::CMhtmlThumbnailProvider() : m_cRef(1), m_tempFile(false) { ThumbDllAddRef(); ThumbLog("ctor"); }
CMhtmlThumbnailProvider::~CMhtmlThumbnailProvider() {
    if (m_tempFile && !m_file.empty()) { DeleteFileW(m_file.c_str()); ThumbLog("dtor: temp deleted"); }
    ThumbDllRelease();
}
IFACEMETHODIMP_(ULONG) CMhtmlThumbnailProvider::AddRef() { return InterlockedIncrement(&m_cRef); }
IFACEMETHODIMP_(ULONG) CMhtmlThumbnailProvider::Release() { ULONG n=InterlockedDecrement(&m_cRef); if(n==0)delete this; return n; }

// Monotonic counter so two thumbnails requested in the same millisecond can
// never collide on the same temp file name.
static LONG g_tempSeq = 0;
static DWORD NextTempSeq() { return (DWORD)InterlockedIncrement(&g_tempSeq); }

// Drop the temp copy from a previous Initialize() on this same instance.
static void DropTempFile(std::wstring& file, bool& isTemp)
{
    if (isTemp && !file.empty()) DeleteFileW(file.c_str());
    isTemp = false;
}

IFACEMETHODIMP CMhtmlThumbnailProvider::Initialize(LPCWSTR p, DWORD) {
    DropTempFile(m_file, m_tempFile);
    m_file = p ? p : L"";
    m_tempFile = false;
    ThumbLog("InitializeWithFile called");
    return S_OK;
}

IFACEMETHODIMP CMhtmlThumbnailProvider::Initialize(IStream* pStream, DWORD) {
    ThumbLog("InitializeWithStream called");
    if (!pStream) return E_INVALIDARG;

    // Re-initialising must not strand the previous temp copy.
    DropTempFile(m_file, m_tempFile);

    wchar_t tempDir[MAX_PATH] = {0};
    GetTempPathW(MAX_PATH, tempDir);
    wchar_t tempPath[MAX_PATH] = {0};
    wsprintfW(tempPath, L"%smhtml-src-%lu-%lu.mhtml", tempDir, GetCurrentProcessId(), NextTempSeq());

    HANDLE h = CreateFileW(tempPath, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) { ThumbLog("stream: CreateFile failed"); return E_FAIL; }

    BYTE buf[8192];
    ULONG got = 0;
    HRESULT hrRead = S_OK;
    ULONGLONG total = 0;
    do {
        got = 0;
        hrRead = pStream->Read(buf, sizeof(buf), &got);
        if (got > 0) { DWORD w = 0; WriteFile(h, buf, got, &w, nullptr); total += got; }
    } while (hrRead == S_OK && got > 0);
    CloseHandle(h);

    char tbuf[128]; wsprintfA(tbuf, "stream: wrote %llu bytes to temp", total); ThumbLog(tbuf);

    m_file = tempPath;
    m_tempFile = true;
    return S_OK;
}

IFACEMETHODIMP CMhtmlThumbnailProvider::Initialize(IShellItem* psi, DWORD) {
    ThumbLog("InitializeWithItem called");
    if (!psi) return E_INVALIDARG;
    LPWSTR pszPath = nullptr;
    HRESULT hr = psi->GetDisplayName(SIGDN_FILESYSPATH, &pszPath);
    if (FAILED(hr) || !pszPath) { ThumbLog("item: GetDisplayName failed"); return hr; }
    DropTempFile(m_file, m_tempFile);
    m_file = pszPath;
    m_tempFile = false;
    CoTaskMemFree(pszPath);
    return S_OK;
}

IFACEMETHODIMP CMhtmlThumbnailProvider::QueryInterface(REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    wchar_t iidW[64]; StringFromGUID2(riid, iidW, 64);
    char iidA[128]; WideCharToMultiByte(CP_ACP, 0, iidW, -1, iidA, 128, nullptr, nullptr);
    char qbuf[256]; wsprintfA(qbuf, "QI %s", iidA); ThumbLog(qbuf);
    wchar_t myW[64]; StringFromGUID2(__uuidof(IThumbnailProvider), myW, 64);
    char myA[128]; WideCharToMultiByte(CP_ACP, 0, myW, -1, myA, 128, nullptr, nullptr);
    static bool logged = false; if (!logged) { logged = true; wsprintfA(qbuf, "my __uuidof(IThumbnailProvider)=%s", myA); ThumbLog(qbuf); }
    if (riid == IID_IUnknown || riid == __uuidof(IThumbnailProvider))
        *ppv = static_cast<IThumbnailProvider*>(this);
    else if (riid == __uuidof(IInitializeWithStream))
        *ppv = static_cast<IInitializeWithStream*>(this);
    else if (riid == __uuidof(IInitializeWithFile))
        *ppv = static_cast<IInitializeWithFile*>(this);
    else if (riid == __uuidof(IInitializeWithItem))
        *ppv = static_cast<IInitializeWithItem*>(this);
    else return E_NOINTERFACE;
    AddRef();
    return S_OK;
}

IFACEMETHODIMP CMhtmlThumbnailProvider::GetThumbnail(UINT cx, HBITMAP* phbmp, WTS_ALPHATYPE* pdwAlpha)
{
    if (!phbmp || !pdwAlpha) return E_POINTER;
    *phbmp = nullptr;
    *pdwAlpha = WTSAT_ARGB;
    char buf[256];
    wsprintfA(buf, "GetThumbnail cx=%u", cx);
    ThumbLog(buf);
    if (cx < 48) { ThumbLog("cx<48 E_NOTIMPL"); return E_NOTIMPL; }
    if (m_file.empty()) { ThumbLog("empty E_FAIL"); return E_FAIL; }

    // --- Build output path ---
    wchar_t tempDir[MAX_PATH] = {0};
    GetTempPathW(MAX_PATH, tempDir);
    wchar_t outPath[MAX_PATH] = {0};
    wsprintfW(outPath, L"%smhtml-thumb-%lu-%lu.png", tempDir, GetCurrentProcessId(), NextTempSeq());

    // --- Try named pipe to resident helper ---
    static const wchar_t* PIPE_NAME = L"\\\\.\\pipe\\MhtmlThumb";
    auto TrySendPipe = [&]() -> bool {
        HANDLE hPipe = CreateFileW(PIPE_NAME, GENERIC_READ | GENERIC_WRITE,
                                   0, nullptr, OPEN_EXISTING, 0, nullptr);
        if (hPipe == INVALID_HANDLE_VALUE) return false;
        ThumbLog("pipe connected");
        DWORD mode = PIPE_READMODE_BYTE; SetNamedPipeHandleState(hPipe, &mode, nullptr, nullptr);
        // Protocol: "cx\ninFile\noutFile\n" as UTF-8, read back "OK\n" or "ERR:...\n"
        char reqBuf[4096];
        char inA[2048], outA[2048];
        WideCharToMultiByte(CP_UTF8, 0, m_file.c_str(), -1, inA, sizeof(inA), nullptr, nullptr);
        WideCharToMultiByte(CP_UTF8, 0, outPath, -1, outA, sizeof(outA), nullptr, nullptr);
        int reqLen = wsprintfA(reqBuf, "%u\n%s\n%s\n", cx, inA, outA);
        DWORD written = 0;
        WriteFile(hPipe, reqBuf, reqLen, &written, nullptr);
        // Read response (up to 256 bytes, blocking)
        char resp[256] = {0};
        DWORD rd = 0;
        ReadFile(hPipe, resp, sizeof(resp)-1, &rd, nullptr);
        CloseHandle(hPipe);
        resp[rd] = 0;
        wsprintfA(buf, "pipe resp: %s", resp); ThumbLog(buf);
        return (rd >= 2 && resp[0] == 'O' && resp[1] == 'K');
    };

    bool pipeOk = TrySendPipe();

    if (!pipeOk) {
        // Start server if pipe not available
        ThumbLog("pipe not available, starting server...");
        std::wstring exe = GetHelperExePath();
        std::wstring cmd = L"\"" + exe + L"\" --thumb-server";
        STARTUPINFOW sti{}; sti.cb = sizeof(sti);
        PROCESS_INFORMATION pi{};
        std::wstring cmdBuf = cmd;
        BOOL ok = CreateProcessW(nullptr, &cmdBuf[0], nullptr, nullptr, FALSE,
                                 CREATE_NO_WINDOW | DETACHED_PROCESS, nullptr, nullptr, &sti, &pi);
        if (ok) {
            CloseHandle(pi.hProcess);
            CloseHandle(pi.hThread);
            // Wait for pipe to become available (up to 5s)
            for (int i = 0; i < 50; i++) {
                Sleep(100);
                if (WaitNamedPipeW(PIPE_NAME, 0)) break;
            }
            pipeOk = TrySendPipe();
        } else {
            wsprintfA(buf, "server launch err=%lu", GetLastError());
            ThumbLog(buf);
        }
    }

    if (!pipeOk) {
        ThumbLog("pipe failed, fallback to one-shot");
        // Fallback: old CreateProcess one-shot mode
        std::wstring exe = GetHelperExePath();
        std::wstring cmd2 = L"\"" + exe + L"\" --thumbnail " + std::to_wstring(cx) +
                           L" \"" + m_file + L"\" \"" + outPath + L"\"";
        STARTUPINFOW sti2{}; sti2.cb = sizeof(sti2);
        PROCESS_INFORMATION pi2{};
        std::wstring cmdBuf2 = cmd2;
        BOOL ok2 = CreateProcessW(nullptr, &cmdBuf2[0], nullptr, nullptr, FALSE,
                                  CREATE_NO_WINDOW, nullptr, nullptr, &sti2, &pi2);
        if (!ok2) { ThumbLog("fallback CreateProcess failed"); return E_FAIL; }
        DWORD wait = WaitForSingleObject(pi2.hProcess, 20000);
        CloseHandle(pi2.hProcess);
        CloseHandle(pi2.hThread);
        if (wait != WAIT_OBJECT_0) {
            ThumbLog("fallback TIMEOUT"); DeleteFileW(outPath); return E_FAIL;
        }
    }

    // --- Load PNG result ---
    EnsureGdiplus();
    HBITMAP hbmp = LoadPngAsHBitmap(outPath);
    DeleteFileW(outPath);
    if (!hbmp) { ThumbLog("LoadPng failed"); return E_FAIL; }
    *phbmp = hbmp;
    ThumbLog("GetThumbnail OK");
    return S_OK;
}

CThumbnailFactory::CThumbnailFactory() : m_cRef(1) { ThumbDllAddRef(); }
CThumbnailFactory::~CThumbnailFactory() { ThumbDllRelease(); }
IFACEMETHODIMP_(ULONG) CThumbnailFactory::AddRef() { return InterlockedIncrement(&m_cRef); }
IFACEMETHODIMP_(ULONG) CThumbnailFactory::Release() { ULONG n=InterlockedDecrement(&m_cRef); if(n==0)delete this; return n; }

IFACEMETHODIMP CThumbnailFactory::QueryInterface(REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    if (riid == IID_IUnknown || riid == IID_IClassFactory) { *ppv = static_cast<IClassFactory*>(this); AddRef(); return S_OK; }
    *ppv = nullptr;
    return E_NOINTERFACE;
}

IFACEMETHODIMP CThumbnailFactory::CreateInstance(IUnknown* pOuter, REFIID riid, void** ppv)
{
    if (pOuter) return CLASS_E_NOAGGREGATION;
    auto* t = new (std::nothrow) CMhtmlThumbnailProvider();
    if (!t) return E_OUTOFMEMORY;
    HRESULT hr = t->QueryInterface(riid, ppv);
    t->Release();
    return hr;
}

IFACEMETHODIMP CThumbnailFactory::LockServer(BOOL fLock)
{
    if (fLock) ThumbDllAddRef(); else ThumbDllRelease();
    return S_OK;
}

