#include <windows.h>
#include <audioenginebaseapo.h>
#include <audioengineextensionapo.h>
#include <mmdeviceapi.h>
#include <mmreg.h>
#include <ksmedia.h>
#include <sddl.h>
#include <wrl/client.h>
#include <algorithm>
#include <cstring>
#include <new>
#include <string>
#include "Mixer.h"

namespace
{
    using Microsoft::WRL::ComPtr;
    constexpr GUID apoId = {0x5d171204, 0xd7b1, 0x4c6d, {0x99, 0x80, 0x31, 0xc8, 0xbc, 0xd9, 0x64, 0x97}};
    constexpr GUID floatFormat = {3, 0, 0x10, {0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71}};
    std::atomic<long> objects = 0;
    HMODULE module = nullptr;

    APO_REG_PROPERTIES Registration() noexcept
    {
        APO_REG_PROPERTIES result{};
        result.clsid = apoId;
        result.Flags = static_cast<APO_FLAG>(APO_FLAG_DEFAULT | APO_FLAG_INPLACE);
        wcscpy_s(result.szFriendlyName, L"VMIC Capture Mixer");
        wcscpy_s(result.szCopyrightInfo, L"VMIC");
        result.u32MajorVersion = 1;
        result.u32MinInputConnections = result.u32MaxInputConnections = 1;
        result.u32MinOutputConnections = result.u32MaxOutputConnections = 1;
        result.u32MaxInstances = UINT32_MAX;
        result.u32NumAPOInterfaces = 1;
        result.iidAPOInterfaceList[0] = __uuidof(IAudioProcessingObject);
        return result;
    }

    HRESULT Format(IAudioMediaType* type, UNCOMPRESSEDAUDIOFORMAT& format) noexcept
    {
        if (!type || FAILED(type->GetUncompressedAudioFormat(&format)) ||
            format.dwSamplesPerFrame == 0 || format.dwSamplesPerFrame > 64 ||
            format.fFramesPerSecond < 8000 || format.fFramesPerSecond > 384000)
            return APOERR_FORMAT_NOT_SUPPORTED;
        return S_OK;
    }

    bool Float(const UNCOMPRESSEDAUDIOFORMAT& format) noexcept
    {
        return format.guidFormatType == floatFormat &&
               format.dwBytesPerSampleContainer == sizeof(float) && format.dwValidBitsPerSample == 32;
    }

    bool SameStream(const UNCOMPRESSEDAUDIOFORMAT& a, const UNCOMPRESSEDAUDIOFORMAT& b) noexcept
    {
        return a.dwSamplesPerFrame == b.dwSamplesPerFrame &&
               a.fFramesPerSecond == b.fFramesPerSecond &&
               a.dwChannelMask == b.dwChannelMask;
    }

    HRESULT Negotiate(IAudioMediaType* opposite, IAudioMediaType* requested,
                      IAudioMediaType** supported) noexcept
    {
        if (!supported) return E_POINTER;
        *supported = nullptr;
        UNCOMPRESSEDAUDIOFORMAT format{};
        if (FAILED(Format(requested, format)))
            return APOERR_FORMAT_NOT_SUPPORTED;

        UNCOMPRESSEDAUDIOFORMAT other{};
        if (opposite && FAILED(Format(opposite, other)))
            return APOERR_FORMAT_NOT_SUPPORTED;
        if (Float(format) && (!opposite || SameStream(format, other)))
        {
            requested->AddRef();
            *supported = requested;
            return S_OK;
        }

        if (opposite) format = other;
        format.guidFormatType = floatFormat;
        format.dwBytesPerSampleContainer = sizeof(float);
        format.dwValidBitsPerSample = 32;
        const HRESULT hr = CreateAudioMediaTypeFromUncompressedAudioFormat(&format, supported);
        return SUCCEEDED(hr) ? S_FALSE : hr;
    }

    class Mapping
    {
    public:
        ~Mapping() { Close(); }
        void Open(const wchar_t* name) noexcept
        {
            PSECURITY_DESCRIPTOR descriptor = nullptr;
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                L"D:P(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;OW)(A;;GRGW;;;IU)",
                SDDL_REVISION_1, &descriptor, nullptr))
                return;

