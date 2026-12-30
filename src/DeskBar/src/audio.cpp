#include "pch.h"
#include "app.h"
#include <initguid.h>
#include <mmdeviceapi.h>
#include <endpointvolume.h>
#include <audiopolicy.h>
#include <functiondiscoverykeys_devpkey.h>
#include <roapi.h>
#include <winstring.h>
#include <condition_variable>

// Undocumented IPolicyConfig (same one Windows' own sound settings use) to change the default output.
MIDL_INTERFACE("f8679f50-850a-41cf-9c72-430f290290c8") IPolicyConfigX : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE GetMixFormat(PCWSTR, WAVEFORMATEX**) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetDeviceFormat(PCWSTR, INT, WAVEFORMATEX**) = 0;
    virtual HRESULT STDMETHODCALLTYPE ResetDeviceFormat(PCWSTR) = 0;
    virtual HRESULT STDMETHODCALLTYPE SetDeviceFormat(PCWSTR, WAVEFORMATEX*, WAVEFORMATEX*) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetProcessingPeriod(PCWSTR, INT, PINT64, PINT64) = 0;
    virtual HRESULT STDMETHODCALLTYPE SetProcessingPeriod(PCWSTR, PINT64) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetShareMode(PCWSTR, void*) = 0;
    virtual HRESULT STDMETHODCALLTYPE SetShareMode(PCWSTR, void*) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetPropertyValue(PCWSTR, const PROPERTYKEY&, PROPVARIANT*) = 0;
    virtual HRESULT STDMETHODCALLTYPE SetPropertyValue(PCWSTR, const PROPERTYKEY&, PROPVARIANT*) = 0;
    virtual HRESULT STDMETHODCALLTYPE SetDefaultEndpoint(PCWSTR, ERole) = 0;
    virtual HRESULT STDMETHODCALLTYPE SetEndpointVisibility(PCWSTR, INT) = 0;
};
static const CLSID CLSID_PolicyConfigX = {0x870af99c, 0x171d, 0x4f9e, {0xaf, 0x0d, 0xe6, 0x3d, 0xf4, 0x0c, 0x2b, 0xc9}};

namespace {
std::mutex g_mu; VolState g_vol; std::deque<std::function<void()>> g_q; std::condition_variable g_cv; std::mutex g_qmu;
ComPtr<IMMDeviceEnumerator> g_en; ComPtr<IAudioEndpointVolume> g_ev; ws g_defId; std::function<void()> g_onDefault;
MicState g_mic; ComPtr<IAudioEndpointVolume> g_micEv; ws g_micId;

ws IdOf(IMMDevice* d) { LPWSTR p = nullptr; ws r; if (SUCCEEDED(d->GetId(&p)) && p) r = p; CoTaskMemFree(p); return r; }
ws NameOf(IMMDevice* d) {
    ComPtr<IPropertyStore> ps; ws r; if (FAILED(d->OpenPropertyStore(STGM_READ, &ps))) return r;
    PROPVARIANT v; PropVariantInit(&v); if (SUCCEEDED(ps->GetValue(PKEY_Device_FriendlyName, &v)) && v.vt == VT_LPWSTR) r = v.pwszVal; PropVariantClear(&v); return r;
}
ComPtr<IAudioEndpointVolume> EvOf(IMMDevice* d) { ComPtr<IAudioEndpointVolume> e; d->Activate(__uuidof(IAudioEndpointVolume), CLSCTX_ALL, nullptr, (void**)&e); return e; }

// Windows tells us when the volume moves or a device comes, goes or becomes the main one. The loop used to ask every 0.4 s, for ever: late by up to that much
// after a volume key, and a wake-up 150 times a minute for nothing. The callbacks run on Windows' own threads and must return at once, so they only wake the loop.
std::atomic<int> g_devGen{0};
struct Notes : IMMNotificationClient, IAudioEndpointVolumeCallback {
    ULONG STDMETHODCALLTYPE AddRef() override { return 2; } ULONG STDMETHODCALLTYPE Release() override { return 1; }   // lives as long as the program
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID r, void** p) override {
        if (!p) return E_POINTER;
        if (r == __uuidof(IUnknown) || r == __uuidof(IMMNotificationClient)) { *p = (IMMNotificationClient*)this; return S_OK; }
        if (r == __uuidof(IAudioEndpointVolumeCallback)) { *p = (IAudioEndpointVolumeCallback*)this; return S_OK; }
        *p = nullptr; return E_NOINTERFACE;
    }
    void Wake(bool devices) { if (devices) g_devGen++; AudioPost([] {}); }
    HRESULT STDMETHODCALLTYPE OnDeviceStateChanged(LPCWSTR, DWORD) override { Wake(true); return S_OK; }
    HRESULT STDMETHODCALLTYPE OnDeviceAdded(LPCWSTR) override { Wake(true); return S_OK; }
    HRESULT STDMETHODCALLTYPE OnDeviceRemoved(LPCWSTR) override { Wake(true); return S_OK; }
    HRESULT STDMETHODCALLTYPE OnDefaultDeviceChanged(EDataFlow, ERole, LPCWSTR) override { Wake(true); return S_OK; }
    HRESULT STDMETHODCALLTYPE OnPropertyValueChanged(LPCWSTR, const PROPERTYKEY) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE OnNotify(PAUDIO_VOLUME_NOTIFICATION_DATA) override { Wake(false); return S_OK; }
} g_notes;

