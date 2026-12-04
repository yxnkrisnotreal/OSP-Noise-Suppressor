// StillvoiceCamera.dll: the Windows 11 virtual camera ("Stillvoice Camera") that OBS, Teams, browsers etc. can pick as a webcam.
// It is a Media Foundation media source that Windows' Frame Server loads. It makes no pictures itself: it hands out the frames
// Stillvoice.exe writes into shared memory (1280x720, BGRA, 30 fps). No frame yet = black.
// Plain COM, no WIL/WinRT/ATL. The structure follows Simon Mourier's MIT-licensed VCamSample (github.com/smourier/VCamSample).
// Two jobs: (1) COM server for Frame Server (DllGetClassObject / DllRegisterServer, registration needs administrator once),
// (2) SvCamStart / SvCamStop, called by Stillvoice.exe to create / remove the camera device for the time the app is running.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <initguid.h>
#include <ks.h>
#include <ksmedia.h>
#include <mmdeviceapi.h>
#include <devicetopology.h>   // IKsControl
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <evr.h>
#include <mfvirtualcamera.h>
#include <sddl.h>
#include <stdarg.h>

// {7C1D5E2A-4B3F-4A8E-9D6C-2F5A1B8E3C41}
DEFINE_GUID(CLSID_StillvoiceCamera, 0x7c1d5e2a, 0x4b3f, 0x4a8e, 0x9d, 0x6c, 0x2f, 0x5a, 0x1b, 0x8e, 0x3c, 0x41);
static const wchar_t* CLSID_TEXT = L"{7C1D5E2A-4B3F-4A8E-9D6C-2F5A1B8E3C41}";

static const int W = 1280, H = 720, FPS = 30, FPS60 = 60;
static const LONG MAGIC = 0x4D435653;   // 'SVCM'
// shared memory: this header, then W*H*4 bytes BGRA. The app is the only writer of the pixels; the source writes 'alive'.
struct Hdr { LONG magic, w, h; volatile LONG seq; volatile DWORD alive; LONG pad[11]; };   // 64 bytes; seq is odd while the app is writing
static const size_t MAPSIZE = sizeof(Hdr) + (size_t)W * H * 4;
static LONG g_objs = 0;
// Diagnostics: while the file C:\Users\Public\Stillvoice-camera.on exists, what Frame Server asks of the source is appended to Stillvoice-camera.log beside it
static void Log(const char* fmt, ...)
{
    if (GetFileAttributesA("C:\\Users\\Public\\Stillvoice-camera.on") == INVALID_FILE_ATTRIBUTES) return;
    char t[512]; va_list a; va_start(a, fmt); int n = wvsprintfA(t, fmt, a); va_end(a); t[n++] = '\r'; t[n++] = '\n';
    HANDLE f = CreateFileA("C:\\Users\\Public\\Stillvoice-camera.log", FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_ALWAYS, 0, nullptr);
    if (f != INVALID_HANDLE_VALUE) { DWORD w; WriteFile(f, t, n, &w, nullptr); CloseHandle(f); }
}
static const char* Iid(REFIID r) { static char b[64]; wchar_t w[64]; StringFromGUID2(r, w, 64); WideCharToMultiByte(CP_ACP, 0, w, -1, b, 64, nullptr, nullptr); return b; }
static HMODULE g_mod;

struct Cs { CRITICAL_SECTION c; Cs() { InitializeCriticalSection(&c); } ~Cs() { DeleteCriticalSection(&c); } };
struct Hold { CRITICAL_SECTION* c; Hold(Cs& s) : c(&s.c) { EnterCriticalSection(c); } ~Hold() { LeaveCriticalSection(c); } };

