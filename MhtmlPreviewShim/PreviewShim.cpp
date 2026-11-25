// MHTML Preview Handler — native C++ shim
// Loaded by Explorer / prevhost.exe. Does NOT load .NET CLR.
// In DoPreview(), it spawns MhtmlShellHelper.exe --preview <hwnd> <file>
// to render the actual MHTML content inside the preview pane.

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <objbase.h>
#include <shlwapi.h>
#include <string>
#include <fstream>
#include <sstream>

#include "Guids.h"

// --- Global state ---
HINSTANCE g_hInst = nullptr;  // non-static: reused by ThumbnailProvider.cpp
LONG g_cRefModule = 0;

static void DllAddRef()  { InterlockedIncrement(&g_cRefModule); }
static void DllRelease() { InterlockedDecrement(&g_cRefModule); }

// --- Debug log to C:\Temp\mhtml-shim.log ---
static void ShimLog(const char* msg)
{
    // Debug logging is opt-in: it costs a CreateFile/WriteFile/CloseHandle per
    // call, and this DLL runs inside explorer / prevhost.
    static int dbgOn = -1;
    if (dbgOn < 0)
    {
        char v[8] = {0};
        dbgOn = (GetEnvironmentVariableA("MHTML_SHIM_DEBUG", v, 7) > 0 && v[0] == '1') ? 1 : 0;
    }
    if (dbgOn == 0) return;

    // Use GetTempPathA — Low IL prevhost has its own IL-isolated temp that's always writable
    char path[MAX_PATH] = {0};
    DWORD n = GetTempPathA(MAX_PATH, path);
    if (n == 0 || n >= MAX_PATH) {
        strcpy_s(path, "C:\\Windows\\Temp\\");
    }
    std::string logPath = path;
    logPath += "mhtml-shim.log";

    SYSTEMTIME st; GetLocalTime(&st);
    char prefix[128];
    wsprintfA(prefix, "[%02d:%02d:%02d.%03d] PID=%lu ",
              st.wHour, st.wMinute, st.wSecond, st.wMilliseconds, GetCurrentProcessId());

    // Always emit to debugger (DebugView.exe can capture even from Low IL)
    char dbg[2048];
    wsprintfA(dbg, "MHTML-SHIM %s%s\n", prefix, msg);
    OutputDebugStringA(dbg);

    // Also try to append to file (may fail under Low IL, ignore errors)
    HANDLE h = CreateFileA(logPath.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE,
                           nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h != INVALID_HANDLE_VALUE) {
        DWORD written = 0;
        std::string line = prefix; line += msg; line += "\r\n";
        WriteFile(h, line.data(), (DWORD)line.size(), &written, nullptr);
        CloseHandle(h);
    }
}

BOOL APIENTRY DllMain(HINSTANCE hInst, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) {
        g_hInst = hInst;
        DisableThreadLibraryCalls(hInst);
        ShimLog("DllMain PROCESS_ATTACH");
    }
    return TRUE;
}

STDAPI DllCanUnloadNow()
{
    return (g_cRefModule == 0) ? S_OK : S_FALSE;
}

// --- Preview Handler class ---
class CMhtmlPreviewHandler : public IPreviewHandler, public IInitializeWithFile, public IObjectWithSite
{
public:
    CMhtmlPreviewHandler() : m_cRef(1), m_parent(nullptr), m_child(nullptr), m_proc(nullptr)
    {
        m_bounds = { 0,0,0,0 };
        DllAddRef();
        ShimLog("CMhtmlPreviewHandler ctor");
    }
    ~CMhtmlPreviewHandler()
    {
        ShimLog("CMhtmlPreviewHandler dtor");
        // Shell is not required to call Unload() before releasing us -- if it
        // skips it, everything below would leak in the host process forever.
        ReleaseChild();
        if (m_site) { m_site->Release(); m_site = nullptr; }
        DllRelease();
    }

    // IUnknown
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override;
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&m_cRef); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        ULONG n = InterlockedDecrement(&m_cRef);
        if (n == 0) delete this;
        return n;
    }

    // IInitializeWithFile
    IFACEMETHODIMP Initialize(LPCWSTR pszFilePath, DWORD grfMode) override;

    // IPreviewHandler
    IFACEMETHODIMP SetWindow(HWND hwnd, const RECT* prc) override;
    IFACEMETHODIMP SetRect(const RECT* prc) override;
    IFACEMETHODIMP DoPreview() override;
    IFACEMETHODIMP Unload() override;
    IFACEMETHODIMP SetFocus() override;
    IFACEMETHODIMP QueryFocus(HWND* phwnd) override;
    IFACEMETHODIMP TranslateAccelerator(MSG* pmsg) override;

    // IObjectWithSite
    IFACEMETHODIMP SetSite(IUnknown* pUnkSite) override;
    IFACEMETHODIMP GetSite(REFIID riid, void** ppv) override;

