#pragma once
#include <initguid.h>
#include <guiddef.h>

// {D8D3B567-1C2A-4F90-B32D-A1090EC92EE0} MHTML Preview Handler CLSID
DEFINE_GUID(CLSID_MhtmlPreviewHandler,
    0xD8D3B567, 0x1C2A, 0x4F90, 0xB3, 0x2D, 0xA1, 0x09, 0x0E, 0xC9, 0x2E, 0xE0);

// {12908858-3F96-45DD-8D3E-C3D43B3897D1} MHTML Thumbnail Provider CLSID (dllhost)
DEFINE_GUID(CLSID_MhtmlThumbnailProvider,
    0x12908858, 0x3F96, 0x45DD, 0x8D, 0x3E, 0xC3, 0xD4, 0x3B, 0x38, 0x97, 0xD1);
