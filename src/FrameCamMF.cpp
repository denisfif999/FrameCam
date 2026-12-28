#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <sddl.h>
#include <mmsystem.h>
#include <unknwn.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <mfobjects.h>
#include <ks.h>
#include <ksmedia.h>
#include <stdint.h>
#include <string.h>
#include <stdlib.h>
#include <atomic>
#include <new>

// ============================================================================
// FrameCam Windows 11 Media Foundation Virtual Camera COM Source
// Runs inside Windows Camera Frame Server (svchost.exe) and reads live NV12
// frames from the shared file-backed ring buffer C:\ProgramData\FrameCam\framebuf.bin
// Uses non-blocking RequestSample + dedicated TIME_CRITICAL delivery worker
// with cross-session instant wake event (Global\FrameCamMF_FrameReady).
// ============================================================================

// {7B3E4A12-8F29-4C6D-9E15-2A7C8B4D1E90}
static const GUID CLSID_FrameCamMFSource =
    { 0x7b3e4a12, 0x8f29, 0x4c6d, { 0x9e, 0x15, 0x2a, 0x7c, 0x8b, 0x4d, 0x1e, 0x90 } };
static const wchar_t* CLSID_STR = L"{7B3E4A12-8F29-4C6D-9E15-2A7C8B4D1E90}";
static const wchar_t* SHM_FILE_PATH = L"C:\\ProgramData\\FrameCam\\framebuf.bin";
static const wchar_t* FRAME_READY_EVENT_NAME = L"Global\\FrameCamMF_FrameReady";

// Windows 11 Media Foundation Device / FrameServer GUIDs
static const GUID kMF_DEVICESTREAM_STREAM_CATEGORY =
    { 0x2939e7b8, 0xa62e, 0x4579, { 0xb6, 0x74, 0xd4, 0x07, 0x3d, 0xfa, 0xbb, 0xba } };
static const GUID kMF_DEVICESTREAM_STREAM_ID =
    { 0x11bd5120, 0xd124, 0x446b, { 0x88, 0xe6, 0x17, 0x06, 0x02, 0x57, 0xff, 0xf9 } };
static const GUID kMF_DEVICESTREAM_FRAMESERVER_SHARED =
    { 0x1cb378e9, 0xb279, 0x41d4, { 0xaf, 0x97, 0x34, 0xa2, 0x43, 0xe6, 0x83, 0x20 } };
static const GUID kMF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES =
    { 0x17145fd1, 0x1b2b, 0x423c, { 0x80, 0x01, 0x2b, 0x68, 0x33, 0xed, 0x35, 0x88 } };
static const GUID kPINNAME_VIDEO_CAPTURE =
    { 0xfb6c4281, 0x0353, 0x11d1, { 0x90, 0x5f, 0x00, 0x00, 0xc0, 0xcc, 0x16, 0xba } };
static const GUID kMF_VIRTUALCAMERA_PROVIDE_ASSOCIATED_CAMERA_SOURCES =
    { 0xf0273718, 0x4a4d, 0x4ac5, { 0xa1, 0x5d, 0x30, 0x5e, 0xb5, 0xe9, 0x06, 0x67 } };
static const GUID kMFT_TRANSFORM_CLSID_Attribute =
    { 0x6821c42b, 0x65a4, 0x4e82, { 0x99, 0xbc, 0x9a, 0x88, 0x20, 0x5e, 0xcd, 0x0c } };
static const GUID kMF_DEVICEMFT_SENSORPROFILE_COLLECTION =
    { 0x36ebdc44, 0xb12c, 0x441b, { 0x89, 0xf4, 0x08, 0xb2, 0xf4, 0x1a, 0x9c, 0xfc } };
static const GUID kKSCAMERAPROFILE_Legacy =
    { 0xb4894d81, 0x62b7, 0x4eec, { 0x87, 0x40, 0x80, 0x65, 0x8c, 0x4a, 0x9d, 0x3e } };

struct DECLSPEC_NOVTABLE IFrameCamSensorProfile : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE GetProfileId(void* pId) = 0;
    virtual HRESULT STDMETHODCALLTYPE AddProfileFilter(UINT32 StreamId, LPCWSTR wzFilterSetString) = 0;
    virtual HRESULT STDMETHODCALLTYPE IsMediaTypeSupported(UINT32 StreamId, IMFMediaType* pMediaType, BOOL* pfSupported) = 0;
    virtual HRESULT STDMETHODCALLTYPE AddBlockedControl(LPCWSTR wzBlockedControl) = 0;
};

struct DECLSPEC_NOVTABLE IFrameCamSensorProfileCollection : public IUnknown {
    virtual DWORD STDMETHODCALLTYPE GetProfileCount() = 0;
    virtual HRESULT STDMETHODCALLTYPE GetProfile(DWORD Index, IFrameCamSensorProfile** ppProfile) = 0;
    virtual HRESULT STDMETHODCALLTYPE AddProfile(IFrameCamSensorProfile* pProfile) = 0;
    virtual HRESULT STDMETHODCALLTYPE FindProfile(void* ProfileId, IFrameCamSensorProfile** ppProfile) = 0;
    virtual void STDMETHODCALLTYPE RemoveProfileByIndex(DWORD Index) = 0;
    virtual void STDMETHODCALLTYPE RemoveProfile(void* ProfileId) = 0;
};

typedef HRESULT (WINAPI *PFN_MFCreateSensorProfileCollection)(IFrameCamSensorProfileCollection**);
typedef HRESULT (WINAPI *PFN_MFCreateSensorProfile)(REFGUID, UINT32, LPCWSTR, IFrameCamSensorProfile**);

// IMFMediaStream2 (Windows 10/11)
static const GUID kIID_IMFMediaStream2 =
    { 0xc5bc37d6, 0x75c7, 0x46a1, { 0xa1, 0x32, 0x81, 0xb5, 0xf7, 0x23, 0xc2, 0x0f } };

enum kMF_STREAM_STATE {
    kMF_STREAM_STATE_STOPPED = 0,
    kMF_STREAM_STATE_PAUSED  = 1,
    kMF_STREAM_STATE_RUNNING = 2
};

struct DECLSPEC_NOVTABLE IFrameCamMediaStream2 : public IMFMediaStream {
    virtual HRESULT STDMETHODCALLTYPE SetStreamState(kMF_STREAM_STATE value) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetStreamState(kMF_STREAM_STATE* value) = 0;
};

// IKsControl (ksproxy.h)
static const GUID kIID_IKsControl =
    { 0x28f54685, 0x06fd, 0x11d2, { 0xb2, 0x7a, 0x00, 0xa0, 0xc9, 0x22, 0x31, 0x96 } };

struct DECLSPEC_NOVTABLE IFrameCamKsControl : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE KsProperty(PKSPROPERTY Property, ULONG PropertyLength, LPVOID PropertyData, ULONG DataLength, ULONG* BytesReturned) = 0;
    virtual HRESULT STDMETHODCALLTYPE KsMethod(PKSMETHOD Method, ULONG MethodLength, LPVOID MethodData, ULONG DataLength, ULONG* BytesReturned) = 0;
    virtual HRESULT STDMETHODCALLTYPE KsEvent(PKSEVENT Event, ULONG EventLength, LPVOID EventData, ULONG DataLength, ULONG* BytesReturned) = 0;
};

// IMFSampleAllocatorControl (Windows 10/11 FrameServer zero-copy allocator)
static const GUID kIID_IMFSampleAllocatorControl =
    { 0xda62b958, 0x3a38, 0x4a97, { 0xbd, 0x27, 0x14, 0x9c, 0x64, 0x0c, 0x07, 0x71 } };

enum kMFSampleAllocatorUsage {
    kMFSampleAllocatorUsage_UsesProvidedAllocator = 0,
    kMFSampleAllocatorUsage_UsesCustomAllocator   = 1,
    kMFSampleAllocatorUsage_DoesNotAllocate       = 2
};

struct DECLSPEC_NOVTABLE IFrameCamSampleAllocatorControl : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE SetDefaultAllocator(DWORD dwOutputStreamID, IUnknown* pAllocator) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetAllocatorUsage(DWORD dwOutputStreamID, DWORD* pdwInputStreamID, kMFSampleAllocatorUsage* peUsage) = 0;
};

// Shared file header (C:\ProgramData\FrameCam\framebuf.bin)
#pragma pack(push, 1)
struct SharedHeader {
    uint32_t magic;          // 0x46434D46 ('FCMF')
    uint32_t version;        // 1
    uint32_t width;
    uint32_t height;
    uint32_t fps;
    volatile uint32_t write_idx;
    volatile uint32_t read_idx;
    volatile uint32_t state; // 1=starting, 2=active, 3=stopping
    uint32_t slot_offsets[3];
    uint32_t reserved[5];
};
#pragma pack(pop)

static const uint32_t kSHM_MAGIC = 0x46434D46;
static HMODULE g_hModule = nullptr;
static std::atomic<long> g_dllRefs(0);

