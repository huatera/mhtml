#pragma once
#include <initguid.h>
#include <guiddef.h>

// {D3A9F1B2-4C7E-4A8B-9F2D-1E6B3A5C7D9E} MHTML Preview Handler CLSID
DEFINE_GUID(CLSID_MhtmlPreviewHandler,
    0xD3A9F1B2, 0x4C7E, 0x4A8B, 0x9F, 0x2D, 0x1E, 0x6B, 0x3A, 0x5C, 0x7D, 0x9E);

// {A7E4B8C1-3D9F-4E2A-8B5C-6F1D2E3A4B5C} MHTML Thumbnail Provider CLSID (dllhost)
DEFINE_GUID(CLSID_MhtmlThumbnailProvider,
    0xA7E4B8C1, 0x3D9F, 0x4E2A, 0x8B, 0x5C, 0x6F, 0x1D, 0x2E, 0x3A, 0x4B, 0x5C);
