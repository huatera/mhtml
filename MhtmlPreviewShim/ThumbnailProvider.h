#pragma once

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shobjidl.h>
#include <thumbcache.h>
#include <string>

#include <propsys.h>

class CMhtmlThumbnailProvider :
    public IThumbnailProvider,
    public IInitializeWithStream,
    public IInitializeWithFile,
    public IInitializeWithItem
{
public:
    CMhtmlThumbnailProvider();
    virtual ~CMhtmlThumbnailProvider();

    // IUnknown
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override;
    IFACEMETHODIMP_(ULONG) AddRef() override;
    IFACEMETHODIMP_(ULONG) Release() override;

    // IInitializeWithStream (Shell 默认走这个)
    IFACEMETHODIMP Initialize(IStream* pStream, DWORD grfMode) override;

    // IInitializeWithFile
    IFACEMETHODIMP Initialize(LPCWSTR pszFilePath, DWORD grfMode) override;

    // IInitializeWithItem
    IFACEMETHODIMP Initialize(IShellItem* psi, DWORD grfMode) override;

    // IThumbnailProvider
    IFACEMETHODIMP GetThumbnail(UINT cx, HBITMAP* phbmp, WTS_ALPHATYPE* pdwAlpha) override;

private:
    LONG m_cRef;
    std::wstring m_file;   // 落地后的物理路径（helper 需要）
    bool m_tempFile;       // 若来自 stream，需要在析构时删
};

// Factory
class CThumbnailFactory : public IClassFactory
{
public:
    CThumbnailFactory();
    virtual ~CThumbnailFactory();

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override;
    IFACEMETHODIMP_(ULONG) AddRef() override;
    IFACEMETHODIMP_(ULONG) Release() override;
    IFACEMETHODIMP CreateInstance(IUnknown* pOuter, REFIID riid, void** ppv) override;
    IFACEMETHODIMP LockServer(BOOL fLock) override;

private:
    LONG m_cRef;
};

void ThumbDllAddRef();
void ThumbDllRelease();
void ThumbLog(const char* msg);