static HANDLE CreateCrossSessionFrameEvent() {
    PSECURITY_DESCRIPTOR pSD = nullptr;
    SECURITY_ATTRIBUTES sa{};
    sa.nLength = sizeof(sa);
    sa.bInheritHandle = FALSE;
    HANDLE hEvt = nullptr;
    if (ConvertStringSecurityDescriptorToSecurityDescriptorW(
            L"D:(A;;0x1F0003;;;WD)(A;;0x1F0003;;;AC)S:(ML;;NW;;;LW)", SDDL_REVISION_1, &pSD, nullptr)) {
        sa.lpSecurityDescriptor = pSD;
        hEvt = CreateEventW(&sa, FALSE, FALSE, FRAME_READY_EVENT_NAME);
        LocalFree(pSD);
    }
    if (!hEvt) {
        hEvt = OpenEventW(SYNCHRONIZE | EVENT_MODIFY_STATE, FALSE, FRAME_READY_EVENT_NAME);
    }
    return hEvt;
}

// ============================================================================
// Shared Frame Reader (maps C:\ProgramData\FrameCam\framebuf.bin read-only)
// ============================================================================
class SharedFrameReader {
    HANDLE hFile = INVALID_HANDLE_VALUE;
    HANDLE hMap = nullptr;
    const uint8_t* base = nullptr;
    size_t mapSize = 0;
    uint32_t lastSeq = 0;
    uint8_t* scaleBuf = nullptr;
    size_t scaleBufSize = 0;

public:
    ~SharedFrameReader() { Close(); }

    void Close() {
        if (base) { UnmapViewOfFile(base); base = nullptr; }
        if (hMap) { CloseHandle(hMap); hMap = nullptr; }
        if (hFile != INVALID_HANDLE_VALUE) { CloseHandle(hFile); hFile = INVALID_HANDLE_VALUE; }
        if (scaleBuf) { free(scaleBuf); scaleBuf = nullptr; }
        scaleBufSize = 0;
        mapSize = 0;
        lastSeq = 0;
    }

    bool EnsureMapped() {
        if (base) {
            const SharedHeader* hdr = reinterpret_cast<const SharedHeader*>(base);
            if (hdr->magic == kSHM_MAGIC && hdr->state != 3) return true;
            Close();
        }
        hFile = CreateFileW(SHM_FILE_PATH, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                            nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (hFile == INVALID_HANDLE_VALUE) return false;

        LARGE_INTEGER fsz{};
        if (!GetFileSizeEx(hFile, &fsz) || fsz.QuadPart < (LONGLONG)sizeof(SharedHeader)) {
            Close();
            return false;
        }
        hMap = CreateFileMappingW(hFile, nullptr, PAGE_READONLY, 0, 0, nullptr);
        if (!hMap) { Close(); return false; }

        base = reinterpret_cast<const uint8_t*>(MapViewOfFile(hMap, FILE_MAP_READ, 0, 0, 0));
        if (!base) { Close(); return false; }

        mapSize = (size_t)fsz.QuadPart;
        const SharedHeader* hdr = reinterpret_cast<const SharedHeader*>(base);
        if (hdr->magic != kSHM_MAGIC || hdr->width == 0 || hdr->height == 0) {
            Close();
            return false;
        }
        return true;
    }

    bool GetFormat(uint32_t& w, uint32_t& h, uint32_t& fps) {
        if (!EnsureMapped()) {
            w = 1920; h = 1080; fps = 30;
            return false;
        }
        const SharedHeader* hdr = reinterpret_cast<const SharedHeader*>(base);
        w = hdr->width;
        h = hdr->height;
        fps = hdr->fps > 0 ? hdr->fps : 30;
        return true;
    }

    uint32_t GetLiveFps(uint32_t defaultFps) {
        if (EnsureMapped()) {
            const SharedHeader* hdr = reinterpret_cast<const SharedHeader*>(base);
            if (hdr->magic == kSHM_MAGIC && hdr->fps > 0) return hdr->fps;
        }
        return defaultFps > 0 ? defaultFps : 30;
    }

    bool HasFreshFrame() {
        if (!EnsureMapped()) return false;
        const SharedHeader* hdr = reinterpret_cast<const SharedHeader*>(base);
        return hdr->state == 2 && hdr->read_idx != 0 && hdr->read_idx != lastSeq;
    }

    bool CopyToMediaBuffer(IMFMediaBuffer* pBuf, uint32_t expectedW, uint32_t expectedH, const uint8_t* fallbackNV12) {
        if (!pBuf) return false;
        DWORD frameBytes = expectedW * expectedH * 3 / 2;
        const uint8_t* src = fallbackNV12;

        if (EnsureMapped()) {
            const SharedHeader* hdr = reinterpret_cast<const SharedHeader*>(base);
            if (hdr->state == 2 && hdr->read_idx != 0) {
                uint32_t sw = hdr->width;
                uint32_t sh = hdr->height;
                uint32_t seq = hdr->read_idx;
                uint32_t off = hdr->slot_offsets[seq % 3];
                if (sw == expectedW && sh == expectedH) {
                    if ((size_t)off + 64 + frameBytes <= mapSize) {
                        MemoryBarrier();
                        src = base + off + 64;
                        lastSeq = seq;
                    }
                } else if (sw > 0 && sh > 0) {
                    size_t srcBytes = (size_t)sw * (size_t)sh * 3 / 2;
                    if ((size_t)off + 64 + srcBytes <= mapSize) {
                        if (!scaleBuf || scaleBufSize < frameBytes) {
                            uint8_t* nb = static_cast<uint8_t*>(realloc(scaleBuf, frameBytes));
                            if (nb) {
                                scaleBuf = nb;
                                scaleBufSize = frameBytes;
                            }
                        }
                        if (scaleBuf) {
                            MemoryBarrier();
                            const uint8_t* sY = base + off + 64;
                            const uint8_t* sUV = sY + (size_t)sw * (size_t)sh;
                            uint8_t* dY = scaleBuf;
                            uint8_t* dUV = scaleBuf + (size_t)expectedW * (size_t)expectedH;
                            for (uint32_t dy = 0; dy < expectedH; dy++) {
                                uint32_t sy = (dy * sh) / expectedH;
                                const uint8_t* sRow = sY + (size_t)sy * sw;
                                uint8_t* dRow = dY + (size_t)dy * expectedW;
                                for (uint32_t dx = 0; dx < expectedW; dx++) {
                                    dRow[dx] = sRow[(dx * sw) / expectedW];
                                }
                            }
                            uint32_t sUvW = sw / 2, sUvH = sh / 2;
                            uint32_t dUvW = expectedW / 2, dUvH = expectedH / 2;
                            for (uint32_t dy = 0; dy < dUvH; dy++) {
                                uint32_t sy = (dy * sUvH) / dUvH;
                                const uint8_t* sRow = sUV + (size_t)sy * sw;
                                uint8_t* dRow = dUV + (size_t)dy * expectedW;
                                for (uint32_t dx = 0; dx < dUvW; dx++) {
                                    uint32_t sx = (dx * sUvW) / dUvW;
                                    dRow[dx * 2] = sRow[sx * 2];
                                    dRow[dx * 2 + 1] = sRow[sx * 2 + 1];
                                }
                            }
                            src = scaleBuf;
                            lastSeq = seq;
                        }
                    }
                }
            }
        }
        if (!src) return false;

        IMF2DBuffer* p2d = nullptr;
        if (SUCCEEDED(pBuf->QueryInterface(IID_IMF2DBuffer, reinterpret_cast<void**>(&p2d))) && p2d) {
            HRESULT hr = p2d->ContiguousCopyFrom(src, frameBytes);
            p2d->Release();
            if (SUCCEEDED(hr)) {
                pBuf->SetCurrentLength(frameBytes);
                return true;
            }
        }

        BYTE* dst = nullptr;
        if (SUCCEEDED(pBuf->Lock(&dst, nullptr, nullptr))) {
            memcpy(dst, src, frameBytes);
            pBuf->Unlock();
            pBuf->SetCurrentLength(frameBytes);
            return true;
        }
        return false;
    }
};

// Helper: create NV12 video IMFMediaType
static HRESULT CreateNV12MediaType(uint32_t w, uint32_t h, uint32_t fps, IMFMediaType** ppType) {
    IMFMediaType* pType = nullptr;
    HRESULT hr = MFCreateMediaType(&pType);
    if (FAILED(hr)) return hr;

    pType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    pType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
    MFSetAttributeSize(pType, MF_MT_FRAME_SIZE, w, h);
    MFSetAttributeRatio(pType, MF_MT_FRAME_RATE, fps, 1);
    MFSetAttributeRatio(pType, MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
    pType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    pType->SetUINT32(MF_MT_DEFAULT_STRIDE, w);
    pType->SetUINT32(MF_MT_SAMPLE_SIZE, w * h * 3 / 2);
    pType->SetUINT32(MF_MT_ALL_SAMPLES_INDEPENDENT, TRUE);
    pType->SetUINT32(MF_MT_FIXED_SIZE_SAMPLES, TRUE);
    uint64_t bitrate = (uint64_t)w * h * 12ULL * fps;
    if (bitrate > 0xFFFFFFFFULL) bitrate = 0xFFFFFFFFULL;
    pType->SetUINT32(MF_MT_AVG_BITRATE, (UINT32)bitrate);
    MFSetAttributeRatio(pType, MF_MT_FRAME_RATE_RANGE_MIN, fps, 1);
    MFSetAttributeRatio(pType, MF_MT_FRAME_RATE_RANGE_MAX, fps, 1);
    pType->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235);
    pType->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709);