private:
    // Destroys the stub window and kills/closes the spawned helper process.
    // Safe to call repeatedly; used by DoPreview, Unload and the destructor.
    void ReleaseChild();
    LONG m_cRef;
    std::wstring m_file;
    HWND m_parent;
    HWND m_child;      // child window handle from spawned MhtmlShellHelper (not used with CreateProcessW route)
    HANDLE m_proc;     // handle to spawned process (legacy field, kept for compat)
    PROCESS_INFORMATION m_pi{};
    RECT m_bounds;
    IUnknown* m_site = nullptr;
};

IFACEMETHODIMP CMhtmlPreviewHandler::QueryInterface(REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (riid == IID_IUnknown || riid == IID_IPreviewHandler) *ppv = static_cast<IPreviewHandler*>(this);
    else if (riid == IID_IInitializeWithFile) *ppv = static_cast<IInitializeWithFile*>(this);
    else if (riid == IID_IObjectWithSite) *ppv = static_cast<IObjectWithSite*>(this);
    else return E_NOINTERFACE;
    AddRef();
    return S_OK;
}

IFACEMETHODIMP CMhtmlPreviewHandler::Initialize(LPCWSTR pszFilePath, DWORD grfMode)
{
    m_file = pszFilePath ? pszFilePath : L"";
    char buf[1024]; wsprintfA(buf, "Initialize file len=%d mode=%lu", (int)m_file.size(), grfMode);
    ShimLog(buf);
    return S_OK;
}

IFACEMETHODIMP CMhtmlPreviewHandler::SetWindow(HWND hwnd, const RECT* prc)
{
    m_parent = hwnd;
    if (prc) m_bounds = *prc;
    ShimLog("SetWindow");
    if (m_child) {
        SetParent(m_child, m_parent);
        MoveWindow(m_child, m_bounds.left, m_bounds.top,
                   m_bounds.right - m_bounds.left, m_bounds.bottom - m_bounds.top, TRUE);
    }
    return S_OK;
}

IFACEMETHODIMP CMhtmlPreviewHandler::SetRect(const RECT* prc)
{
    if (prc) m_bounds = *prc;
    ShimLog("SetRect");
    if (m_child) {
        MoveWindow(m_child, m_bounds.left, m_bounds.top,
                   m_bounds.right - m_bounds.left, m_bounds.bottom - m_bounds.top, TRUE);
    }
    return S_OK;
}

IFACEMETHODIMP CMhtmlPreviewHandler::SetFocus()
{
    if (m_child) ::SetFocus(m_child);
    return S_OK;
}

IFACEMETHODIMP CMhtmlPreviewHandler::QueryFocus(HWND* phwnd)
{
    if (!phwnd) return E_POINTER;
    *phwnd = ::GetFocus();
    return S_OK;
}

IFACEMETHODIMP CMhtmlPreviewHandler::TranslateAccelerator(MSG*) { return S_FALSE; }

IFACEMETHODIMP CMhtmlPreviewHandler::SetSite(IUnknown* p)
{
    if (m_site) { m_site->Release(); m_site = nullptr; }
    if (p) { m_site = p; m_site->AddRef(); }
    return S_OK;
}

IFACEMETHODIMP CMhtmlPreviewHandler::GetSite(REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (!m_site) return E_FAIL;
    return m_site->QueryInterface(riid, ppv);
}

