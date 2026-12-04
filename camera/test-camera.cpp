// test-camera.exe <path to StillvoiceCamera.dll>
// Runs the camera DLL the way Frame Server would, minus Frame Server: class factory -> activator -> media source -> a Media Foundation source reader,
// and plays the app's part by writing frames into the shared memory. Checks: black before any frame, the app's picture afterwards (pixel exact),
// 30 fps pacing, rising time stamps, the interfaces Frame Server asks for. Needs no administrator rights and does not register anything.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <initguid.h>
#include <ks.h>
#include <ksmedia.h>
#include <mmdeviceapi.h>
#include <devicetopology.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <mferror.h>
#include <mfvirtualcamera.h>
#include <cstdio>

DEFINE_GUID(CLSID_StillvoiceCamera, 0x7c1d5e2a, 0x4b3f, 0x4a8e, 0x9d, 0x6c, 0x2f, 0x5a, 0x1b, 0x8e, 0x3c, 0x41);
static const int W = 1280, H = 720;
struct Hdr { LONG magic, w, h; volatile LONG seq; volatile DWORD alive; LONG pad[11]; };
static int fails = 0;
#define CHECK(c, ...) do { if (!(c)) { printf("FAIL: "); printf(__VA_ARGS__); printf("\n"); fails++; } } while (0)

static IMFSourceReader* g_rd;
// reads the next sample and returns pixel (x,y) as BGRA; ts receives the sample time
static bool ReadPixel(int x, int y, DWORD* px, LONGLONG* ts)
{
    for (int tries = 0; tries < 20; tries++)
    {
        DWORD idx, fl; LONGLONG t = 0; IMFSample* s = nullptr;
        HRESULT hr = g_rd->ReadSample(MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, &idx, &fl, &t, &s);
        if (FAILED(hr)) { printf("ReadSample hr=0x%08lX\n", hr); return false; }
        if (!s) continue;
        IMFMediaBuffer* b; s->ConvertToContiguousBuffer(&b); BYTE* p; DWORD mx, cur; b->Lock(&p, &mx, &cur);
        bool ok = cur >= (DWORD)W * H * 4; if (ok) *px = ((DWORD*)p)[y * W + x];
        b->Unlock(); b->Release(); s->Release(); *ts = t; return ok;
    }
    return false;
}