    *ppType = pType;
    return S_OK;
}

class FrameCamSource;

// ============================================================================
// FrameCamStream: IMFMediaStream2 + IKsControl
// Non-blocking RequestSample + dedicated TIME_CRITICAL delivery worker thread
// ============================================================================
class FrameCamStream : public IFrameCamMediaStream2, public IFrameCamKsControl {
    static const int kMaxTokens = 32;

    std::atomic<long> refs{1};
    CRITICAL_SECTION cs;
    FrameCamSource* parent = nullptr;
    IMFMediaEventQueue* eventQueue = nullptr;
    IMFStreamDescriptor* streamDesc = nullptr;
    IMFAttributes* streamAttrs = nullptr;
    IMFMediaType* currentMediaType = nullptr;
    IMFVideoSampleAllocator* allocator = nullptr;
    bool allocatorInitialized = false;
    SharedFrameReader reader;

    uint32_t width = 1920, height = 1080, fps = 30;
    uint8_t* blankBuf = nullptr;
    kMF_STREAM_STATE state = kMF_STREAM_STATE_STOPPED;
    bool shutdown = false;
    LARGE_INTEGER qpcFreq{};

    // Non-blocking token ring queue
    IUnknown* tokenQueue[kMaxTokens]{};
    int tokenHead = 0;
    int tokenTail = 0;
    int tokenCount = 0;

    HANDLE hWakeWorker = nullptr;
    HANDLE hGlobalFrameEvent = nullptr;
    HANDLE hWorkerThread = nullptr;
    volatile bool stopWorker = false;

    static DWORD WINAPI WorkerThreadEntry(LPVOID param) {
        auto* self = static_cast<FrameCamStream*>(param);
        self->WorkerLoop();
        return 0;
    }

    void WorkerLoop();
    void StopWorkerAndClearTokens();

public:
    FrameCamStream(FrameCamSource* src, uint32_t w, uint32_t h, uint32_t f);
    ~FrameCamStream();

    HRESULT Initialize();
    HRESULT SetAllocator(IUnknown* pAllocator) {
        if (!pAllocator) return E_POINTER;
        EnterCriticalSection(&cs);
        if (allocator) {
            if (allocatorInitialized) { allocator->UninitializeSampleAllocator(); allocatorInitialized = false; }
            allocator->Release();
            allocator = nullptr;
        }
        HRESULT hr = pAllocator->QueryInterface(IID_IMFVideoSampleAllocator, reinterpret_cast<void**>(&allocator));
        LeaveCriticalSection(&cs);
        return hr;
    }
    bool IsRunning() {
        EnterCriticalSection(&cs);
        bool r = !shutdown && state == kMF_STREAM_STATE_RUNNING;
        LeaveCriticalSection(&cs);
        return r;
    }
    HRESULT EmitRestartEvent(const PROPVARIANT* pvarStart) {
        EnterCriticalSection(&cs);
        HRESULT hr = shutdown ? MF_E_SHUTDOWN : eventQueue->QueueEventParamVar(MEStreamStarted, GUID_NULL, S_OK, pvarStart);
        LeaveCriticalSection(&cs);
        return hr;
    }
    HRESULT Start(const PROPVARIANT* pvarStart);
    HRESULT Stop();
    HRESULT Shutdown();
    IMFStreamDescriptor* GetDescNoAddRef() { return streamDesc; }
    IMFAttributes* GetAttrsNoAddRef() { return streamAttrs; }

    // IUnknown
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override;
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override {
        long r = --refs;
        if (r == 0) delete this;
        return r;
    }

    // IMFMediaEventGenerator (never hold cs across blocking GetEvent!)
    HRESULT STDMETHODCALLTYPE GetEvent(DWORD dwFlags, IMFMediaEvent** ppEvent) override {
        IMFMediaEventQueue* q = nullptr;
        EnterCriticalSection(&cs);
        if (!shutdown && eventQueue) { q = eventQueue; q->AddRef(); }
        LeaveCriticalSection(&cs);
        if (!q) return MF_E_SHUTDOWN;
        HRESULT hr = q->GetEvent(dwFlags, ppEvent);
        q->Release();
        return hr;
    }
    HRESULT STDMETHODCALLTYPE BeginGetEvent(IMFAsyncCallback* pCallback, IUnknown* punkState) override {
        EnterCriticalSection(&cs);
        HRESULT hr = shutdown ? MF_E_SHUTDOWN : eventQueue->BeginGetEvent(pCallback, punkState);
        LeaveCriticalSection(&cs);
        return hr;
    }
    HRESULT STDMETHODCALLTYPE EndGetEvent(IMFAsyncResult* pResult, IMFMediaEvent** ppEvent) override {
        EnterCriticalSection(&cs);
        HRESULT hr = shutdown ? MF_E_SHUTDOWN : eventQueue->EndGetEvent(pResult, ppEvent);
        LeaveCriticalSection(&cs);
        return hr;
    }
    HRESULT STDMETHODCALLTYPE QueueEvent(MediaEventType met, REFGUID guidExtendedType, HRESULT hrStatus, const PROPVARIANT* pvValue) override {
        EnterCriticalSection(&cs);
        HRESULT hr = shutdown ? MF_E_SHUTDOWN : eventQueue->QueueEventParamVar(met, guidExtendedType, hrStatus, pvValue);
        LeaveCriticalSection(&cs);
        return hr;
    }