            SECURITY_ATTRIBUTES attributes{sizeof(attributes), descriptor, FALSE};
            handle = CreateFileMappingW(INVALID_HANDLE_VALUE, &attributes, PAGE_READWRITE,
                                        0, sizeof(vmic::SharedAudio), name);
            const bool created = GetLastError() != ERROR_ALREADY_EXISTS;
            LocalFree(descriptor);
            if (!handle) return;
            audio = static_cast<vmic::SharedAudio*>(
                MapViewOfFile(handle, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, sizeof(vmic::SharedAudio)));
            if (!audio || !VirtualLock(audio, sizeof(*audio)))
            {
                Close();
                return;
            }
            if (created)
            {
                audio->gainPercent = 70;
                std::atomic_ref(audio->magic).store(vmic::signature, std::memory_order_release);
            }
            else if (vmic::load(audio->magic) != vmic::signature)
                Close();
        }
        void Close() noexcept
        {
            if (audio)
            {
                VirtualUnlock(audio, sizeof(*audio));
                UnmapViewOfFile(audio);
                audio = nullptr;
            }
            if (handle)
            {
                CloseHandle(handle);
                handle = nullptr;
            }
        }
        vmic::SharedAudio* audio = nullptr;
    private:
        HANDLE handle = nullptr;
    };

    class CaptureApo final : public IAudioProcessingObject,
                             public IAudioProcessingObjectRT,
                             public IAudioProcessingObjectConfiguration,
                             public IAudioSystemEffects
    {
        class InnerUnknown final : public IUnknown
        {
        public:
            explicit InnerUnknown(CaptureApo& owner) noexcept : owner_(owner) {}
            HRESULT QueryInterface(REFIID iid, void** instance) noexcept override
            {
                return owner_.QueryInnerInterface(iid, instance);
            }
            ULONG AddRef() noexcept override { return ++owner_.refs_; }
            ULONG Release() noexcept override
            {
                const auto refs = --owner_.refs_;
                if (refs == 0) delete &owner_;
                return refs;
            }
        private:
            CaptureApo& owner_;
        };

    public:
        explicit CaptureApo(IUnknown* outer) noexcept
            : controlling_(outer ? outer : &inner_) { ++objects; }
        ~CaptureApo() { --objects; }

        IUnknown* GetInnerUnknown() noexcept { return &inner_; }
        HRESULT QueryInterface(REFIID iid, void** instance) noexcept override
        {
            return controlling_->QueryInterface(iid, instance);
        }
        ULONG AddRef() noexcept override { return controlling_->AddRef(); }
        ULONG Release() noexcept override { return controlling_->Release(); }

    private:
        HRESULT QueryInnerInterface(REFIID iid, void** instance) noexcept
        {
            if (!instance) return E_POINTER;
            *instance = nullptr;
            if (iid == __uuidof(IUnknown))
            {
                *instance = static_cast<IUnknown*>(&inner_);
                inner_.AddRef();
                return S_OK;
            }
            if (iid == __uuidof(IAudioProcessingObject))
                *instance = static_cast<IAudioProcessingObject*>(this);
            else if (iid == __uuidof(IAudioProcessingObjectRT))
                *instance = static_cast<IAudioProcessingObjectRT*>(this);
            else if (iid == __uuidof(IAudioProcessingObjectConfiguration))
                *instance = static_cast<IAudioProcessingObjectConfiguration*>(this);
            else if (iid == __uuidof(IAudioSystemEffects))
                *instance = static_cast<IAudioSystemEffects*>(this);
            else
                return E_NOINTERFACE;
            AddRef();
            return S_OK;
        }

    public:
        HRESULT Reset() noexcept override
        {
            if (locked_) return APOERR_APO_LOCKED;
            mixer_.Reset();
            return S_OK;
        }
        HRESULT GetLatency(HNSTIME* time) noexcept override
        {
            if (!time) return E_POINTER;
            *time = 0;
            return S_OK;
        }
        HRESULT GetRegistrationProperties(APO_REG_PROPERTIES** properties) noexcept override
        {
            if (!properties) return E_POINTER;
            *properties = static_cast<APO_REG_PROPERTIES*>(CoTaskMemAlloc(sizeof(APO_REG_PROPERTIES)));
            if (!*properties) return E_OUTOFMEMORY;
            **properties = Registration();
            return S_OK;
        }

        HRESULT Initialize(UINT32 size, BYTE* data) noexcept override
        {
            if (initialized_) return APOERR_ALREADY_INITIALIZED;
            if (!data || size < sizeof(APOInitBaseStruct)) return E_INVALIDARG;
            const auto& base = *reinterpret_cast<APOInitBaseStruct*>(data);
            if (base.cbSize != size) return E_INVALIDARG;
            if (base.clsid != apoId && base.clsid != GUID_NULL) return APOERR_INVALID_APO_CLSID;

            IMMDeviceCollection* devices = nullptr;
            if (size == sizeof(APOInitSystemEffects3))
                devices = reinterpret_cast<APOInitSystemEffects3*>(data)->pDeviceCollection;
            else if (size == sizeof(APOInitSystemEffects2))
                devices = reinterpret_cast<APOInitSystemEffects2*>(data)->pDeviceCollection;
            else if (size == sizeof(APOInitSystemEffects))
                devices = reinterpret_cast<APOInitSystemEffects*>(data)->pDeviceCollection;

            UINT count = 0;
            ComPtr<IMMDevice> endpoint;
            LPWSTR endpointId = nullptr;
            if (devices && SUCCEEDED(devices->GetCount(&count)) && count &&
                SUCCEEDED(devices->Item(count - 1, &endpoint)) && SUCCEEDED(endpoint->GetId(&endpointId)))
            {
                constexpr wchar_t capturePrefix[] = L"{0.0.1.00000000}.";
                GUID endpointGuid{};
                if (wcsncmp(endpointId, capturePrefix, _countof(capturePrefix) - 1) == 0 &&
                    SUCCEEDED(CLSIDFromString(endpointId + _countof(capturePrefix) - 1, &endpointGuid)))
                {
                    wchar_t suffix[39]{};
                    StringFromGUID2(endpointGuid, suffix, _countof(suffix));
                    wcscpy_s(mappingName_, vmic::mappingPrefix);
                    wcscat_s(mappingName_, suffix);
                }
                CoTaskMemFree(endpointId);
            }
            initialized_ = true;
            return S_OK;
        }

        HRESULT IsInputFormatSupported(IAudioMediaType* opposite, IAudioMediaType* requested,
                                       IAudioMediaType** supported) noexcept override
        {
            return Negotiate(opposite, requested, supported);
        }
        HRESULT IsOutputFormatSupported(IAudioMediaType* opposite, IAudioMediaType* requested,
                                        IAudioMediaType** supported) noexcept override
        {
            return Negotiate(opposite, requested, supported);
        }
        HRESULT GetInputChannelCount(UINT32* channels) noexcept override
        {
            if (!channels) return E_POINTER;
            if (!locked_) return APOERR_NOT_INITIALIZED;
            *channels = channels_;
            return S_OK;
        }

        HRESULT LockForProcess(UINT32 inputCount, APO_CONNECTION_DESCRIPTOR** input,
                               UINT32 outputCount, APO_CONNECTION_DESCRIPTOR** output) noexcept override
        {
            if (!initialized_) return APOERR_NOT_INITIALIZED;
            if (locked_) return APOERR_APO_LOCKED;
            if (inputCount != 1 || outputCount != 1) return APOERR_NUM_CONNECTIONS_INVALID;
            if (!input || !output || !*input || !*output) return E_POINTER;
            UNCOMPRESSEDAUDIOFORMAT in{}, out{};
            if (FAILED(Format((*input)->pFormat, in)) || FAILED(Format((*output)->pFormat, out)) ||
                !Float(in) || !Float(out) || !SameStream(in, out))
                return APOERR_INVALID_CONNECTION_FORMAT;
            if ((*output)->u32MaxFrameCount < (*input)->u32MaxFrameCount)
                return APOERR_INVALID_OUTPUT_MAXFRAMECOUNT;

            channels_ = in.dwSamplesPerFrame;
            maximumFrames_ = (*input)->u32MaxFrameCount;
            mixer_.Reset();
            mixer_.SetRate(in.fFramesPerSecond);
            if (mappingName_[0]) mapping_.Open(mappingName_);
            locked_ = true;
            return S_OK;
        }
        HRESULT UnlockForProcess() noexcept override
        {
            if (!locked_) return APOERR_ALREADY_UNLOCKED;
            locked_ = false;
            mapping_.Close();
            return S_OK;
        }

        UINT32 CalcInputFrames(UINT32 frames) noexcept override { return frames; }
        UINT32 CalcOutputFrames(UINT32 frames) noexcept override { return frames; }

        void APOProcess(UINT32, APO_CONNECTION_PROPERTY** input,
                        UINT32, APO_CONNECTION_PROPERTY** output) noexcept override
        {
            auto& from = **input;
            auto& to = **output;
            const auto frames = std::min(from.u32ValidFrameCount, maximumFrames_);
            to.u32ValidFrameCount = frames;
            to.u32BufferFlags = from.u32BufferFlags;
            if (!frames || from.u32BufferFlags == BUFFER_INVALID) return;
            const bool silent = from.u32BufferFlags == BUFFER_SILENT;
            const auto* source = reinterpret_cast<const float*>(from.pBuffer);
            auto* dest = reinterpret_cast<float*>(to.pBuffer);
            if (mapping_.audio && mixer_.Process(*mapping_.audio, source, dest, frames, channels_, silent))
            {
                to.u32BufferFlags = BUFFER_VALID;
                return;
            }
            if (!silent && source != dest)
                std::memcpy(dest, source, sizeof(float) * frames * channels_);
        }

    private:
        std::atomic<ULONG> refs_{1};
        InnerUnknown inner_{*this};
        IUnknown* controlling_;
        wchar_t mappingName_[96]{};
        Mapping mapping_;
        vmic::Mixer mixer_;
        UINT32 channels_ = 0;
        UINT32 maximumFrames_ = 0;
        bool locked_ = false;
        bool initialized_ = false;
    };

    class Factory final : public IClassFactory
    {
    public:
        Factory() noexcept { ++objects; }
        ~Factory() { --objects; }
        HRESULT QueryInterface(REFIID iid, void** instance) noexcept override
        {
            if (!instance) return E_POINTER;
            *instance = nullptr;
            if (iid != __uuidof(IUnknown) && iid != __uuidof(IClassFactory)) return E_NOINTERFACE;
            *instance = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        ULONG AddRef() noexcept override { return ++refs_; }
        ULONG Release() noexcept override
        {
            const auto refs = --refs_;
            if (refs == 0) delete this;
            return refs;
        }
        HRESULT CreateInstance(IUnknown* outer, REFIID iid, void** instance) noexcept override
        {
            if (!instance) return E_POINTER;
            *instance = nullptr;
            if (outer && iid != __uuidof(IUnknown)) return E_NOINTERFACE;
            auto* object = new (std::nothrow) CaptureApo(outer);
            if (!object) return E_OUTOFMEMORY;
            auto* inner = object->GetInnerUnknown();
            const auto hr = inner->QueryInterface(iid, instance);
            inner->Release();
            return hr;
        }
        HRESULT LockServer(BOOL lock) noexcept override
        {
            if (lock) ++objects;
            else --objects;
            return S_OK;
        }
    private:
        std::atomic<ULONG> refs_{1};
    };

    constexpr wchar_t clsidKey[] = L"SOFTWARE\\Classes\\CLSID\\{5D171204-D7B1-4C6D-9980-31C8BCD96497}";
    constexpr wchar_t serverKey[] = L"SOFTWARE\\Classes\\CLSID\\{5D171204-D7B1-4C6D-9980-31C8BCD96497}\\InprocServer32";
}