ComPtr<IMMDevice> DefaultMic(ERole role) { ComPtr<IMMDevice> d; if (g_en) g_en->GetDefaultAudioEndpoint(eCapture, role, &d); return d; }
// The main microphone and whether it is muted (changed here, in Windows' settings, by a headset's own button or by unplugging).
// Only its volume control is opened, never a stream, so Windows shows no "microphone in use" mark.
void PollMic() {
    MicState s; auto dev = DefaultMic(eConsole); ws id = dev ? IdOf(dev.Get()) : ws();
    if (id != g_micId || (dev && !g_micEv)) {
        if (g_micEv) g_micEv->UnregisterControlChangeNotify(&g_notes); g_micEv.Reset(); g_micId = id;
        if (dev) { g_micEv = EvOf(dev.Get()); if (g_micEv) g_micEv->RegisterControlChangeNotify(&g_notes); }
    }
    BOOL m = FALSE; bool got = g_micEv && SUCCEEDED(g_micEv->GetMute(&m));
    if (!got && g_micEv && dev) {   // Windows' sound system restarted: as for the output below, the old object stays dead, so make a new one
        g_micEv->UnregisterControlChangeNotify(&g_notes); g_micEv = EvOf(dev.Get()); if (g_micEv) g_micEv->RegisterControlChangeNotify(&g_notes);
        got = g_micEv && SUCCEEDED(g_micEv->GetMute(&m));
    }
    if (got) { s.ok = true; s.id = id; s.muted = m != 0; }
    if (s.muted) if (auto call = DefaultMic(eCommunications)) if (IdOf(call.Get()) != id) { BOOL cm = FALSE; if (auto ev = EvOf(call.Get())) if (SUCCEEDED(ev->GetMute(&cm)) && !cm) s.muted = false; }   // "muted" only when calls can't hear either
    std::lock_guard<std::mutex> l(g_mu); g_mic = s;
}
void Poll() {
    PollMic();
    ComPtr<IMMDevice> dev; VolState s;
    if (!g_en || FAILED(g_en->GetDefaultAudioEndpoint(eRender, eConsole, &dev))) { if (g_ev) g_ev->UnregisterControlChangeNotify(&g_notes); g_ev.Reset(); g_defId.clear(); s.ok = false; s.muted = true; s.device = L"No output device"; }
    else {
        ws id = IdOf(dev.Get());
        if (id != g_defId || !g_ev) { bool first = g_defId.empty(); g_defId = id; if (g_ev) g_ev->UnregisterControlChangeNotify(&g_notes); g_ev = EvOf(dev.Get()); if (g_ev) g_ev->RegisterControlChangeNotify(&g_notes); s.device = NameOf(dev.Get()); if (!first && g_onDefault) g_onDefault(); }
        else { std::lock_guard<std::mutex> l(g_mu); s.device = g_vol.device; }
        float f = 0; BOOL m = FALSE;
        auto read = [&] { return g_ev && SUCCEEDED(g_ev->GetMasterVolumeLevelScalar(&f)) && SUCCEEDED(g_ev->GetMute(&m)); };
        bool got = read();
        if (!got && g_ev) {   // Windows' sound system restarted: the old object stays dead although the device is the same, so make a new one
            g_ev->UnregisterControlChangeNotify(&g_notes); g_ev = EvOf(dev.Get()); if (g_ev) g_ev->RegisterControlChangeNotify(&g_notes);
            got = read(); if (got) { Log(L"audio: volume control remade after it stopped answering"); if (g_onDefault) g_onDefault(); }
        }
        if (got) { s.ok = true; s.vol = f; s.muted = m != 0; }
    }
    bool ch; { std::lock_guard<std::mutex> l(g_mu); ch = s.ok != g_vol.ok || fabsf(s.vol - g_vol.vol) > 0.0005f || s.muted != g_vol.muted || s.device != g_vol.device; g_vol = s; }
    if (ch) SysNotify();
}
void Loop() {
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&g_en));
    bool told = g_en && SUCCEEDED(g_en->RegisterEndpointNotificationCallback(&g_notes));
    Log(L"audio: change notices %s", told ? L"on" : L"not available, asking every 0.4 s instead");
    const int waitMs = told ? 5000 : 400;   // with notices the timed look is only a safety net
    try { Poll(); } catch (...) {}   // the first look, before anything is asked: the Sound page marks the main output from it, and the bar shows the volume
    for (;;) {
        std::function<void()> job;
        { std::unique_lock<std::mutex> l(g_qmu); g_cv.wait_for(l, std::chrono::milliseconds(waitMs), [] { return !g_q.empty(); }); if (!g_q.empty()) { job = std::move(g_q.front()); g_q.pop_front(); } }
        try { if (job) job(); Poll(); } catch (...) { Log(L"audio loop exception"); }
    }
}
template <class T> void Ask(std::function<T()> f, std::function<void(T)> cb) {
    AudioPost([f, cb] { T r = f(); UiPost([cb, r] { cb(r); }); });
}
// Walk every audio session on every active output.
void ForEachSession(const std::function<void(IAudioSessionControl2*, ISimpleAudioVolume*, DWORD)>& visit) {
    ComPtr<IMMDeviceCollection> coll; if (!g_en || FAILED(g_en->EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, &coll))) return;
    UINT n = 0; coll->GetCount(&n);
    for (UINT i = 0; i < n; i++) {
        ComPtr<IMMDevice> d; if (FAILED(coll->Item(i, &d))) continue;
        ComPtr<IAudioSessionManager2> mgr; if (FAILED(d->Activate(__uuidof(IAudioSessionManager2), CLSCTX_ALL, nullptr, (void**)&mgr))) continue;
        ComPtr<IAudioSessionEnumerator> se; if (FAILED(mgr->GetSessionEnumerator(&se))) continue;
        int ns = 0; se->GetCount(&ns);
        for (int k = 0; k < ns; k++) {
            ComPtr<IAudioSessionControl> c; if (FAILED(se->GetSession(k, &c))) continue;
            AudioSessionState st; c->GetState(&st); if (st == AudioSessionStateExpired) continue;
            ComPtr<IAudioSessionControl2> c2; if (FAILED(c.As(&c2)) || c2->IsSystemSoundsSession() == S_OK) continue;
            DWORD pid = 0; c2->GetProcessId(&pid); if (pid == GetCurrentProcessId()) continue;
            ComPtr<ISimpleAudioVolume> sv; if (FAILED(c.As(&sv))) continue;
            visit(c2.Get(), sv.Get(), pid);
        }
    }
}
}