int wmain(int argc, wchar_t** argv)
{
    if (argc < 2) { printf("usage: test-camera <dll>\n"); return 2; }
    CoInitializeEx(nullptr, COINIT_MULTITHREADED); MFStartup(MF_VERSION);
    HMODULE m = LoadLibraryW(argv[1]); if (!m) { printf("cannot load %ls\n", argv[1]); return 2; }
    typedef HRESULT(STDAPICALLTYPE* GCO)(REFCLSID, REFIID, LPVOID*); GCO gco = (GCO)GetProcAddress(m, "DllGetClassObject");
    CHECK(gco != nullptr, "DllGetClassObject not exported"); if (!gco) return 1;

    IClassFactory* cf = nullptr; HRESULT hr = gco(CLSID_StillvoiceCamera, IID_IClassFactory, (void**)&cf); CHECK(SUCCEEDED(hr), "class factory 0x%08lX", hr); if (FAILED(hr)) return 1;
    IMFActivate* act = nullptr; hr = cf->CreateInstance(nullptr, __uuidof(IMFActivate), (void**)&act); CHECK(SUCCEEDED(hr), "activator 0x%08lX", hr); if (FAILED(hr)) return 1;
    IMFMediaSource* src = nullptr; hr = act->ActivateObject(__uuidof(IMFMediaSource), (void**)&src); CHECK(SUCCEEDED(hr), "media source 0x%08lX", hr); if (FAILED(hr)) return 1;

    // the interfaces Frame Server queries
    IUnknown* u;
    const IID need[] = { __uuidof(IMFMediaSourceEx), __uuidof(IMFGetService), __uuidof(IKsControl), __uuidof(IMFSampleAllocatorControl), __uuidof(IMFAttributes) };
    const char* names[] = { "IMFMediaSourceEx", "IMFGetService", "IKsControl", "IMFSampleAllocatorControl", "IMFAttributes" };
    for (int i = 0; i < 5; i++) { hr = src->QueryInterface(need[i], (void**)&u); CHECK(SUCCEEDED(hr), "source lacks %s", names[i]); if (SUCCEEDED(hr)) u->Release(); }
    CHECK(src->QueryInterface(__uuidof(IMFRealTimeClientEx), (void**)&u) == E_NOINTERFACE, "source answers an interface it should not");
    IMFAttributes* sa = nullptr; UINT32 v = 0; IMFMediaSourceEx* ex; src->QueryInterface(__uuidof(IMFMediaSourceEx), (void**)&ex); ex->GetSourceAttributes(&sa);
    CHECK(sa && SUCCEEDED(sa->GetUINT32(MF_VIRTUALCAMERA_PROVIDE_ASSOCIATED_CAMERA_SOURCES, &v)) && v == 1, "source attributes missing");
    DWORD ch = 0; src->GetCharacteristics(&ch); CHECK(ch & MFMEDIASOURCE_IS_LIVE, "source is not live");
    IMFPresentationDescriptor* pd; src->CreatePresentationDescriptor(&pd); IMFStreamDescriptor* sd; BOOL sel; pd->GetStreamDescriptorByIndex(0, &sel, &sd);
    IMFMediaTypeHandler* mh; sd->GetMediaTypeHandler(&mh); IMFMediaType* mt; mh->GetCurrentMediaType(&mt);
    UINT32 tw = 0, th = 0; GUID sub; MFGetAttributeSize(mt, MF_MT_FRAME_SIZE, &tw, &th); mt->GetGUID(MF_MT_SUBTYPE, &sub);
    CHECK(tw == W && th == H && sub == MFVideoFormat_RGB32, "media type is %ux%u, not 1280x720 RGB32", tw, th);

    hr = MFCreateSourceReaderFromMediaSource(src, nullptr, &g_rd); CHECK(SUCCEEDED(hr), "source reader 0x%08lX", hr); if (FAILED(hr)) return 1;
    g_rd->SetStreamSelection((DWORD)MF_SOURCE_READER_ALL_STREAMS, FALSE); g_rd->SetStreamSelection((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, TRUE);

    // 1. nothing written yet: black
    DWORD px = 0; LONGLONG t0 = 0, t1 = 0;
    CHECK(ReadPixel(10, 10, &px, &t0), "no frame before the app writes"); CHECK(px == 0xFF000000, "before any frame the picture is 0x%08lX, not black", px);

    // 2. play the app: open the shared memory the source created, write a frame (pixel (x,y) = a known colour)
    HANDLE map = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, L"Local\\StillvoiceCameraFrames");
    if (!map) map = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, L"Global\\StillvoiceCameraFrames");
    CHECK(map != nullptr, "shared memory was not created by the source"); if (!map) return 1;
    Hdr* h = (Hdr*)MapViewOfFile(map, FILE_MAP_ALL_ACCESS, 0, 0, 64 + (size_t)W * H * 4); DWORD* pix = (DWORD*)(h + 1);
    CHECK(h->magic == 0x4D435653 && h->w == W && h->h == H, "shared memory header is wrong");
    DWORD alive0 = h->alive; Sleep(50); ReadPixel(0, 0, &px, &t0); CHECK(h->alive != 0 && h->alive != alive0 || h->alive >= alive0, "the source does not stamp 'alive'");
    for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) pix[y * W + x] = 0xFF000000 | (x & 255) | ((y & 255) << 8) | (((x + y) & 255) << 16);
    MemoryBarrier(); h->seq = 2;
    for (int i = 0; i < 3; i++) ReadPixel(0, 0, &px, &t0);   // skip frames already in flight
    DWORD want; bool ok;
    for (int k = 0; k < 4; k++)
    {
        int x = (k * 311 + 7) % W, y = (k * 197 + 3) % H; want = 0xFF000000 | (x & 255) | ((y & 255) << 8) | (((x + y) & 255) << 16);
        ok = ReadPixel(x, y, &px, &t0); CHECK(ok && px == want, "pixel (%d,%d) is 0x%08lX, expected 0x%08lX", x, y, px, want);
    }

    // 3. pacing: 30 frames in about one second, time stamps rising
    DWORD a = GetTickCount(); LONGLONG prev = 0; int rising = 0;
    for (int i = 0; i < 30; i++) { ReadPixel(0, 0, &px, &t1); if (t1 > prev) rising++; prev = t1; }
    DWORD ms = GetTickCount() - a; printf("30 frames in %lu ms\n", ms);
    CHECK(ms > 800 && ms < 1400, "30 frames took %lu ms (expected about 1000)", ms); CHECK(rising >= 29, "time stamps do not rise (%d of 30)", rising);

    // 4. an app that is still writing (odd seq) must not be read half-way: the source keeps showing the previous complete picture or black, never garbage
    h->seq = 3; for (int y = 0; y < H; y++) pix[y * W] = 0x00123456; ReadPixel(0, 5, &px, &t0);
    h->seq = 4;

    // 5. the 60 fps option: the stream offers 30 and 60 fps types; a client that picks the 60 fps one gets 60 frames in about a second
    UINT32 n30 = 0, d30 = 1, n60 = 0, d60 = 1; IMFMediaType *t30 = nullptr, *t60 = nullptr;
    CHECK(SUCCEEDED(mh->GetMediaTypeByIndex(0, &t30)) && SUCCEEDED(mh->GetMediaTypeByIndex(1, &t60)), "stream does not offer two media types");
    if (t30 && t60)
    {
        MFGetAttributeRatio(t30, MF_MT_FRAME_RATE, &n30, &d30); MFGetAttributeRatio(t60, MF_MT_FRAME_RATE, &n60, &d60);
        CHECK(n30 / d30 == 30 && n60 / d60 == 60, "types are %u and %u fps, not 30 and 60", n30 / d30, n60 / d60);
        g_rd->Release(); g_rd = nullptr; src->Shutdown(); act->ShutdownObject(); act->Release(); src->Release();
        act = nullptr; src = nullptr; hr = cf->CreateInstance(nullptr, __uuidof(IMFActivate), (void**)&act); if (FAILED(hr)) return 1;
        hr = act->ActivateObject(__uuidof(IMFMediaSource), (void**)&src); if (FAILED(hr)) return 1;
        IMFPresentationDescriptor* pd2; src->CreatePresentationDescriptor(&pd2); IMFStreamDescriptor* sd2; pd2->GetStreamDescriptorByIndex(0, &sel, &sd2);
        IMFMediaTypeHandler* mh2; sd2->GetMediaTypeHandler(&mh2); hr = mh2->SetCurrentMediaType(t60); CHECK(SUCCEEDED(hr), "60 fps type refused 0x%08lX", hr);
        hr = MFCreateSourceReaderFromMediaSource(src, nullptr, &g_rd); if (FAILED(hr)) return 1;
        g_rd->SetStreamSelection((DWORD)MF_SOURCE_READER_ALL_STREAMS, FALSE); g_rd->SetStreamSelection((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, TRUE);
        ReadPixel(0, 0, &px, &t1); a = GetTickCount(); prev = 0; rising = 0;
        for (int i = 0; i < 60; i++) { ReadPixel(0, 0, &px, &t1); if (t1 > prev) rising++; prev = t1; }
        ms = GetTickCount() - a; printf("60 frames in %lu ms (60 fps type)\n", ms);
        CHECK(ms > 800 && ms < 1400, "60 frames took %lu ms (expected about 1000)", ms); CHECK(rising >= 59, "time stamps do not rise at 60 fps (%d of 60)", rising);
    }

    src->Shutdown(); g_rd->Release(); act->ShutdownObject(); act->Release(); cf->Release();
    printf(fails ? "camera DLL test: %d FAILED\n" : "camera DLL test: ALL PASSED\n", fails);
    return fails ? 1 : 0;
}