// ---- shared frames. Frame Server runs as LocalService, so it is the one that creates the section; the app opens it. ----
struct Frames
{
    HANDLE map = nullptr; Hdr* h = nullptr;
    bool Open()
    {
        if (h) return true;
        SECURITY_ATTRIBUTES sa = { sizeof(sa), nullptr, FALSE };
        // interactive users (the app) read+write, LocalService / SYSTEM / admins full. Nobody else.
        ConvertStringSecurityDescriptorToSecurityDescriptorW(L"D:(A;;GRGW;;;IU)(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;BA)", SDDL_REVISION_1, &sa.lpSecurityDescriptor, nullptr);
        map = CreateFileMappingW(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE, 0, (DWORD)MAPSIZE, L"Global\\StillvoiceCameraFrames");
        if (!map) map = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, (DWORD)MAPSIZE, L"Local\\StillvoiceCameraFrames");   // only reachable when run by a test host, not by Frame Server
        if (sa.lpSecurityDescriptor) LocalFree(sa.lpSecurityDescriptor);
        if (!map) return false;
        bool fresh = GetLastError() != ERROR_ALREADY_EXISTS;
        h = (Hdr*)MapViewOfFile(map, FILE_MAP_ALL_ACCESS, 0, 0, MAPSIZE);
        if (!h) { CloseHandle(map); map = nullptr; return false; }
        if (fresh) { h->magic = MAGIC; h->w = W; h->h = H; }
        return true;
    }
    void Close() { if (h) UnmapViewOfFile(h); if (map) CloseHandle(map); h = nullptr; map = nullptr; }
    // copy the newest frame to dst (rows pitch bytes apart, may be negative); black when there is none
    void Read(BYTE* dst, LONG pitch)
    {
        if (!Open()) { Black(dst, pitch); return; }
        h->alive = GetTickCount();   // "somebody is watching": the app only runs the GPU while this keeps moving
        const BYTE* px = (const BYTE*)(h + 1);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            LONG s1 = h->seq;
            if (h->magic != MAGIC || h->w != W || h->h != H || s1 == 0) { Black(dst, pitch); return; }
            if (s1 & 1) { Sleep(1); continue; }
            for (int y = 0; y < H; y++) memcpy(dst + (ptrdiff_t)y * pitch, px + (size_t)y * W * 4, (size_t)W * 4);
            if (h->seq == s1) return;   // not overwritten while copying
        }
        Black(dst, pitch);   // the app kept writing: rare, one black picture rather than a torn one
    }
    static void Black(BYTE* dst, LONG pitch) { for (int y = 0; y < H; y++) { DWORD* row = (DWORD*)(dst + (ptrdiff_t)y * pitch); for (int x = 0; x < W; x++) row[x] = 0xFF000000; } }
};

// ---- IMFAttributes by forwarding to a store: pasted into every class that must itself be an IMFAttributes ----
#define ATTRS(p) \
    STDMETHODIMP GetItem(REFGUID k, PROPVARIANT* v) { return p->GetItem(k, v); } \
    STDMETHODIMP GetItemType(REFGUID k, MF_ATTRIBUTE_TYPE* t) { return p->GetItemType(k, t); } \
    STDMETHODIMP CompareItem(REFGUID k, REFPROPVARIANT v, BOOL* r) { return p->CompareItem(k, v, r); } \
    STDMETHODIMP Compare(IMFAttributes* o, MF_ATTRIBUTES_MATCH_TYPE t, BOOL* r) { return p->Compare(o, t, r); } \
    STDMETHODIMP GetUINT32(REFGUID k, UINT32* v) { return p->GetUINT32(k, v); } \
    STDMETHODIMP GetUINT64(REFGUID k, UINT64* v) { return p->GetUINT64(k, v); } \
    STDMETHODIMP GetDouble(REFGUID k, double* v) { return p->GetDouble(k, v); } \
    STDMETHODIMP GetGUID(REFGUID k, GUID* v) { return p->GetGUID(k, v); } \
    STDMETHODIMP GetStringLength(REFGUID k, UINT32* n) { return p->GetStringLength(k, n); } \
    STDMETHODIMP GetString(REFGUID k, LPWSTR s, UINT32 c, UINT32* n) { return p->GetString(k, s, c, n); } \
    STDMETHODIMP GetAllocatedString(REFGUID k, LPWSTR* s, UINT32* n) { return p->GetAllocatedString(k, s, n); } \
    STDMETHODIMP GetBlobSize(REFGUID k, UINT32* n) { return p->GetBlobSize(k, n); } \
    STDMETHODIMP GetBlob(REFGUID k, UINT8* b, UINT32 c, UINT32* n) { return p->GetBlob(k, b, c, n); } \
    STDMETHODIMP GetAllocatedBlob(REFGUID k, UINT8** b, UINT32* n) { return p->GetAllocatedBlob(k, b, n); } \
    STDMETHODIMP GetUnknown(REFGUID k, REFIID r, LPVOID* o) { return p->GetUnknown(k, r, o); } \
    STDMETHODIMP SetItem(REFGUID k, REFPROPVARIANT v) { return p->SetItem(k, v); } \
    STDMETHODIMP DeleteItem(REFGUID k) { return p->DeleteItem(k); } \
    STDMETHODIMP DeleteAllItems() { return p->DeleteAllItems(); } \
    STDMETHODIMP SetUINT32(REFGUID k, UINT32 v) { return p->SetUINT32(k, v); } \
    STDMETHODIMP SetUINT64(REFGUID k, UINT64 v) { return p->SetUINT64(k, v); } \
    STDMETHODIMP SetDouble(REFGUID k, double v) { return p->SetDouble(k, v); } \
    STDMETHODIMP SetGUID(REFGUID k, REFGUID v) { return p->SetGUID(k, v); } \
    STDMETHODIMP SetString(REFGUID k, LPCWSTR v) { return p->SetString(k, v); } \
    STDMETHODIMP SetBlob(REFGUID k, const UINT8* b, UINT32 n) { return p->SetBlob(k, b, n); } \
    STDMETHODIMP SetUnknown(REFGUID k, IUnknown* u) { return p->SetUnknown(k, u); } \
    STDMETHODIMP LockStore() { return p->LockStore(); } \
    STDMETHODIMP UnlockStore() { return p->UnlockStore(); } \
    STDMETHODIMP GetCount(UINT32* n) { return p->GetCount(n); } \
    STDMETHODIMP GetItemByIndex(UINT32 i, GUID* k, PROPVARIANT* v) { return p->GetItemByIndex(i, k, v); } \
    STDMETHODIMP CopyAllItems(IMFAttributes* d) { return p->CopyAllItems(d); }