void AudioPost(std::function<void()> job) { { std::lock_guard<std::mutex> l(g_qmu); g_q.push_back(std::move(job)); } g_cv.notify_one(); }
void AudioOnDefaultChanged(std::function<void()> f) { g_onDefault = std::move(f); }
void AudioStart() { std::thread(Loop).detach(); }
VolState Volume() { std::lock_guard<std::mutex> l(g_mu); return g_vol; }
MicState Mic() { std::lock_guard<std::mutex> l(g_mu); return g_mic; }
int AudioDeviceGen() { return g_devGen; }

void AudioSetVolume(float v, bool unmute) {
    // A touchpad or a slider drag asks faster than Windows answers (tens of ms a step): only the newest value waits, or the volume trails behind the fingers.
    static std::mutex mu; static float want; static bool wantUnmute, waiting;
    { std::lock_guard<std::mutex> l(mu); want = v; wantUnmute |= unmute; if (waiting) return; waiting = true; }
    AudioPost([] {
        float vv; bool unmute;
        { std::lock_guard<std::mutex> l(mu); vv = std::clamp(want, 0.f, 1.f); unmute = wantUnmute; wantUnmute = waiting = false; }
        if (!g_ev) return;
        g_ev->SetMasterVolumeLevelScalar(vv, nullptr); if (vv > 0 && unmute) g_ev->SetMute(FALSE, nullptr);
        { std::lock_guard<std::mutex> l(g_mu); g_vol.vol = vv; if (vv > 0 && unmute) g_vol.muted = false; } SysNotify();
    });
}
void AudioToggleMute() {
    AudioPost([] { if (!g_ev) return; BOOL m = FALSE; g_ev->GetMute(&m); g_ev->SetMute(!m, nullptr); { std::lock_guard<std::mutex> l(g_mu); g_vol.muted = !m; } SysNotify(); });
}
static void Endpoints(EDataFlow flow, std::function<void(std::vector<AudioDev>)> cb) {
    Ask<std::vector<AudioDev>>([flow] {
        std::vector<AudioDev> v; ComPtr<IMMDeviceCollection> coll; if (!g_en || FAILED(g_en->EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE, &coll))) return v;
        UINT n = 0; coll->GetCount(&n);
        for (UINT i = 0; i < n; i++) {
            ComPtr<IMMDevice> d; if (FAILED(coll->Item(i, &d))) continue;
            AudioDev a; a.id = IdOf(d.Get()); a.name = NameOf(d.Get()); a.def = a.id == (flow == eRender ? g_defId : g_micId);
            if (auto ev = EvOf(d.Get())) { float f; if (SUCCEEDED(ev->GetMasterVolumeLevelScalar(&f))) a.vol = f; }
            v.push_back(a);
        }
        return v;
    }, std::move(cb));
}
void AudioDevices(std::function<void(std::vector<AudioDev>)> cb) { Endpoints(eRender, std::move(cb)); }
void AudioMics(std::function<void(std::vector<AudioDev>)> cb) { Endpoints(eCapture, std::move(cb)); }
void AudioSetMicMute(bool mute) {
    { std::lock_guard<std::mutex> l(g_mu); if (g_mic.ok) g_mic.muted = mute; }   // shown at once; the next look reads back what Windows did
    AudioPost([mute] {
        for (ERole r : {eConsole, eCommunications}) if (auto d = DefaultMic(r)) if (auto ev = EvOf(d.Get())) { HRESULT hr = ev->SetMute(mute, nullptr); Log(L"audio: microphone mute %d (role %d) 0x%08x", (int)mute, (int)r, (unsigned)hr); }
    });
}
void AudioSetDefault(const ws& id, std::function<void()> done) {
    AudioPost([id, done] {
        // Checked, retried and logged: a headset that shows up twice (USB and Bluetooth, like the JBL) sometimes ignored the switch and nothing said so.
        EDataFlow flow = eRender; { ComPtr<IMMDevice> d; ComPtr<IMMEndpoint> e; if (g_en && SUCCEEDED(g_en->GetDevice(id.c_str(), &d)) && SUCCEEDED(d.As(&e))) e->GetDataFlow(&flow); }   // an output or a microphone
        auto now = [flow] { ComPtr<IMMDevice> d; return g_en && SUCCEEDED(g_en->GetDefaultAudioEndpoint(flow, eConsole, &d)) ? IdOf(d.Get()) : ws(); };
        for (int attempt = 0; attempt < 3; attempt++) {
            ComPtr<IPolicyConfigX> cfg; HRESULT hc = CoCreateInstance(CLSID_PolicyConfigX, nullptr, CLSCTX_ALL, IID_PPV_ARGS(&cfg)), hr[3] = {E_FAIL, E_FAIL, E_FAIL};
            if (SUCCEEDED(hc)) for (int r = 0; r < 3; r++) hr[r] = cfg->SetDefaultEndpoint(id.c_str(), (ERole)r);
            Sleep(attempt ? 400 : 150); bool ok = now() == id;
            Log(L"audio: set default %s try %d: create 0x%08x, roles 0x%08x 0x%08x 0x%08x, default is %s", id.c_str(), attempt + 1, (unsigned)hc, (unsigned)hr[0], (unsigned)hr[1], (unsigned)hr[2], ok ? L"the one asked for" : L"STILL ANOTHER DEVICE");
            if (ok) break;
        }
        Poll(); if (done) UiPost(done);
    });
}
void AudioSetDeviceVolume(const ws& id, float v) {
    AudioPost([id, v] {
        if (id == g_defId) { if (g_ev) g_ev->SetMasterVolumeLevelScalar(std::clamp(v, 0.f, 1.f), nullptr); return; }
        ComPtr<IMMDevice> d; if (!g_en || FAILED(g_en->GetDevice(id.c_str(), &d))) return;
        if (auto ev = EvOf(d.Get())) ev->SetMasterVolumeLevelScalar(std::clamp(v, 0.f, 1.f), nullptr);
    });
}