IFACEMETHODIMP CMhtmlPreviewHandler::DoPreview()
{
    ShimLog("DoPreview start");
    if (!m_parent) { ShimLog("no parent hwnd"); return E_FAIL; }
    if (m_file.empty()) { ShimLog("no file"); return E_FAIL; }

    // Shell may preview another file without calling Unload() in between.
    // Without this, each re-preview leaks a window and a process handle here.
    ReleaseChild();

    // If Shell didn't call SetRect before DoPreview, m_bounds is (0,0,0,0).
    // Query the parent's client rect ourselves so we have a valid size to pass on.
    if (m_bounds.right - m_bounds.left <= 0 || m_bounds.bottom - m_bounds.top <= 0) {
        RECT pr = {0,0,0,0};
        if (GetClientRect(m_parent, &pr) && pr.right > 0 && pr.bottom > 0) {
            m_bounds = pr;
            ShimLog("DoPreview filled m_bounds from parent client rect");
        } else {
            // Fallback so we at least have something visible
            m_bounds.left = 0; m_bounds.top = 0;
            m_bounds.right = 800; m_bounds.bottom = 600;
            ShimLog("DoPreview fallback m_bounds 800x600");
        }
    }

    // Helper exe located next to this DLL (installed by setup).
    wchar_t exePathBuf[MAX_PATH] = {0};
    GetModuleFileNameW(g_hInst, exePathBuf, MAX_PATH);
    PathRemoveFileSpecW(exePathBuf);
    std::wstring exePathStr = exePathBuf;
    exePathStr += L"\\MhtmlShellHelper.exe";
    const wchar_t* exePath = exePathStr.c_str();

    // Pass HWND as a decimal integer string. Avoid wsprintfW("%llX") because wsprintf is old and fragile.
    std::wstring hwndArg = std::to_wstring((unsigned long long)(uintptr_t)m_parent);

    wchar_t rectBuf[128];
    wsprintfW(rectBuf, L"%d %d %d %d",
              m_bounds.left, m_bounds.top, m_bounds.right, m_bounds.bottom);

    // Build command line: "exe" --preview 0xHWND L T R B "file"
    std::wstring cmd;
    cmd.reserve(m_file.size() + 256);
    cmd += L"\"";
    cmd += exePath;
    cmd += L"\" --preview ";
    cmd += hwndArg;
    cmd += L" ";
    cmd += rectBuf;
    cmd += L" \"";
    cmd += m_file;
    cmd += L"\"";

    // CreateProcessW needs a writable buffer
    std::wstring cmdBuf = cmd;

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    ZeroMemory(&m_pi, sizeof(m_pi));

    std::wstring stubText = L"MHTML shim DoPreview: spawning...\r\nfile=" + m_file;
    m_child = CreateWindowExW(0, L"STATIC", stubText.c_str(),
        WS_CHILD | WS_VISIBLE | SS_LEFT,
        m_bounds.left, m_bounds.top,
        m_bounds.right - m_bounds.left,
        m_bounds.bottom - m_bounds.top,
        m_parent, nullptr, g_hInst, nullptr);
    ShimLog("stub STATIC created");

    BOOL ok = CreateProcessW(
        nullptr,
        &cmdBuf[0],
        nullptr, nullptr,
        FALSE,
        CREATE_NO_WINDOW,
        nullptr, nullptr,
        &si, &m_pi);

    if (!ok) {
        DWORD err = GetLastError();
        wchar_t buf[256];
        wsprintfW(buf, L"MHTML shim: CreateProcessW FAILED err=%lu", err);
        if (m_child) SetWindowTextW(m_child, buf);
        return S_OK;
    }

    m_proc = m_pi.hProcess;
    // Hide the stub STATIC so the spawned NativePreviewHost (child of m_parent)
    // owns the preview surface. If the preview stays white after this, read
    // the NativePreviewHost hwnd's window title (starts with "MHTML_NATIVE|")
    // for the current status.
    if (m_child) {
        ShowWindow(m_child, SW_HIDE);
    }
    return S_OK;
}

void CMhtmlPreviewHandler::ReleaseChild()
{
    if (m_child) { DestroyWindow(m_child); m_child = nullptr; }
    if (m_pi.hProcess) {
        TerminateProcess(m_pi.hProcess, 0);
        WaitForSingleObject(m_pi.hProcess, 1000);
        CloseHandle(m_pi.hProcess);
        if (m_pi.hThread) CloseHandle(m_pi.hThread);
        ZeroMemory(&m_pi, sizeof(m_pi));
        m_proc = nullptr;
        ShimLog("released child proc");
    } else if (m_proc) {
        CloseHandle(m_proc); m_proc = nullptr;
    }
}

IFACEMETHODIMP CMhtmlPreviewHandler::Unload()
{
    ShimLog("Unload");
    ReleaseChild();
    m_file.clear();
    return S_OK;
}

// --- Class Factory ---
class CFactory : public IClassFactory
{
public:
    CFactory() : m_cRef(1) { DllAddRef(); }
    ~CFactory() { DllRelease(); }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IClassFactory) {
            *ppv = static_cast<IClassFactory*>(this); AddRef(); return S_OK;
        }
        *ppv = nullptr; return E_NOINTERFACE;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override  { return InterlockedIncrement(&m_cRef); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        ULONG n = InterlockedDecrement(&m_cRef);
        if (n == 0) delete this;
        return n;
    }

    IFACEMETHODIMP CreateInstance(IUnknown* pOuter, REFIID riid, void** ppv) override
    {
        if (pOuter) return CLASS_E_NOAGGREGATION;
        auto* h = new (std::nothrow) CMhtmlPreviewHandler();
        if (!h) return E_OUTOFMEMORY;
        HRESULT hr = h->QueryInterface(riid, ppv);
        h->Release();
        return hr;
    }
    IFACEMETHODIMP LockServer(BOOL fLock) override
    {
        if (fLock) DllAddRef(); else DllRelease();
        return S_OK;
    }

private:
    LONG m_cRef;
};

#include "ThumbnailProvider.h"

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, void** ppv)
{
    ShimLog("DllGetClassObject");
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (rclsid == CLSID_MhtmlPreviewHandler) {
        auto* f = new (std::nothrow) CFactory();
        if (!f) return E_OUTOFMEMORY;
        HRESULT hr = f->QueryInterface(riid, ppv);
        f->Release();
        return hr;
    }
    if (rclsid == CLSID_MhtmlThumbnailProvider) {
        auto* f = new (std::nothrow) CThumbnailFactory();
        if (!f) return E_OUTOFMEMORY;
        HRESULT hr = f->QueryInterface(riid, ppv);
        f->Release();
        return hr;
    }
    return CLASS_E_CLASSNOTAVAILABLE;
}