BOOL WINAPI DllMain(HMODULE handle, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) module = handle;
    return TRUE;
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID iid, void** instance)
{
    if (!instance) return E_POINTER;
    *instance = nullptr;
    if (clsid != apoId) return CLASS_E_CLASSNOTAVAILABLE;
    auto* factory = new (std::nothrow) Factory();
    if (!factory) return E_OUTOFMEMORY;
    const auto hr = factory->QueryInterface(iid, instance);
    factory->Release();
    return hr;
}

STDAPI DllCanUnloadNow() { return objects == 0 ? S_OK : S_FALSE; }

STDAPI DllRegisterServer()
{
    wchar_t path[MAX_PATH]{};
    const DWORD length = GetModuleFileNameW(module, path, _countof(path));
    if (!length || length >= _countof(path)) return E_FAIL;

    HKEY key = nullptr;
    auto result = RegCreateKeyExW(HKEY_LOCAL_MACHINE, serverKey, 0, nullptr, 0,
                                  KEY_SET_VALUE | KEY_WOW64_64KEY, nullptr, &key, nullptr);
    if (result != ERROR_SUCCESS) return HRESULT_FROM_WIN32(result);
    result = RegSetValueExW(key, nullptr, 0, REG_SZ, reinterpret_cast<const BYTE*>(path),
                            (length + 1) * sizeof(wchar_t));
    constexpr wchar_t threading[] = L"Both";
    if (result == ERROR_SUCCESS)
        result = RegSetValueExW(key, L"ThreadingModel", 0, REG_SZ,
                               reinterpret_cast<const BYTE*>(threading), sizeof(threading));
    RegCloseKey(key);
    if (result != ERROR_SUCCESS) return HRESULT_FROM_WIN32(result);

    const auto properties = Registration();
    return RegisterAPO(&properties);
}

STDAPI DllUnregisterServer()
{
    const auto hr = UnregisterAPO(apoId);
    const auto result = RegDeleteTreeW(HKEY_LOCAL_MACHINE, clsidKey);
    if (result != ERROR_SUCCESS && result != ERROR_FILE_NOT_FOUND) return HRESULT_FROM_WIN32(result);
    return hr;
}