// IMFMediaEventGenerator by forwarding to the queue member q
#define EVENTS \
    STDMETHODIMP BeginGetEvent(IMFAsyncCallback* c, IUnknown* s) { Hold l(lk); return q ? q->BeginGetEvent(c, s) : MF_E_SHUTDOWN; } \
    STDMETHODIMP EndGetEvent(IMFAsyncResult* r, IMFMediaEvent** e) { Hold l(lk); return q ? q->EndGetEvent(r, e) : MF_E_SHUTDOWN; } \
    STDMETHODIMP GetEvent(DWORD f, IMFMediaEvent** e) { IMFMediaEventQueue* t; { Hold l(lk); t = q; if (t) t->AddRef(); } if (!t) return MF_E_SHUTDOWN; HRESULT hr = t->GetEvent(f, e); t->Release(); return hr; } \
    STDMETHODIMP QueueEvent(MediaEventType t, REFGUID g, HRESULT s, const PROPVARIANT* v) { Hold l(lk); return q ? q->QueueEventParamVar(t, g, s, v) : MF_E_SHUTDOWN; }

#define KSCTL(who) \
    STDMETHODIMP KsProperty(PKSPROPERTY, ULONG, LPVOID, ULONG, ULONG*) { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); } \
    STDMETHODIMP KsMethod(PKSMETHOD, ULONG, LPVOID, ULONG, ULONG*) { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); } \
    STDMETHODIMP KsEvent(PKSEVENT, ULONG, LPVOID, ULONG, ULONG*) { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }

// ---- the one video stream ----
struct Source;
struct Stream : IMFMediaStream2, IKsControl, IMFAttributes
{
    LONG ref = 1; Cs lk;
    IMFMediaSource* src = nullptr;   // strong; dropped in Shutdown (breaks the Source <-> Stream cycle)
    IMFMediaEventQueue* q = nullptr; IMFStreamDescriptor* desc = nullptr; IMFVideoSampleAllocator* alloc = nullptr; IMFAttributes* a = nullptr;
    MF_STREAM_STATE state = MF_STREAM_STATE_STOPPED; Frames frames; HANDLE timer = nullptr; LONGLONG next = 0; int fps = FPS;   // fps: the rate of the type the client started the stream with

    Stream() { InterlockedIncrement(&g_objs); }
    ~Stream() { Shutdown(); if (a) a->Release(); if (timer) CloseHandle(timer); InterlockedDecrement(&g_objs); }