// ---------- per-app volume + routing ----------
static ws AppRouteGet(DWORD pid);
void AudioApps(std::function<void(std::vector<AppAudio>)> cb) {
    Ask<std::vector<AppAudio>>([] {
        std::vector<AppAudio> v; std::set<ws> seen;
        ForEachSession([&](IAudioSessionControl2*, ISimpleAudioVolume* sv, DWORD pid) {
            ws exe = ExePathOfPid(pid); ws key = exe.empty() ? std::to_wstring(pid) : Lower(exe); if (!seen.insert(key).second) return;
            AppAudio a; a.exe = exe; a.pid = pid; float f = 0; BOOL m = FALSE; sv->GetMasterVolume(&f); sv->GetMute(&m); a.vol = f; a.muted = m != 0;
            a.name = StemOf(exe);
            DWORD h; DWORD sz = GetFileVersionInfoSizeW(exe.c_str(), &h);
            if (sz) { std::vector<char> buf(sz); if (GetFileVersionInfoW(exe.c_str(), 0, sz, buf.data())) {
                struct LT { WORD l, c; } *tr = nullptr; UINT n = 0;
                if (VerQueryValueW(buf.data(), L"\\VarFileInfo\\Translation", (void**)&tr, &n) && n >= 4) {
                    wchar_t q[80]; swprintf_s(q, L"\\StringFileInfo\\%04x%04x\\FileDescription", tr->l, tr->c); wchar_t* d = nullptr; UINT dn = 0;
                    if (VerQueryValueW(buf.data(), q, (void**)&d, &dn) && d && *d) a.name = d;
                } } }
            if (a.name.empty()) a.name = L"App";
            a.routed = AppRouteGet(pid); v.push_back(a);
        });
        return v;
    }, std::move(cb));
}
void AudioSetAppVolume(const ws& exe, DWORD pid, float v) {
    AudioPost([=] { ForEachSession([&](IAudioSessionControl2*, ISimpleAudioVolume* sv, DWORD p) { if (p == pid || (!exe.empty() && EqI(ExePathOfPid(p), exe))) sv->SetMasterVolume(std::clamp(v, 0.f, 1.f), nullptr); }); });
}
void AudioSetAppMute(const ws& exe, DWORD pid, bool mute) {
    AudioPost([=] { ForEachSession([&](IAudioSessionControl2*, ISimpleAudioVolume* sv, DWORD p) { if (p == pid || (!exe.empty() && EqI(ExePathOfPid(p), exe))) sv->SetMute(mute, nullptr); }); });
}
// AudioPolicyConfig (what Settings > Volume mixer and EarTrumpet use): undocumented, so every call fails soft.
static void* Factory() {
    static void* f = [] {
        RoInitialize(RO_INIT_MULTITHREADED); void* p = nullptr; HSTRING cls; const wchar_t* n = L"Windows.Media.Internal.AudioPolicyConfig";
        WindowsCreateString(n, (UINT32)wcslen(n), &cls);
        static const GUID iid = {0xab3d4648, 0xe242, 0x459f, {0xb0, 0x2f, 0x54, 0x1c, 0x70, 0x30, 0x63, 0x24}};
        HRESULT hr = RoGetActivationFactory(cls, iid, &p); WindowsDeleteString(cls);
        if (FAILED(hr)) { Log(L"AppRouting factory 0x%08X", hr); return (void*)nullptr; } return p; }();
    return f;
}
static ws AppRouteGet(DWORD pid) {
    void* f = Factory(); if (!f) return {};
    using Get = HRESULT(STDMETHODCALLTYPE*)(void*, DWORD, int, int, HSTRING*); HSTRING h = nullptr;
    if (FAILED(SehCall([&] { return ((Get)(*(void***)f)[26])(f, pid, 0, 1, &h); })) || !h) return {};
    ws s = WindowsGetStringRawBuffer(h, nullptr); WindowsDeleteString(h);
    size_t a = s.find(L"MMDEVAPI#"), b = s.rfind(L"#{"); return a != ws::npos && b != ws::npos && b > a ? s.substr(a + 9, b - a - 9) : ws();
}
void AudioRouteApp(const ws& exe, DWORD pid, const ws& dev) {
    AudioPost([=] {
        void* f = Factory(); if (!f) return;
        HSTRING h = nullptr; if (!dev.empty()) { ws full = L"\\\\?\\SWD#MMDEVAPI#" + dev + L"#{e6327cad-dcec-4949-ae8a-991e976a79d2}"; WindowsCreateString(full.c_str(), (UINT32)full.size(), &h); }
        std::set<DWORD> pids{pid};
        if (!exe.empty()) { HANDLE s = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0); PROCESSENTRY32W pe{sizeof pe};
            if (s != INVALID_HANDLE_VALUE) { for (BOOL ok = Process32FirstW(s, &pe); ok; ok = Process32NextW(s, &pe)) if (EqI(pe.szExeFile, FileNameOf(exe))) pids.insert(pe.th32ProcessID); CloseHandle(s); } }
        using Set = HRESULT(STDMETHODCALLTYPE*)(void*, DWORD, int, int, HSTRING);
        for (DWORD id : pids) for (int role = 0; role < 2; role++) SehCall([&] { return ((Set)(*(void***)f)[25])(f, id, 0, role, h); });
        if (h) WindowsDeleteString(h);
    });
}
ws AudioShortName(const ws& name) {   // "Headphones (2- Sam's Buds Pro)" -> "Sam's Buds Pro"
    size_t open = name.find(L" ("); if (open == ws::npos || name.back() != L')') return name;
    ws outer = name.substr(0, open), inner = name.substr(open + 2, name.size() - open - 3);
    if (inner.size() > 3 && iswdigit(inner[0]) && inner[1] == L'-') inner = Trim(inner.substr(2));
    return (outer == L"Speakers" || outer == L"Headphones" || outer == L"Headset" || outer == L"Headset Earphone" || outer == L"Earphones" || outer == L"Microphone" || outer == L"Headset Microphone" || outer == L"Microphone Array") ? inner : outer;
}