    // IMFMediaStream
    HRESULT STDMETHODCALLTYPE GetMediaSource(IMFMediaSource** ppMediaSource) override;
    HRESULT STDMETHODCALLTYPE GetStreamDescriptor(IMFStreamDescriptor** ppStreamDescriptor) override {
        if (!ppStreamDescriptor) return E_POINTER;
        EnterCriticalSection(&cs);
        if (shutdown || !streamDesc) { LeaveCriticalSection(&cs); return MF_E_SHUTDOWN; }
        *ppStreamDescriptor = streamDesc;
        streamDesc->AddRef();
        LeaveCriticalSection(&cs);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE RequestSample(IUnknown* pToken) override;

    // IMFMediaStream2
    HRESULT STDMETHODCALLTYPE SetStreamState(kMF_STREAM_STATE value) override {
        EnterCriticalSection(&cs);
        if (shutdown) { LeaveCriticalSection(&cs); return MF_E_SHUTDOWN; }
        state = value;
        if (hWakeWorker) SetEvent(hWakeWorker);
        LeaveCriticalSection(&cs);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetStreamState(kMF_STREAM_STATE* value) override {
        if (!value) return E_POINTER;
        EnterCriticalSection(&cs);
        *value = state;
        LeaveCriticalSection(&cs);
        return S_OK;
    }

    // IKsControl
    HRESULT STDMETHODCALLTYPE KsProperty(PKSPROPERTY, ULONG, LPVOID, ULONG, ULONG* BytesReturned) override {
        if (BytesReturned) *BytesReturned = 0;
        return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
    }
    HRESULT STDMETHODCALLTYPE KsMethod(PKSMETHOD, ULONG, LPVOID, ULONG, ULONG* BytesReturned) override {
        if (BytesReturned) *BytesReturned = 0;
        return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
    }
    HRESULT STDMETHODCALLTYPE KsEvent(PKSEVENT, ULONG, LPVOID, ULONG, ULONG* BytesReturned) override {
        if (BytesReturned) *BytesReturned = 0;
        return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
    }
};

// ============================================================================
// FrameCamSource: IMFMediaSourceEx + IMFGetService + IKsControl + IMFAttributes + IMFSampleAllocatorControl
// ============================================================================
class FrameCamSource : public IMFMediaSourceEx, public IMFGetService, public IFrameCamKsControl, public IMFAttributes, public IFrameCamSampleAllocatorControl {
    std::atomic<long> refs{1};
    CRITICAL_SECTION cs;
    IMFMediaEventQueue* eventQueue = nullptr;
    IMFPresentationDescriptor* presDesc = nullptr;
    IMFAttributes* sourceAttrs = nullptr;
    FrameCamStream* stream = nullptr;
    bool shutdown = false;
    bool startedOnce = false;

public:
    FrameCamSource() {
        g_dllRefs++;
        InitializeCriticalSection(&cs);
    }
    ~FrameCamSource() {
        if (stream) { stream->Release(); stream = nullptr; }
        if (presDesc) { presDesc->Release(); presDesc = nullptr; }
        if (sourceAttrs) { sourceAttrs->Release(); sourceAttrs = nullptr; }
        if (eventQueue) { eventQueue->Release(); eventQueue = nullptr; }
        DeleteCriticalSection(&cs);
        g_dllRefs--;
    }

    HRESULT Initialize(IMFAttributes* activateAttrs) {
        HRESULT hr = MFCreateEventQueue(&eventQueue);
        if (FAILED(hr)) return hr;

        hr = MFCreateAttributes(&sourceAttrs, 8);
        if (FAILED(hr)) return hr;
        if (activateAttrs) {
            activateAttrs->CopyAllItems(sourceAttrs);
        }

        // Attach Sensor Profile Collection (required by Windows 11 FrameServer, lives in mfsensorgroup.dll)
        HMODULE hSg = GetModuleHandleW(L"mfsensorgroup.dll");
        if (!hSg) hSg = LoadLibraryW(L"mfsensorgroup.dll");
        if (hSg) {
            auto pCreateCol = reinterpret_cast<PFN_MFCreateSensorProfileCollection>(GetProcAddress(hSg, "MFCreateSensorProfileCollection"));
            auto pCreateProf = reinterpret_cast<PFN_MFCreateSensorProfile>(GetProcAddress(hSg, "MFCreateSensorProfile"));
            if (pCreateCol && pCreateProf) {
                IFrameCamSensorProfileCollection* col = nullptr;
                if (SUCCEEDED(pCreateCol(&col)) && col) {
                    IFrameCamSensorProfile* prof = nullptr;
                    if (SUCCEEDED(pCreateProf(kKSCAMERAPROFILE_Legacy, 0, nullptr, &prof)) && prof) {
                        prof->AddProfileFilter(0, L"((RES==;FRT<=30,1;SUT==))");
                        col->AddProfile(prof);
                        prof->Release();
                    }
                    static const GUID kKSCAMERAPROFILE_HFR =
                        { 0x2467c462, 0x993e, 0x4230, { 0xa5, 0x0a, 0x77, 0x21, 0x3c, 0x9e, 0xb5, 0x52 } };
                    IFrameCamSensorProfile* profHfr = nullptr;
                    if (SUCCEEDED(pCreateProf(kKSCAMERAPROFILE_HFR, 0, nullptr, &profHfr)) && profHfr) {
                        profHfr->AddProfileFilter(0, L"((RES==;FRT>=60,1;SUT==))");
                        col->AddProfile(profHfr);
                        profHfr->Release();
                    }
                    sourceAttrs->SetUnknown(kMF_DEVICEMFT_SENSORPROFILE_COLLECTION, col);
                    col->Release();
                }
            }
        }

        uint32_t w = 1920, h = 1080, fps = 30;
        SharedFrameReader probe;
        probe.GetFormat(w, h, fps);

        stream = new (std::nothrow) FrameCamStream(this, w, h, fps);
        if (!stream) return E_OUTOFMEMORY;
        hr = stream->Initialize();
        if (FAILED(hr)) return hr;

        IMFStreamDescriptor* sd = stream->GetDescNoAddRef();
        hr = MFCreatePresentationDescriptor(1, &sd, &presDesc);
        if (FAILED(hr)) return hr;
        presDesc->SelectStream(0);
        return S_OK;
    }

    // IUnknown
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IMFMediaEventGenerator || riid == IID_IMFMediaSource || riid == IID_IMFMediaSourceEx) {
            *ppv = static_cast<IMFMediaSourceEx*>(this);
        } else if (riid == IID_IMFGetService) {
            *ppv = static_cast<IMFGetService*>(this);
        } else if (riid == kIID_IKsControl) {
            *ppv = static_cast<IFrameCamKsControl*>(this);
        } else if (riid == IID_IMFAttributes) {
            *ppv = static_cast<IMFAttributes*>(this);
        } else if (riid == kIID_IMFSampleAllocatorControl) {
            *ppv = static_cast<IFrameCamSampleAllocatorControl*>(this);
        } else {
            *ppv = nullptr;
            return E_NOINTERFACE;
        }
        AddRef();
        return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override {
        long r = --refs;
        if (r == 0) delete this;
        return r;
    }

    // IMFAttributes forwarding to sourceAttrs
    HRESULT STDMETHODCALLTYPE GetItem(REFGUID k, PROPVARIANT* v) override { return sourceAttrs->GetItem(k, v); }
    HRESULT STDMETHODCALLTYPE GetItemType(REFGUID k, MF_ATTRIBUTE_TYPE* t) override { return sourceAttrs->GetItemType(k, t); }
    HRESULT STDMETHODCALLTYPE CompareItem(REFGUID k, REFPROPVARIANT v, WINBOOL* r) override { return sourceAttrs->CompareItem(k, v, r); }
    HRESULT STDMETHODCALLTYPE Compare(IMFAttributes* o, MF_ATTRIBUTES_MATCH_TYPE t, WINBOOL* r) override { return sourceAttrs->Compare(o, t, r); }
    HRESULT STDMETHODCALLTYPE GetUINT32(REFGUID k, UINT32* v) override { return sourceAttrs->GetUINT32(k, v); }
    HRESULT STDMETHODCALLTYPE GetUINT64(REFGUID k, UINT64* v) override { return sourceAttrs->GetUINT64(k, v); }
    HRESULT STDMETHODCALLTYPE GetDouble(REFGUID k, double* v) override { return sourceAttrs->GetDouble(k, v); }
    HRESULT STDMETHODCALLTYPE GetGUID(REFGUID k, GUID* v) override { return sourceAttrs->GetGUID(k, v); }
    HRESULT STDMETHODCALLTYPE GetStringLength(REFGUID k, UINT32* l) override { return sourceAttrs->GetStringLength(k, l); }
    HRESULT STDMETHODCALLTYPE GetString(REFGUID k, LPWSTR v, UINT32 s, UINT32* l) override { return sourceAttrs->GetString(k, v, s, l); }
    HRESULT STDMETHODCALLTYPE GetAllocatedString(REFGUID k, LPWSTR* v, UINT32* l) override { return sourceAttrs->GetAllocatedString(k, v, l); }
    HRESULT STDMETHODCALLTYPE GetBlobSize(REFGUID k, UINT32* s) override { return sourceAttrs->GetBlobSize(k, s); }
    HRESULT STDMETHODCALLTYPE GetBlob(REFGUID k, UINT8* b, UINT32 s, UINT32* l) override { return sourceAttrs->GetBlob(k, b, s, l); }
    HRESULT STDMETHODCALLTYPE GetAllocatedBlob(REFGUID k, UINT8** b, UINT32* l) override { return sourceAttrs->GetAllocatedBlob(k, b, l); }
    HRESULT STDMETHODCALLTYPE GetUnknown(REFGUID k, REFIID r, LPVOID* v) override { return sourceAttrs->GetUnknown(k, r, v); }
    HRESULT STDMETHODCALLTYPE SetItem(REFGUID k, REFPROPVARIANT v) override { return sourceAttrs->SetItem(k, v); }
    HRESULT STDMETHODCALLTYPE DeleteItem(REFGUID k) override { return sourceAttrs->DeleteItem(k); }
    HRESULT STDMETHODCALLTYPE DeleteAllItems() override { return sourceAttrs->DeleteAllItems(); }
    HRESULT STDMETHODCALLTYPE SetUINT32(REFGUID k, UINT32 v) override { return sourceAttrs->SetUINT32(k, v); }
    HRESULT STDMETHODCALLTYPE SetUINT64(REFGUID k, UINT64 v) override { return sourceAttrs->SetUINT64(k, v); }
    HRESULT STDMETHODCALLTYPE SetDouble(REFGUID k, double v) override { return sourceAttrs->SetDouble(k, v); }
    HRESULT STDMETHODCALLTYPE SetGUID(REFGUID k, REFGUID v) override { return sourceAttrs->SetGUID(k, v); }
    HRESULT STDMETHODCALLTYPE SetString(REFGUID k, LPCWSTR v) override { return sourceAttrs->SetString(k, v); }
    HRESULT STDMETHODCALLTYPE SetBlob(REFGUID k, const UINT8* b, UINT32 s) override { return sourceAttrs->SetBlob(k, b, s); }
    HRESULT STDMETHODCALLTYPE SetUnknown(REFGUID k, IUnknown* v) override { return sourceAttrs->SetUnknown(k, v); }
    HRESULT STDMETHODCALLTYPE LockStore() override { return sourceAttrs->LockStore(); }
    HRESULT STDMETHODCALLTYPE UnlockStore() override { return sourceAttrs->UnlockStore(); }
    HRESULT STDMETHODCALLTYPE GetCount(UINT32* c) override { return sourceAttrs->GetCount(c); }
    HRESULT STDMETHODCALLTYPE GetItemByIndex(UINT32 i, GUID* k, PROPVARIANT* v) override { return sourceAttrs->GetItemByIndex(i, k, v); }
    HRESULT STDMETHODCALLTYPE CopyAllItems(IMFAttributes* d) override { return sourceAttrs->CopyAllItems(d); }

    // IMFMediaEventGenerator (never hold cs across blocking GetEvent!)
    HRESULT STDMETHODCALLTYPE GetEvent(DWORD dwFlags, IMFMediaEvent** ppEvent) override {
        IMFMediaEventQueue* q = nullptr;
        EnterCriticalSection(&cs);
        if (!shutdown && eventQueue) { q = eventQueue; q->AddRef(); }
        LeaveCriticalSection(&cs);
        if (!q) return MF_E_SHUTDOWN;
        HRESULT hr = q->GetEvent(dwFlags, ppEvent);
        q->Release();
        return hr;
    }
    HRESULT STDMETHODCALLTYPE BeginGetEvent(IMFAsyncCallback* pCallback, IUnknown* punkState) override {
        EnterCriticalSection(&cs);
        HRESULT hr = shutdown ? MF_E_SHUTDOWN : eventQueue->BeginGetEvent(pCallback, punkState);
        LeaveCriticalSection(&cs);
        return hr;
    }
    HRESULT STDMETHODCALLTYPE EndGetEvent(IMFAsyncResult* pResult, IMFMediaEvent** ppEvent) override {
        EnterCriticalSection(&cs);
        HRESULT hr = shutdown ? MF_E_SHUTDOWN : eventQueue->EndGetEvent(pResult, ppEvent);
        LeaveCriticalSection(&cs);
        return hr;
    }
    HRESULT STDMETHODCALLTYPE QueueEvent(MediaEventType met, REFGUID guidExtendedType, HRESULT hrStatus, const PROPVARIANT* pvValue) override {
        EnterCriticalSection(&cs);
        HRESULT hr = shutdown ? MF_E_SHUTDOWN : eventQueue->QueueEventParamVar(met, guidExtendedType, hrStatus, pvValue);
        LeaveCriticalSection(&cs);
        return hr;
    }

    // IMFMediaSource
    HRESULT STDMETHODCALLTYPE GetCharacteristics(DWORD* pdwCharacteristics) override {
        if (!pdwCharacteristics) return E_POINTER;
        EnterCriticalSection(&cs);
        if (shutdown) { LeaveCriticalSection(&cs); return MF_E_SHUTDOWN; }
        *pdwCharacteristics = MFMEDIASOURCE_IS_LIVE;
        LeaveCriticalSection(&cs);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE CreatePresentationDescriptor(IMFPresentationDescriptor** ppPD) override {
        if (!ppPD) return E_POINTER;
        EnterCriticalSection(&cs);
        if (shutdown || !presDesc) { LeaveCriticalSection(&cs); return MF_E_SHUTDOWN; }
        HRESULT hr = presDesc->Clone(ppPD);
        LeaveCriticalSection(&cs);
        return hr;
    }
    HRESULT STDMETHODCALLTYPE Start(IMFPresentationDescriptor*, const GUID* pguidTimeFormat, const PROPVARIANT* pvarStartPosition) override {
        if (pguidTimeFormat && *pguidTimeFormat != GUID_NULL) return MF_E_UNSUPPORTED_TIME_FORMAT;
        EnterCriticalSection(&cs);
        if (shutdown) { LeaveCriticalSection(&cs); return MF_E_SHUTDOWN; }

        PROPVARIANT varTime;
        PropVariantInit(&varTime);
        varTime.vt = VT_I8;
        varTime.hVal.QuadPart = MFGetSystemTime();
        const PROPVARIANT* pvStart = pvarStartPosition ? pvarStartPosition : &varTime;

        bool alreadyRunning = startedOnce && stream->IsRunning();
        eventQueue->QueueEventParamVar(MESourceStarted, GUID_NULL, S_OK, &varTime);

        PROPVARIANT varStream;
        PropVariantInit(&varStream);
        varStream.vt = VT_UNKNOWN;
        varStream.punkVal = static_cast<IMFMediaStream*>(stream);
        stream->AddRef();
        eventQueue->QueueEventParamVar(startedOnce ? MEUpdatedStream : MENewStream, GUID_NULL, S_OK, &varStream);
        PropVariantClear(&varStream);
        startedOnce = true;

        HRESULT hr = alreadyRunning ? stream->EmitRestartEvent(pvStart) : stream->Start(pvStart);
        LeaveCriticalSection(&cs);
        return hr;
    }
    HRESULT STDMETHODCALLTYPE Stop() override {
        EnterCriticalSection(&cs);
        if (shutdown) { LeaveCriticalSection(&cs); return MF_E_SHUTDOWN; }
        FrameCamStream* s = stream;
        if (s) s->AddRef();
        LeaveCriticalSection(&cs);

        if (s) {
            s->Stop();
            s->Release();
        }

        EnterCriticalSection(&cs);
        if (!shutdown && eventQueue) {
            eventQueue->QueueEventParamVar(MESourceStopped, GUID_NULL, S_OK, nullptr);
        }
        LeaveCriticalSection(&cs);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Pause() override {
        return MF_E_INVALID_STATE_TRANSITION;
    }
    HRESULT STDMETHODCALLTYPE Shutdown() override {
        FrameCamStream* s = nullptr;
        EnterCriticalSection(&cs);
        if (!shutdown) {
            shutdown = true;
            s = stream;
            if (s) s->AddRef();
            if (eventQueue) eventQueue->Shutdown();
        }
        LeaveCriticalSection(&cs);

        if (s) {
            s->Shutdown();
            s->Release();
        }
        return S_OK;
    }

    // IMFMediaSourceEx
    HRESULT STDMETHODCALLTYPE GetSourceAttributes(IMFAttributes** ppAttributes) override {
        if (!ppAttributes) return E_POINTER;
        EnterCriticalSection(&cs);
        if (shutdown || !sourceAttrs) { LeaveCriticalSection(&cs); return MF_E_SHUTDOWN; }
        *ppAttributes = static_cast<IMFAttributes*>(this);
        AddRef();
        LeaveCriticalSection(&cs);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetStreamAttributes(DWORD dwStreamIdentifier, IMFAttributes** ppAttributes) override {
        if (!ppAttributes) return E_POINTER;
        if (dwStreamIdentifier != 0) return MF_E_INVALIDSTREAMNUMBER;
        EnterCriticalSection(&cs);
        if (shutdown || !stream) { LeaveCriticalSection(&cs); return MF_E_SHUTDOWN; }
        *ppAttributes = stream->GetAttrsNoAddRef();
        (*ppAttributes)->AddRef();
        LeaveCriticalSection(&cs);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetD3DManager(IUnknown*) override {
        return S_OK;
    }

    // IMFGetService
    HRESULT STDMETHODCALLTYPE GetService(REFGUID, REFIID, LPVOID* ppvObject) override {
        if (ppvObject) *ppvObject = nullptr;
        return MF_E_UNSUPPORTED_SERVICE;
    }

    // IMFSampleAllocatorControl
    HRESULT STDMETHODCALLTYPE SetDefaultAllocator(DWORD dwOutputStreamID, IUnknown* pAllocator) override {
        if (dwOutputStreamID != 0) return MF_E_INVALIDSTREAMNUMBER;
        if (!pAllocator) return E_POINTER;
        EnterCriticalSection(&cs);
        HRESULT hr = (shutdown || !stream) ? MF_E_SHUTDOWN : stream->SetAllocator(pAllocator);
        LeaveCriticalSection(&cs);
        return hr;
    }
    HRESULT STDMETHODCALLTYPE GetAllocatorUsage(DWORD dwOutputStreamID, DWORD* pdwInputStreamID, kMFSampleAllocatorUsage* peUsage) override {
        if (dwOutputStreamID != 0) return MF_E_INVALIDSTREAMNUMBER;
        if (!pdwInputStreamID || !peUsage) return E_POINTER;
        *pdwInputStreamID = dwOutputStreamID;
        *peUsage = kMFSampleAllocatorUsage_UsesProvidedAllocator;
        return S_OK;
    }

    // IKsControl
    HRESULT STDMETHODCALLTYPE KsProperty(PKSPROPERTY, ULONG, LPVOID, ULONG, ULONG* BytesReturned) override {
        if (BytesReturned) *BytesReturned = 0;
        return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
    }
    HRESULT STDMETHODCALLTYPE KsMethod(PKSMETHOD, ULONG, LPVOID, ULONG, ULONG* BytesReturned) override {
        if (BytesReturned) *BytesReturned = 0;
        return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
    }
    HRESULT STDMETHODCALLTYPE KsEvent(PKSEVENT, ULONG, LPVOID, ULONG, ULONG* BytesReturned) override {
        if (BytesReturned) *BytesReturned = 0;
        return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
    }
};

// ============================================================================
// FrameCamStream method bodies
// ============================================================================
FrameCamStream::FrameCamStream(FrameCamSource* src, uint32_t w, uint32_t h, uint32_t f)
    : parent(src), width(w), height(h), fps(f > 0 ? f : 30) {
    g_dllRefs++;
    InitializeCriticalSection(&cs);
    QueryPerformanceFrequency(&qpcFreq);
    hWakeWorker = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    hGlobalFrameEvent = CreateCrossSessionFrameEvent();
}

FrameCamStream::~FrameCamStream() {
    StopWorkerAndClearTokens();
    reader.Close();
    if (hGlobalFrameEvent) { CloseHandle(hGlobalFrameEvent); hGlobalFrameEvent = nullptr; }
    if (hWakeWorker) { CloseHandle(hWakeWorker); hWakeWorker = nullptr; }
    if (blankBuf) { free(blankBuf); blankBuf = nullptr; }
    if (allocator) {
        if (allocatorInitialized) { allocator->UninitializeSampleAllocator(); allocatorInitialized = false; }
        allocator->Release();
        allocator = nullptr;
    }
    if (currentMediaType) { currentMediaType->Release(); currentMediaType = nullptr; }
    if (streamDesc) { streamDesc->Release(); streamDesc = nullptr; }
    if (streamAttrs) { streamAttrs->Release(); streamAttrs = nullptr; }
    if (eventQueue) { eventQueue->Release(); eventQueue = nullptr; }
    DeleteCriticalSection(&cs);
    g_dllRefs--;
}

HRESULT FrameCamStream::Initialize() {
    HRESULT hr = MFCreateEventQueue(&eventQueue);
    if (FAILED(hr)) return hr;

    DWORD yBytes = width * height;
    DWORD frameBytes = yBytes * 3 / 2;
    blankBuf = static_cast<uint8_t*>(malloc(frameBytes));
    if (blankBuf) {
        memset(blankBuf, 16, yBytes);
        memset(blankBuf + yBytes, 128, frameBytes - yBytes);
    }

    IMFMediaType* mt = nullptr;
    hr = CreateNV12MediaType(width, height, fps, &mt);
    if (FAILED(hr)) return hr;

    hr = MFCreateStreamDescriptor(0, 1, &mt, &streamDesc);
    if (SUCCEEDED(hr)) {
        IMFMediaTypeHandler* handler = nullptr;
        if (SUCCEEDED(streamDesc->GetMediaTypeHandler(&handler))) {
            handler->SetCurrentMediaType(mt);
            handler->Release();
        }
        streamDesc->SetGUID(kMF_DEVICESTREAM_STREAM_CATEGORY, kPINNAME_VIDEO_CAPTURE);
        streamDesc->SetUINT32(kMF_DEVICESTREAM_STREAM_ID, 0);
        streamDesc->SetUINT32(kMF_DEVICESTREAM_FRAMESERVER_SHARED, 1);
        streamDesc->SetUINT32(kMF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, 0x0001); // Color
        currentMediaType = mt;
        currentMediaType->AddRef();
    }
    mt->Release();
    if (FAILED(hr)) return hr;

    hr = MFCreateAttributes(&streamAttrs, 6);
    if (FAILED(hr)) return hr;
    streamAttrs->SetGUID(kMF_DEVICESTREAM_STREAM_CATEGORY, kPINNAME_VIDEO_CAPTURE);
    streamAttrs->SetUINT32(kMF_DEVICESTREAM_STREAM_ID, 0);
    streamAttrs->SetUINT32(kMF_DEVICESTREAM_FRAMESERVER_SHARED, 1);
    streamAttrs->SetUINT32(kMF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, 0x0001);
    return S_OK;
}

HRESULT FrameCamStream::QueryInterface(REFIID riid, void** ppv) {
    if (!ppv) return E_POINTER;
    if (riid == IID_IUnknown || riid == IID_IMFMediaEventGenerator || riid == IID_IMFMediaStream || riid == kIID_IMFMediaStream2) {
        *ppv = static_cast<IFrameCamMediaStream2*>(this);
    } else if (riid == kIID_IKsControl) {
        *ppv = static_cast<IFrameCamKsControl*>(this);
    } else {
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    AddRef();
    return S_OK;
}

HRESULT FrameCamStream::GetMediaSource(IMFMediaSource** ppMediaSource) {
    if (!ppMediaSource) return E_POINTER;
    EnterCriticalSection(&cs);
    if (shutdown || !parent) { LeaveCriticalSection(&cs); return MF_E_SHUTDOWN; }
    *ppMediaSource = static_cast<IMFMediaSource*>(parent);
    parent->AddRef();
    LeaveCriticalSection(&cs);
    return S_OK;
}

void FrameCamStream::StopWorkerAndClearTokens() {
    HANDLE th = nullptr;
    EnterCriticalSection(&cs);
    stopWorker = true;
    th = hWorkerThread;
    hWorkerThread = nullptr;
    if (hWakeWorker) SetEvent(hWakeWorker);
    if (hGlobalFrameEvent) SetEvent(hGlobalFrameEvent);
    LeaveCriticalSection(&cs);

    if (th) {
        WaitForSingleObject(th, 2000);
        CloseHandle(th);
    }

    EnterCriticalSection(&cs);
    for (int i = 0; i < kMaxTokens; i++) {
        if (tokenQueue[i]) {
            tokenQueue[i]->Release();
            tokenQueue[i] = nullptr;
        }
    }
    tokenHead = 0;
    tokenTail = 0;
    tokenCount = 0;
    LeaveCriticalSection(&cs);
}

HRESULT FrameCamStream::Start(const PROPVARIANT* pvarStart) {
    EnterCriticalSection(&cs);
    if (shutdown) { LeaveCriticalSection(&cs); return MF_E_SHUTDOWN; }
    if (allocator && !allocatorInitialized && currentMediaType) {
        if (SUCCEEDED(allocator->InitializeSampleAllocator(8, currentMediaType))) {
            allocatorInitialized = true;
        }
    }
    state = kMF_STREAM_STATE_RUNNING;
    reader.EnsureMapped();
    HRESULT hr = eventQueue->QueueEventParamVar(MEStreamStarted, GUID_NULL, S_OK, pvarStart);
    if (!hWorkerThread) {
        stopWorker = false;
        AddRef();
        hWorkerThread = CreateThread(nullptr, 0, &FrameCamStream::WorkerThreadEntry, this, 0, nullptr);
        if (!hWorkerThread) {
            Release();
        }
    }
    LeaveCriticalSection(&cs);
    return hr;
}

HRESULT FrameCamStream::Stop() {
    EnterCriticalSection(&cs);
    if (shutdown) { LeaveCriticalSection(&cs); return MF_E_SHUTDOWN; }
    state = kMF_STREAM_STATE_STOPPED;
    LeaveCriticalSection(&cs);

    StopWorkerAndClearTokens();

    EnterCriticalSection(&cs);
    if (allocator && allocatorInitialized) {
        allocator->UninitializeSampleAllocator();
        allocatorInitialized = false;
    }
    HRESULT hr = shutdown ? S_OK : eventQueue->QueueEventParamVar(MEStreamStopped, GUID_NULL, S_OK, nullptr);
    LeaveCriticalSection(&cs);
    return hr;
}

HRESULT FrameCamStream::Shutdown() {
    EnterCriticalSection(&cs);
    if (!shutdown) {
        shutdown = true;
        state = kMF_STREAM_STATE_STOPPED;
    }
    LeaveCriticalSection(&cs);

    StopWorkerAndClearTokens();

    EnterCriticalSection(&cs);
    if (allocator && allocatorInitialized) {
        allocator->UninitializeSampleAllocator();
        allocatorInitialized = false;
    }
    reader.Close();
    if (eventQueue) eventQueue->Shutdown();
    LeaveCriticalSection(&cs);
    return S_OK;
}

// Completely non-blocking RequestSample: enqueues token and returns S_OK immediately.
HRESULT FrameCamStream::RequestSample(IUnknown* pToken) {
    EnterCriticalSection(&cs);
    if (shutdown) { LeaveCriticalSection(&cs); return MF_E_SHUTDOWN; }
    if (state == kMF_STREAM_STATE_STOPPED) { LeaveCriticalSection(&cs); return MF_E_INVALIDREQUEST; }

    if (tokenCount < kMaxTokens) {
        if (pToken) pToken->AddRef();
        tokenQueue[tokenTail] = pToken;
        tokenTail = (tokenTail + 1) % kMaxTokens;
        tokenCount++;
        if (hWakeWorker) SetEvent(hWakeWorker);
    }
    LeaveCriticalSection(&cs);
    return S_OK;
}

void FrameCamStream::WorkerLoop() {
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);
    timeBeginPeriod(1);

    LONGLONG lastEmitQpc = 0;
    LONGLONG lastSampleTime = 0;
    DWORD frameBytes = width * height * 3 / 2;

    while (!stopWorker) {
        bool hasWork = false;
        EnterCriticalSection(&cs);
        hasWork = !shutdown && state == kMF_STREAM_STATE_RUNNING && tokenCount > 0;
        LeaveCriticalSection(&cs);

        if (!hasWork) {
            WaitForSingleObject(hWakeWorker, 20);
            continue;
        }

        // Wait outside critical section for a fresh frame or keepalive grace period (3x frame period)
        uint32_t curFps = reader.GetLiveFps(fps);
        LONGLONG periodQpc = qpcFreq.QuadPart / (curFps > 0 ? curFps : 30);
        DWORD sampleDuration = 10000000U / (curFps > 0 ? curFps : 30);
        LONGLONG keepaliveQpc = (lastEmitQpc == 0) ? (periodQpc / 2) : (periodQpc * 3);
        LARGE_INTEGER now{};
        while (!stopWorker) {
            QueryPerformanceCounter(&now);
            bool fresh = reader.HasFreshFrame();
            LONGLONG sinceLast = (lastEmitQpc == 0) ? keepaliveQpc : (now.QuadPart - lastEmitQpc);
            if (fresh) break;
            if (sinceLast >= keepaliveQpc) break;
            if (hGlobalFrameEvent) {
                WaitForSingleObject(hGlobalFrameEvent, 1);
            } else {
                Sleep(1);
            }
        }
        if (stopWorker) break;

        IUnknown* pToken = nullptr;
        IMFVideoSampleAllocator* localAlloc = nullptr;
        IMFMediaEventQueue* localQueue = nullptr;

        EnterCriticalSection(&cs);
        if (stopWorker || shutdown || state != kMF_STREAM_STATE_RUNNING || tokenCount == 0) {
            LeaveCriticalSection(&cs);
            continue;
        }
        pToken = tokenQueue[tokenHead];
        tokenQueue[tokenHead] = nullptr;
        tokenHead = (tokenHead + 1) % kMaxTokens;
        tokenCount--;
        if (allocator && allocatorInitialized) {
            localAlloc = allocator;
            localAlloc->AddRef();
        }
        if (eventQueue) {
            localQueue = eventQueue;
            localQueue->AddRef();
        }
        LeaveCriticalSection(&cs);

        IMFSample* pSample = nullptr;
        IMFMediaBuffer* pBuf = nullptr;
        HRESULT hr = E_FAIL;

        if (localAlloc) {
            hr = localAlloc->AllocateSample(&pSample);
            if (SUCCEEDED(hr) && pSample) {
                hr = pSample->GetBufferByIndex(0, &pBuf);
                if (FAILED(hr)) { pSample->Release(); pSample = nullptr; }
            }
        }
        if (!pSample) {
            hr = MFCreateMemoryBuffer(frameBytes, &pBuf);
            if (SUCCEEDED(hr)) {
                hr = MFCreateSample(&pSample);
                if (SUCCEEDED(hr)) {
                    pSample->AddBuffer(pBuf);
                } else {
                    pBuf->Release();
                    pBuf = nullptr;
                }
            }
        }

        if (pSample && pBuf && localQueue) {
            reader.CopyToMediaBuffer(pBuf, width, height, blankBuf);

            curFps = reader.GetLiveFps(fps);
            sampleDuration = 10000000U / (curFps > 0 ? curFps : 30);

            LONGLONG ts = MFGetSystemTime();
            if (ts <= lastSampleTime) ts = lastSampleTime + 10000;
            lastSampleTime = ts;
            pSample->SetSampleTime(ts);
            pSample->SetSampleDuration(sampleDuration);
            if (pToken) {
                pSample->SetUnknown(MFSampleExtension_Token, pToken);
            }

            QueryPerformanceCounter(&now);
            lastEmitQpc = now.QuadPart;

            localQueue->QueueEventParamUnk(MEMediaSample, GUID_NULL, S_OK, pSample);
        }

        if (pToken) pToken->Release();
        if (pBuf) pBuf->Release();
        if (pSample) pSample->Release();
        if (localAlloc) localAlloc->Release();
        if (localQueue) localQueue->Release();
    }

    timeEndPeriod(1);
    Release();
}

// ============================================================================
// FrameCamActivator: IMFActivate (wraps inner IMFAttributes)
// ============================================================================
class FrameCamActivator : public IMFActivate {
    std::atomic<long> refs{1};
    IMFAttributes* attrs = nullptr;
    FrameCamSource* activeSource = nullptr;

public:
    FrameCamActivator() {
        g_dllRefs++;
        if (SUCCEEDED(MFCreateAttributes(&attrs, 6)) && attrs) {
            attrs->SetUINT32(kMF_VIRTUALCAMERA_PROVIDE_ASSOCIATED_CAMERA_SOURCES, 1);
            attrs->SetGUID(kMFT_TRANSFORM_CLSID_Attribute, CLSID_FrameCamMFSource);
        }
    }
    ~FrameCamActivator() {
        if (activeSource) { activeSource->Release(); activeSource = nullptr; }
        if (attrs) { attrs->Release(); attrs = nullptr; }
        g_dllRefs--;
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IMFAttributes || riid == IID_IMFActivate) {
            *ppv = static_cast<IMFActivate*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override {
        long r = --refs;
        if (r == 0) delete this;
        return r;
    }

    // IMFActivate
    HRESULT STDMETHODCALLTYPE ActivateObject(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (!activeSource) {
            auto* src = new (std::nothrow) FrameCamSource();
            if (!src) return E_OUTOFMEMORY;
            HRESULT hr = src->Initialize(attrs);
            if (FAILED(hr)) { src->Release(); return hr; }
            activeSource = src;
        }
        return activeSource->QueryInterface(riid, ppv);
    }
    HRESULT STDMETHODCALLTYPE ShutdownObject() override {
        if (activeSource) {
            activeSource->Shutdown();
            activeSource->Release();
            activeSource = nullptr;
        }
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE DetachObject() override {
        if (activeSource) {
            activeSource->Release();
            activeSource = nullptr;
        }
        return S_OK;
    }

    // IMFAttributes forwarding
    HRESULT STDMETHODCALLTYPE GetItem(REFGUID k, PROPVARIANT* v) override { return attrs->GetItem(k, v); }
    HRESULT STDMETHODCALLTYPE GetItemType(REFGUID k, MF_ATTRIBUTE_TYPE* t) override { return attrs->GetItemType(k, t); }
    HRESULT STDMETHODCALLTYPE CompareItem(REFGUID k, REFPROPVARIANT v, WINBOOL* r) override { return attrs->CompareItem(k, v, r); }
    HRESULT STDMETHODCALLTYPE Compare(IMFAttributes* o, MF_ATTRIBUTES_MATCH_TYPE t, WINBOOL* r) override { return attrs->Compare(o, t, r); }
    HRESULT STDMETHODCALLTYPE GetUINT32(REFGUID k, UINT32* v) override { return attrs->GetUINT32(k, v); }
    HRESULT STDMETHODCALLTYPE GetUINT64(REFGUID k, UINT64* v) override { return attrs->GetUINT64(k, v); }
    HRESULT STDMETHODCALLTYPE GetDouble(REFGUID k, double* v) override { return attrs->GetDouble(k, v); }
    HRESULT STDMETHODCALLTYPE GetGUID(REFGUID k, GUID* v) override { return attrs->GetGUID(k, v); }
    HRESULT STDMETHODCALLTYPE GetStringLength(REFGUID k, UINT32* l) override { return attrs->GetStringLength(k, l); }
    HRESULT STDMETHODCALLTYPE GetString(REFGUID k, LPWSTR v, UINT32 s, UINT32* l) override { return attrs->GetString(k, v, s, l); }
    HRESULT STDMETHODCALLTYPE GetAllocatedString(REFGUID k, LPWSTR* v, UINT32* l) override { return attrs->GetAllocatedString(k, v, l); }
    HRESULT STDMETHODCALLTYPE GetBlobSize(REFGUID k, UINT32* s) override { return attrs->GetBlobSize(k, s); }
    HRESULT STDMETHODCALLTYPE GetBlob(REFGUID k, UINT8* b, UINT32 s, UINT32* l) override { return attrs->GetBlob(k, b, s, l); }
    HRESULT STDMETHODCALLTYPE GetAllocatedBlob(REFGUID k, UINT8** b, UINT32* l) override { return attrs->GetAllocatedBlob(k, b, l); }
    HRESULT STDMETHODCALLTYPE GetUnknown(REFGUID k, REFIID r, LPVOID* v) override { return attrs->GetUnknown(k, r, v); }
    HRESULT STDMETHODCALLTYPE SetItem(REFGUID k, REFPROPVARIANT v) override { return attrs->SetItem(k, v); }
    HRESULT STDMETHODCALLTYPE DeleteItem(REFGUID k) override { return attrs->DeleteItem(k); }
    HRESULT STDMETHODCALLTYPE DeleteAllItems() override { return attrs->DeleteAllItems(); }
    HRESULT STDMETHODCALLTYPE SetUINT32(REFGUID k, UINT32 v) override { return attrs->SetUINT32(k, v); }
    HRESULT STDMETHODCALLTYPE SetUINT64(REFGUID k, UINT64 v) override { return attrs->SetUINT64(k, v); }
    HRESULT STDMETHODCALLTYPE SetDouble(REFGUID k, double v) override { return attrs->SetDouble(k, v); }
    HRESULT STDMETHODCALLTYPE SetGUID(REFGUID k, REFGUID v) override { return attrs->SetGUID(k, v); }
    HRESULT STDMETHODCALLTYPE SetString(REFGUID k, LPCWSTR v) override { return attrs->SetString(k, v); }
    HRESULT STDMETHODCALLTYPE SetBlob(REFGUID k, const UINT8* b, UINT32 s) override { return attrs->SetBlob(k, b, s); }
    HRESULT STDMETHODCALLTYPE SetUnknown(REFGUID k, IUnknown* v) override { return attrs->SetUnknown(k, v); }
    HRESULT STDMETHODCALLTYPE LockStore() override { return attrs->LockStore(); }
    HRESULT STDMETHODCALLTYPE UnlockStore() override { return attrs->UnlockStore(); }
    HRESULT STDMETHODCALLTYPE GetCount(UINT32* c) override { return attrs->GetCount(c); }
    HRESULT STDMETHODCALLTYPE GetItemByIndex(UINT32 i, GUID* k, PROPVARIANT* v) override { return attrs->GetItemByIndex(i, k, v); }
    HRESULT STDMETHODCALLTYPE CopyAllItems(IMFAttributes* d) override { return attrs->CopyAllItems(d); }
};

// ============================================================================
// Class Factory & COM DLL Exports
// ============================================================================
class FrameCamClassFactory : public IClassFactory {
    std::atomic<long> refs{1};
public:
    FrameCamClassFactory() { g_dllRefs++; }
    ~FrameCamClassFactory() { g_dllRefs--; }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IClassFactory) {
            *ppv = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override {
        long r = --refs;
        if (r == 0) delete this;
        return r;
    }
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* pOuter, REFIID riid, void** ppv) override {
        if (pOuter) return CLASS_E_NOAGGREGATION;
        auto* act = new (std::nothrow) FrameCamActivator();
        if (!act) return E_OUTOFMEMORY;
        HRESULT hr = act->QueryInterface(riid, ppv);
        act->Release();
        return hr;
    }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL fLock) override {
        if (fLock) g_dllRefs++; else g_dllRefs--;
        return S_OK;
    }
};

BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        g_hModule = hModule;
        DisableThreadLibraryCalls(hModule);
    }
    return TRUE;
}

STDAPI DllCanUnloadNow() {
    return g_dllRefs == 0 ? S_OK : S_FALSE;
}

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, LPVOID* ppv) {
    if (rclsid != CLSID_FrameCamMFSource) return CLASS_E_CLASSNOTAVAILABLE;
    auto* f = new (std::nothrow) FrameCamClassFactory();
    if (!f) return E_OUTOFMEMORY;
    HRESULT hr = f->QueryInterface(riid, ppv);
    f->Release();
    return hr;
}

STDAPI DllRegisterServer() {
    wchar_t path[MAX_PATH]{};
    if (!GetModuleFileNameW(g_hModule, path, MAX_PATH)) return HRESULT_FROM_WIN32(GetLastError());

    wchar_t keyPath[256];
    wsprintfW(keyPath, L"SOFTWARE\\Classes\\CLSID\\%s", CLSID_STR);
    HKEY hKey = nullptr;
    LONG rc = RegCreateKeyExW(HKEY_LOCAL_MACHINE, keyPath, 0, nullptr, 0, KEY_WRITE, nullptr, &hKey, nullptr);
    if (rc != ERROR_SUCCESS) return HRESULT_FROM_WIN32(rc);

    const wchar_t* desc = L"FrameCam Virtual Camera Source";
    RegSetValueExW(hKey, nullptr, 0, REG_SZ, (const BYTE*)desc, (DWORD)((wcslen(desc) + 1) * sizeof(wchar_t)));

    HKEY hInproc = nullptr;
    rc = RegCreateKeyExW(hKey, L"InprocServer32", 0, nullptr, 0, KEY_WRITE, nullptr, &hInproc, nullptr);
    if (rc == ERROR_SUCCESS) {
        RegSetValueExW(hInproc, nullptr, 0, REG_SZ, (const BYTE*)path, (DWORD)((wcslen(path) + 1) * sizeof(wchar_t)));
        const wchar_t* tm = L"Both";
        RegSetValueExW(hInproc, L"ThreadingModel", 0, REG_SZ, (const BYTE*)tm, (DWORD)((wcslen(tm) + 1) * sizeof(wchar_t)));
        RegCloseKey(hInproc);
    }
    RegCloseKey(hKey);
    return HRESULT_FROM_WIN32(rc);
}

STDAPI DllUnregisterServer() {
    wchar_t keyPath[256];
    wsprintfW(keyPath, L"SOFTWARE\\Classes\\CLSID\\%s\\InprocServer32", CLSID_STR);
    RegDeleteKeyW(HKEY_LOCAL_MACHINE, keyPath);
    wsprintfW(keyPath, L"SOFTWARE\\Classes\\CLSID\\%s", CLSID_STR);
    RegDeleteKeyW(HKEY_LOCAL_MACHINE, keyPath);
    return S_OK;
}

// ============================================================================
// Helper exports for FrameCam.exe to start/stop Windows 11 MF Virtual Camera
// ============================================================================
struct DECLSPEC_NOVTABLE IFrameCamVirtualCamera : public IMFAttributes {
    virtual HRESULT STDMETHODCALLTYPE AddDeviceSourceInfo(LPCWSTR) = 0;
    virtual HRESULT STDMETHODCALLTYPE AddProperty(const void*, ULONG, const BYTE*, ULONG) = 0;
    virtual HRESULT STDMETHODCALLTYPE AddRegistryEntry(LPCWSTR, LPCWSTR, DWORD, const BYTE*, ULONG) = 0;
    virtual HRESULT STDMETHODCALLTYPE Start(IMFAsyncCallback*) = 0;
    virtual HRESULT STDMETHODCALLTYPE Stop() = 0;
    virtual HRESULT STDMETHODCALLTYPE Remove() = 0;
    virtual HRESULT STDMETHODCALLTYPE GetMediaSource(IMFMediaSource**) = 0;
    virtual HRESULT STDMETHODCALLTYPE SendCameraProperty(REFGUID, ULONG, ULONG, void*, ULONG, void*, ULONG, ULONG*) = 0;
    virtual HRESULT STDMETHODCALLTYPE CreateSyncEvent(REFGUID, ULONG, ULONG, HANDLE, void**) = 0;
    virtual HRESULT STDMETHODCALLTYPE CreateSyncSemaphore(REFGUID, ULONG, ULONG, HANDLE, void**) = 0;
    virtual HRESULT STDMETHODCALLTYPE Shutdown() = 0;
};

typedef HRESULT (WINAPI *PFN_MFCreateVirtualCamera)(
    int type, int lifetime, int access,
    LPCWSTR friendlyName, LPCWSTR sourceId,
    const GUID* categories, ULONG categoryCount,
    IFrameCamVirtualCamera** virtualCamera);

extern "C" HRESULT WINAPI FrameCamMF_StartCamera(LPCWSTR friendlyName, void** ppHandle) {
    if (!ppHandle) return E_POINTER;
    *ppHandle = nullptr;

    HMODULE hMod = LoadLibraryW(L"mfsensorgroup.dll");
    if (!hMod) return HRESULT_FROM_WIN32(GetLastError());

    auto pfn = reinterpret_cast<PFN_MFCreateVirtualCamera>(GetProcAddress(hMod, "MFCreateVirtualCamera"));
    if (!pfn) return HRESULT_FROM_WIN32(GetLastError());

    IFrameCamVirtualCamera* vcam = nullptr;
    HRESULT hr = pfn(0, 0, 0, friendlyName ? friendlyName : L"FrameCam", CLSID_STR, nullptr, 0, &vcam);
    if (FAILED(hr)) return hr;

    hr = vcam->Start(nullptr);
    if (FAILED(hr)) {
        vcam->Remove();
        vcam->Shutdown();
        vcam->Release();
        return hr;
    }

    *ppHandle = vcam;
    return S_OK;
}

extern "C" HRESULT WINAPI FrameCamMF_StopCamera(void* handle) {
    if (!handle) return S_OK;
    auto* vcam = reinterpret_cast<IFrameCamVirtualCamera*>(handle);
    vcam->Remove();
    vcam->Release();
    return S_OK;
}