    STDMETHODIMP QueryInterface(REFIID r, void** o)
    {
        *o = nullptr;
        if (r == IID_IUnknown || r == __uuidof(IMFMediaEventGenerator) || r == __uuidof(IMFMediaStream) || r == __uuidof(IMFMediaStream2)) *o = static_cast<IMFMediaStream2*>(this);
        else if (r == __uuidof(IKsControl)) *o = static_cast<IKsControl*>(this);
        else if (r == __uuidof(IMFAttributes)) *o = static_cast<IMFAttributes*>(this);
        else { Log("Stream QI refused %s", Iid(r)); return E_NOINTERFACE; }
        AddRef(); return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() { return InterlockedIncrement(&ref); }
    STDMETHODIMP_(ULONG) Release() { LONG n = InterlockedDecrement(&ref); if (!n) delete this; return n; }
    EVENTS ATTRS(a) KSCTL(Stream)

    HRESULT Init(IMFMediaSource* s)
    {
        src = s; src->AddRef();
        HRESULT hr = MFCreateAttributes(&a, 8); if (FAILED(hr)) return hr;
        a->SetGUID(MF_DEVICESTREAM_STREAM_CATEGORY, PINNAME_VIDEO_CAPTURE); a->SetUINT32(MF_DEVICESTREAM_STREAM_ID, 0);
        a->SetUINT32(MF_DEVICESTREAM_FRAMESERVER_SHARED, 1); a->SetUINT32(MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, MFFrameSourceTypes_Color);
        if (FAILED(hr = MFCreateEventQueue(&q))) return hr;
        IMFMediaType* ts[2] = { nullptr, nullptr };   // the same picture at 30 fps (the default) and at 60 fps, which an app (OBS: Resolution/FPS Type) can ask for
        for (int i = 0; i < 2; i++)
        {
            IMFMediaType* t; if (FAILED(hr = MFCreateMediaType(&t))) return hr;
            int f = i == 0 ? FPS : FPS60;
            t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video); t->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_RGB32);
            MFSetAttributeSize(t, MF_MT_FRAME_SIZE, W, H); t->SetUINT32(MF_MT_DEFAULT_STRIDE, W * 4);
            t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive); t->SetUINT32(MF_MT_ALL_SAMPLES_INDEPENDENT, TRUE);
            MFSetAttributeRatio(t, MF_MT_FRAME_RATE, f, 1); MFSetAttributeRatio(t, MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
            t->SetUINT32(MF_MT_AVG_BITRATE, W * H * 4 * 8 * f);
            ts[i] = t;
        }
        hr = MFCreateStreamDescriptor(0, 2, ts, &desc);
        if (SUCCEEDED(hr)) { IMFMediaTypeHandler* mh; hr = desc->GetMediaTypeHandler(&mh); if (SUCCEEDED(hr)) { hr = mh->SetCurrentMediaType(ts[0]); mh->Release(); } }
        ts[0]->Release(); ts[1]->Release();
        timer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        return hr;
    }

    HRESULT Start(IMFMediaType* type)
    {
        Log("Stream::Start");
        Hold l(lk);
        if (!q) return MF_E_SHUTDOWN;
        IMFMediaType* own = nullptr;
        if (!type) { IMFMediaTypeHandler* mh; if (desc && SUCCEEDED(desc->GetMediaTypeHandler(&mh))) { mh->GetCurrentMediaType(&own); mh->Release(); } type = own; }   // started through SetStreamState: use the current type
        UINT32 fn = 0, fd = 1; if (type && SUCCEEDED(MFGetAttributeRatio(type, MF_MT_FRAME_RATE, &fn, &fd)) && fd && fn / fd >= 1 && fn / fd <= 120) fps = (int)(fn / fd);
        if (!alloc) { HRESULT hr = MFCreateVideoSampleAllocatorEx(__uuidof(IMFVideoSampleAllocator), (void**)&alloc); if (FAILED(hr)) { if (own) own->Release(); return hr; } }   // Frame Server normally provides one
        HRESULT hr = alloc->InitializeSampleAllocator(10, type); if (own) own->Release(); if (FAILED(hr)) return hr;
        next = 0; state = MF_STREAM_STATE_RUNNING;
        return q->QueueEventParamVar(MEStreamStarted, GUID_NULL, S_OK, nullptr);
    }
    HRESULT Stop()
    {
        Hold l(lk);
        if (!q) return MF_E_SHUTDOWN;
        if (alloc) alloc->UninitializeSampleAllocator();
        state = MF_STREAM_STATE_STOPPED;
        return q->QueueEventParamVar(MEStreamStopped, GUID_NULL, S_OK, nullptr);
    }
    void Shutdown()
    {
        Hold l(lk);
        if (q) { q->Shutdown(); q->Release(); q = nullptr; }
        if (desc) { desc->Release(); desc = nullptr; }
        if (alloc) { alloc->Release(); alloc = nullptr; }
        if (src) { src->Release(); src = nullptr; }
        frames.Close();
    }
    HRESULT SetAllocator(IUnknown* u)
    {
        Hold l(lk); IMFVideoSampleAllocator* n; HRESULT hr = u->QueryInterface(__uuidof(IMFVideoSampleAllocator), (void**)&n); if (FAILED(hr)) return hr;
        if (alloc) alloc->Release(); alloc = n; return S_OK;
    }

    // IMFMediaStream
    STDMETHODIMP GetMediaSource(IMFMediaSource** s) { Hold l(lk); if (!src) return MF_E_SHUTDOWN; *s = src; src->AddRef(); return S_OK; }
    STDMETHODIMP GetStreamDescriptor(IMFStreamDescriptor** d) { Hold l(lk); if (!desc) return MF_E_SHUTDOWN; *d = desc; desc->AddRef(); return S_OK; }
    STDMETHODIMP RequestSample(IUnknown* token)
    {
        Hold l(lk);
        if (!q || !alloc) return MF_E_SHUTDOWN;
        Pace();
        IMFSample* s; HRESULT hr = alloc->AllocateSample(&s); if (FAILED(hr)) return hr;
        IMFMediaBuffer* mb; hr = s->GetBufferByIndex(0, &mb);
        if (SUCCEEDED(hr))
        {
            IMF2DBuffer* b2;
            if (SUCCEEDED(mb->QueryInterface(__uuidof(IMF2DBuffer), (void**)&b2))) { BYTE* p; LONG pitch; if (SUCCEEDED(b2->Lock2D(&p, &pitch))) { frames.Read(p, pitch); b2->Unlock2D(); } b2->Release(); }
            else { BYTE* p; DWORD mx, cur; if (SUCCEEDED(mb->Lock(&p, &mx, &cur))) { if (mx >= (DWORD)W * H * 4) frames.Read(p, W * 4); mb->Unlock(); } }
            mb->SetCurrentLength(W * H * 4); mb->Release();
            s->SetSampleTime(MFGetSystemTime()); s->SetSampleDuration(10000000LL / fps);
            if (token) s->SetUnknown(MFSampleExtension_Token, token);
            hr = q->QueueEventParamUnk(MEMediaSample, GUID_NULL, S_OK, s);
        }
        s->Release(); return hr;
    }
    // Frame Server asks as fast as we answer, so hold each answer back until the next tick (33 ms at 30 fps, 16 ms at 60)
    void Pace()
    {
        LARGE_INTEGER f, n; QueryPerformanceFrequency(&f); QueryPerformanceCounter(&n);
        LONGLONG step = f.QuadPart / fps;
        if (!next || n.QuadPart - next > step * 4) next = n.QuadPart;   // first frame, or we fell far behind: restart the clock
        next += step;
        LONGLONG wait = next - n.QuadPart;
        if (wait > 0 && timer) { LARGE_INTEGER due; due.QuadPart = -(wait * 10000000LL / f.QuadPart); if (SetWaitableTimer(timer, &due, 0, nullptr, nullptr, FALSE)) WaitForSingleObject(timer, 100); }
    }
    // IMFMediaStream2
    STDMETHODIMP SetStreamState(MF_STREAM_STATE v)
    {
        if (v == state) return S_OK;
        if (v == MF_STREAM_STATE_RUNNING) return Start(nullptr);
        if (v == MF_STREAM_STATE_STOPPED) return Stop();
        return MF_E_INVALID_STATE_TRANSITION;
    }
    STDMETHODIMP GetStreamState(MF_STREAM_STATE* v) { *v = state; return S_OK; }
};

// ---- the media source ----
struct Source : IMFMediaSourceEx, IMFGetService, IKsControl, IMFSampleAllocatorControl, IMFAttributes
{
    LONG ref = 1; Cs lk; bool announced = false;
    Stream* stream = nullptr; IMFMediaEventQueue* q = nullptr; IMFPresentationDescriptor* pd = nullptr; IMFAttributes* a = nullptr;

    Source() { InterlockedIncrement(&g_objs); }
    ~Source() { Shutdown(); if (stream) stream->Release(); if (a) a->Release(); InterlockedDecrement(&g_objs); }

    STDMETHODIMP QueryInterface(REFIID r, void** o)
    {
        *o = nullptr;
        if (r == IID_IUnknown || r == __uuidof(IMFMediaEventGenerator) || r == __uuidof(IMFMediaSource) || r == __uuidof(IMFMediaSourceEx)) *o = static_cast<IMFMediaSourceEx*>(this);
        else if (r == __uuidof(IMFGetService)) *o = static_cast<IMFGetService*>(this);
        else if (r == __uuidof(IKsControl)) *o = static_cast<IKsControl*>(this);
        else if (r == __uuidof(IMFSampleAllocatorControl)) *o = static_cast<IMFSampleAllocatorControl*>(this);
        else if (r == __uuidof(IMFAttributes)) *o = static_cast<IMFAttributes*>(this);
        else { Log("Source QI refused %s", Iid(r)); return E_NOINTERFACE; }
        AddRef(); return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() { return InterlockedIncrement(&ref); }
    STDMETHODIMP_(ULONG) Release() { LONG n = InterlockedDecrement(&ref); if (!n) delete this; return n; }
    EVENTS ATTRS(a) KSCTL(Source)

    HRESULT Init()
    {
        HRESULT hr = MFCreateAttributes(&a, 8); if (FAILED(hr)) return hr;
        a->SetUINT32(MF_VIRTUALCAMERA_PROVIDE_ASSOCIATED_CAMERA_SOURCES, 1); a->SetGUID(MFT_TRANSFORM_CLSID_Attribute, CLSID_StillvoiceCamera);
        IMFSensorProfileCollection* col; IMFSensorProfile* pr;   // same two profiles as Microsoft's sample: up to 30 fps, and 60 fps or more
        if (FAILED(hr = MFCreateSensorProfileCollection(&col))) return hr;
        if (SUCCEEDED(MFCreateSensorProfile(KSCAMERAPROFILE_Legacy, 0, nullptr, &pr))) { pr->AddProfileFilter(0, L"((RES==;FRT<=30,1;SUT==))"); col->AddProfile(pr); pr->Release(); }
        if (SUCCEEDED(MFCreateSensorProfile(KSCAMERAPROFILE_HighFrameRate, 0, nullptr, &pr))) { pr->AddProfileFilter(0, L"((RES==;FRT>=60,1;SUT==))"); col->AddProfile(pr); pr->Release(); }
        a->SetUnknown(MF_DEVICEMFT_SENSORPROFILE_COLLECTION, col); col->Release();
        stream = new Stream(); if (FAILED(hr = stream->Init(static_cast<IMFMediaSourceEx*>(this)))) return hr;
        IMFStreamDescriptor* d; if (FAILED(hr = stream->GetStreamDescriptor(&d))) return hr;
        hr = MFCreatePresentationDescriptor(1, &d, &pd); d->Release(); if (FAILED(hr)) return hr;
        pd->SelectStream(0);   // Frame Server counts selected streams
        return MFCreateEventQueue(&q);
    }

    // IMFMediaSource
    STDMETHODIMP CreatePresentationDescriptor(IMFPresentationDescriptor** p) { Log("CreatePresentationDescriptor"); Hold l(lk); return pd ? pd->Clone(p) : MF_E_SHUTDOWN; }
    STDMETHODIMP GetCharacteristics(DWORD* c) { *c = MFMEDIASOURCE_IS_LIVE; return S_OK; }
    STDMETHODIMP Pause() { return MF_E_INVALID_STATE_TRANSITION; }
    STDMETHODIMP Shutdown()
    {
        Hold l(lk);
        if (q) { q->Shutdown(); q->Release(); q = nullptr; }
        if (stream) stream->Shutdown();
        if (pd) { pd->Release(); pd = nullptr; }
        return S_OK;
    }
    STDMETHODIMP Start(IMFPresentationDescriptor* p, const GUID* fmt, const PROPVARIANT*)
    {
        Log("Source::Start");
        Hold l(lk);
        if (!q || !pd) return MF_E_SHUTDOWN;
        if (!p) return E_POINTER;
        if (fmt && *fmt != GUID_NULL) return E_INVALIDARG;
        IMFStreamDescriptor* d; BOOL sel = FALSE; HRESULT hr = p->GetStreamDescriptorByIndex(0, &sel, &d); if (FAILED(hr)) return hr;
        if (sel)
        {
            pd->SelectStream(0);
            IMFMediaTypeHandler* mh; IMFMediaType* t = nullptr;
            hr = d->GetMediaTypeHandler(&mh); if (SUCCEEDED(hr)) { hr = mh->GetCurrentMediaType(&t); mh->Release(); }
            if (SUCCEEDED(hr)) { q->QueueEventParamUnk(announced ? MEUpdatedStream : MENewStream, GUID_NULL, S_OK, static_cast<IMFMediaStream2*>(stream)); announced = true; hr = stream->Start(t); }
            if (t) t->Release();
        }
        else { pd->DeselectStream(0); hr = stream->Stop(); }
        d->Release(); if (FAILED(hr)) return hr;
        PROPVARIANT v; PropVariantInit(&v); v.vt = VT_I8; v.hVal.QuadPart = MFGetSystemTime();
        return q->QueueEventParamVar(MESourceStarted, GUID_NULL, S_OK, &v);
    }
    STDMETHODIMP Stop()
    {
        Hold l(lk);
        if (!q || !pd) return MF_E_SHUTDOWN;
        stream->Stop(); pd->DeselectStream(0);
        PROPVARIANT v; PropVariantInit(&v); v.vt = VT_I8; v.hVal.QuadPart = MFGetSystemTime();
        return q->QueueEventParamVar(MESourceStopped, GUID_NULL, S_OK, &v);
    }
    // IMFMediaSourceEx
    STDMETHODIMP GetSourceAttributes(IMFAttributes** o) { Log("GetSourceAttributes"); *o = a; a->AddRef(); return S_OK; }
    STDMETHODIMP GetStreamAttributes(DWORD id, IMFAttributes** o) { Log("GetStreamAttributes %u", id); if (id != 0) return E_INVALIDARG; return stream->QueryInterface(__uuidof(IMFAttributes), (void**)o); }
    STDMETHODIMP SetD3DManager(IUnknown*) { return S_OK; }   // software frames only: the allocator keeps handing out system memory samples
    // IMFGetService
    STDMETHODIMP GetService(REFGUID g, REFIID i, LPVOID*) { Log("GetService %s", Iid(i)); return MF_E_UNSUPPORTED_SERVICE; }
    // IMFSampleAllocatorControl
    STDMETHODIMP SetDefaultAllocator(DWORD id, IUnknown* al) { Log("SetDefaultAllocator %u", id); if (id != 0 || !al) return E_INVALIDARG; return stream->SetAllocator(al); }
    STDMETHODIMP GetAllocatorUsage(DWORD id, DWORD* in, MFSampleAllocatorUsage* u) { Log("GetAllocatorUsage %u", id); if (id != 0) return E_INVALIDARG; *in = id; *u = MFSampleAllocatorUsage_UsesProvidedAllocator; return S_OK; }
};

// ---- IMFActivate: what MFCreateVirtualCamera's CLSID resolves to. Hands out the media source. ----
struct Activator : IMFActivate
{
    LONG ref = 1; IMFAttributes* a = nullptr; Source* src = nullptr;
    Activator() { InterlockedIncrement(&g_objs); }
    ~Activator() { if (src) src->Release(); if (a) a->Release(); InterlockedDecrement(&g_objs); }
    STDMETHODIMP QueryInterface(REFIID r, void** o)
    {
        *o = nullptr;
        if (r == IID_IUnknown || r == __uuidof(IMFActivate) || r == __uuidof(IMFAttributes)) *o = static_cast<IMFActivate*>(this); else { Log("Activator QI refused %s", Iid(r)); return E_NOINTERFACE; }
        AddRef(); return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() { return InterlockedIncrement(&ref); }
    STDMETHODIMP_(ULONG) Release() { LONG n = InterlockedDecrement(&ref); if (!n) delete this; return n; }
    ATTRS(a)
    HRESULT Init()
    {
        HRESULT hr = MFCreateAttributes(&a, 4); if (FAILED(hr)) return hr;
        a->SetUINT32(MF_VIRTUALCAMERA_PROVIDE_ASSOCIATED_CAMERA_SOURCES, 1); a->SetGUID(MFT_TRANSFORM_CLSID_Attribute, CLSID_StillvoiceCamera);
        src = new Source(); return src->Init();
    }
    STDMETHODIMP ActivateObject(REFIID r, void** o) { Log("ActivateObject %s", Iid(r)); if (!src) return MF_E_SHUTDOWN; return src->QueryInterface(r, o); }
    STDMETHODIMP ShutdownObject() { return S_OK; }
    STDMETHODIMP DetachObject() { if (src) { src->Release(); src = nullptr; } return S_OK; }
};

struct Factory : IClassFactory
{
    STDMETHODIMP QueryInterface(REFIID r, void** o) { if (r == IID_IUnknown || r == IID_IClassFactory) { *o = static_cast<IClassFactory*>(this); return S_OK; } *o = nullptr; return E_NOINTERFACE; }
    STDMETHODIMP_(ULONG) AddRef() { return 2; }   // one static instance
    STDMETHODIMP_(ULONG) Release() { return 1; }
    STDMETHODIMP CreateInstance(IUnknown* outer, REFIID r, void** o)
    {
        *o = nullptr; if (outer) return CLASS_E_NOAGGREGATION;
        Activator* a = new Activator(); HRESULT hr = a->Init(); Log("Factory::CreateInstance init=0x%08X", hr);
        if (SUCCEEDED(hr)) hr = a->QueryInterface(r, o);
        a->Release(); return hr;
    }
    STDMETHODIMP LockServer(BOOL) { return S_OK; }
};
static Factory g_factory;

BOOL APIENTRY DllMain(HMODULE m, DWORD why, LPVOID) { if (why == DLL_PROCESS_ATTACH) { g_mod = m; DisableThreadLibraryCalls(m); } return TRUE; }
STDAPI DllCanUnloadNow() { return g_objs == 0 ? S_OK : S_FALSE; }
STDAPI DllGetClassObject(REFCLSID c, REFIID r, LPVOID* o) { if (c != CLSID_StillvoiceCamera) { *o = nullptr; return CLASS_E_CLASSNOTAVAILABLE; } return g_factory.QueryInterface(r, o); }

// A virtual camera must be registered in HKEY_LOCAL_MACHINE for Frame Server to find it, so regsvr32 needs administrator rights.
// The DLL must also sit where LocalService can read it (Program Files), not in a user's profile folder.
static void KeyPath(wchar_t* b, size_t n) { wsprintfW(b, L"Software\\Classes\\CLSID\\%s", CLSID_TEXT); (void)n; }
STDAPI DllRegisterServer()
{
    wchar_t path[MAX_PATH], key[128], sub[160]; GetModuleFileNameW(g_mod, path, MAX_PATH); KeyPath(key, 128); wsprintfW(sub, L"%s\\InprocServer32", key);
    HKEY k; LONG e = RegCreateKeyExW(HKEY_LOCAL_MACHINE, sub, 0, nullptr, 0, KEY_WRITE | KEY_WOW64_64KEY, nullptr, &k, nullptr);
    if (e) return HRESULT_FROM_WIN32(e);
    RegSetValueExW(k, nullptr, 0, REG_SZ, (const BYTE*)path, (DWORD)((lstrlenW(path) + 1) * 2));
    const wchar_t* tm = L"Both"; RegSetValueExW(k, L"ThreadingModel", 0, REG_SZ, (const BYTE*)tm, 10); RegCloseKey(k);
    return S_OK;
}
STDAPI DllUnregisterServer() { wchar_t key[128]; KeyPath(key, 128); LONG e = RegDeleteTreeW(HKEY_LOCAL_MACHINE, key); return e == ERROR_FILE_NOT_FOUND ? S_OK : HRESULT_FROM_WIN32(e); }

// ---- called by Stillvoice.exe (the DLL is loaded into the app too) ----
static IMFVirtualCamera* g_vc;
STDAPI SvCamStart()
{
    if (g_vc) return S_OK;
    HRESULT hr = MFStartup(MF_VERSION); if (FAILED(hr)) return hr;
    hr = MFCreateVirtualCamera(MFVirtualCameraType_SoftwareCameraSource, MFVirtualCameraLifetime_Session, MFVirtualCameraAccess_CurrentUser, L"Stillvoice Camera", CLSID_TEXT, nullptr, 0, &g_vc);
    if (SUCCEEDED(hr)) hr = g_vc->Start(nullptr);
    if (FAILED(hr)) { if (g_vc) { g_vc->Remove(); g_vc->Release(); g_vc = nullptr; } MFShutdown(); }
    return hr;
}
STDAPI SvCamStop()
{
    if (!g_vc) return S_OK;
    g_vc->Remove(); g_vc->Release(); g_vc = nullptr; MFShutdown();
    return S_OK;
}
