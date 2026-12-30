#include "pch.h"
#include "bar.h"
#include <winioctl.h>
#include <setupapi.h>
#include <cfgmgr32.h>
#include <winevt.h>
#pragma comment(lib, "wevtapi.lib")

// USB drives and "safely remove": the bar's own list, in place of Windows' eject icon (which Explorer does not even load when it starts
// while the bar runs, and whose menu opens in the wrong place).
namespace {
HANDLE OpenForQuery(const wchar_t* path) { return CreateFileW(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr); }   // no access asked: nothing is held open against an eject
bool DiskNumber(HANDLE h, DWORD& n) {
    STORAGE_DEVICE_NUMBER d{}; DWORD got = 0; if (!DeviceIoControl(h, IOCTL_STORAGE_GET_DEVICE_NUMBER, nullptr, 0, &d, sizeof d, &got, nullptr) || d.DeviceType != FILE_DEVICE_DISK) return false;
    n = d.DeviceNumber; return true;
}
// The device that is ejected for disk number n: the parent of the disk (the USB device itself), as Windows' own menu does.
DWORD UsbDeviceOfDisk(DWORD n) {
    static const GUID disks = {0x53f56307, 0xb6bf, 0x11d0, {0x94, 0xf2, 0x00, 0xa0, 0xc9, 0x1e, 0xfb, 0x8b}};   // GUID_DEVINTERFACE_DISK
    HDEVINFO set = SetupDiGetClassDevsW(&disks, nullptr, nullptr, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE); if (set == INVALID_HANDLE_VALUE) return 0;
    DWORD found = 0; SP_DEVICE_INTERFACE_DATA face{sizeof face};
    for (DWORD i = 0; !found && SetupDiEnumDeviceInterfaces(set, nullptr, &disks, i, &face); i++) {
        BYTE buf[1024]; auto* det = (SP_DEVICE_INTERFACE_DETAIL_DATA_W*)buf; det->cbSize = sizeof *det; SP_DEVINFO_DATA dev{sizeof dev};
        if (!SetupDiGetDeviceInterfaceDetailW(set, &face, det, sizeof buf, nullptr, &dev)) continue;
        HANDLE h = OpenForQuery(det->DevicePath); if (h == INVALID_HANDLE_VALUE) continue;
        DWORD num; DEVINST parent; if (DiskNumber(h, num) && num == n && CM_Get_Parent(&parent, dev.DevInst, 0) == CR_SUCCESS) found = parent;
        CloseHandle(h);
    }
    SetupDiDestroyDeviceInfoList(set); return found;
}
// What the USB device calls itself ("USB3.0 Card Reader"): often says more than the disk's own name.
ws DeviceName(DWORD dev) {
    static const DEVPROPKEY reported = {{0x540b947e, 0x8b40, 0x45bc, {0xa8, 0xa2, 0x6a, 0x0b, 0x89, 0x4c, 0xbd, 0xa2}}, 4};   // DEVPKEY_Device_BusReportedDeviceDesc
    wchar_t name[256] = L""; DEVPROPTYPE type = 0; ULONG size = sizeof name - sizeof(wchar_t);
    return CM_Get_DevNode_PropertyW(dev, &reported, &type, (PBYTE)name, &size, 0) == CR_SUCCESS && type == DEVPROP_TYPE_STRING ? ws(name) : ws();
}
// The app that stopped the eject just now, from Windows' own record of it (System log, event 225). "" when it only names Windows itself.
ws Blocker() {
    EVT_HANDLE q = EvtQuery(nullptr, L"System", L"*[System[(EventID=225) and TimeCreated[timediff(@SystemTime) <= 1500]]]", EvtQueryChannelPath | EvtQueryReverseDirection); if (!q) return {};
    ws who; EVT_HANDLE ev; DWORD n = 0;
    while (who.empty() && EvtNext(q, 1, &ev, 1000, 0, &n)) {
        wchar_t xml[4096] = L""; DWORD used = 0, props = 0;
        if (EvtRender(nullptr, ev, EvtRenderEventXml, sizeof xml - sizeof(wchar_t), xml, &used, &props)) {
            ws x = xml, tag = L"<Data Name='ProcessName'>"; size_t a = x.find(tag);
            if (a != ws::npos) { a += tag.size(); ws name = FileNameOf(x.substr(a, x.find(L'<', a) - a)); if (name.size() > 4 && EqI(name.substr(name.size() - 4), L".exe")) who = name.substr(0, name.size() - 4); }
        }
        EvtClose(ev);
    }
    EvtClose(q); return who;
}
}

// Windows answers a card's name and size from memory, and some readers never say the card has left (30 Dec: E: still "59 GB" with nothing in it). Only a
// real read tells: one block somewhere new, past every cache. 0 = it answered, or we can't tell (not allowed, or no answer in 30 s).
DWORD CardReadError(const wchar_t* path, ULONGLONG size) {
    HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, FILE_FLAG_NO_BUFFERING | FILE_FLAG_OVERLAPPED, nullptr);
    if (h == INVALID_HANDLE_VALUE) return 0;
    void* buf = VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);   // no buffering wants it aligned
    OVERLAPPED o{}; o.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    ULONGLONG at = size >= 8192 ? GetTickCount64() * 2654435761ull % (size / 4096) * 4096 : 0; o.Offset = (DWORD)at; o.OffsetHigh = (DWORD)(at >> 32);
    DWORD error = ReadFile(h, buf, 4096, nullptr, &o) ? 0 : GetLastError();
    if (error == ERROR_IO_PENDING) {
        if (WaitForSingleObject(o.hEvent, 30000) != WAIT_OBJECT_0) CancelIoEx(h, &o);
        DWORD got = 0; error = GetOverlappedResult(h, &o, &got, TRUE) ? 0 : GetLastError();
    }
    CloseHandle(o.hEvent); VirtualFree(buf, 0, MEM_RELEASE); CloseHandle(h); return error;
}
namespace {
// Every letter on a USB drive, and every card in a built-in slot (SD / MMC bus, or a PCIe reader that calls itself SCSI). Nothing here looks inside the drive.
std::vector<UsbPart> ListUsb() {
    std::vector<UsbPart> out; DWORD mask = GetLogicalDrives();
    for (int i = 0; i < 26; i++) {
        if (!(mask & (1u << i))) continue;
        wchar_t letter = (wchar_t)(L'A' + i), root[] = {letter, L':', L'\\', 0}, vol[] = {L'\\', L'\\', L'.', L'\\', letter, L':', 0};
        UINT type = GetDriveTypeW(root); if (type != DRIVE_FIXED && type != DRIVE_REMOVABLE) continue;
        HANDLE h = OpenForQuery(vol); if (h == INVALID_HANDLE_VALUE) continue;
        STORAGE_PROPERTY_QUERY q{StorageDeviceProperty, PropertyStandardQuery}; BYTE buf[1024] = {}; DWORD got = 0, num = 0;
        bool told = DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, &q, sizeof q, buf, sizeof buf - 1, &got, nullptr);
        STORAGE_BUS_TYPE bus = ((STORAGE_DEVICE_DESCRIPTOR*)buf)->BusType;
        bool builtin = type == DRIVE_REMOVABLE && (bus == BusTypeSd || bus == BusTypeMmc || bus == BusTypeScsi);   // removable only: a laptop's own eMMC storage is fixed
        bool ours = told && (bus == BusTypeUsb || builtin) && DiskNumber(h, num);
        CloseHandle(h); if (!ours) continue;
        DWORD dev = UsbDeviceOfDisk(num); if (!dev) continue;
        auto* d = (STORAGE_DEVICE_DESCRIPTOR*)buf;
        auto text = [&](DWORD off) { ws t = off && off < got ? Widen((const char*)buf + off) : ws(); while (!t.empty() && t.back() == L' ') t.pop_back(); while (!t.empty() && t.front() == L' ') t.erase(0, 1); return t; };
        ws vendor = text(d->VendorIdOffset), product = text(d->ProductIdOffset), model = vendor.empty() ? product : vendor + L" " + product;
        out.push_back({letter, dev, product, model, type == DRIVE_REMOVABLE, num, false, builtin, builtin ? ws() : DeviceName(dev)});
    }
    MarkCards(out); return out;
}
// The part that can hang: the drive's name and size.
UsbMedia ReadMedia(wchar_t letter) {
    wchar_t root[] = {letter, L':', L'\\', 0}, label[64] = L""; UsbMedia m;
    for (int tries = 0; tries < 2; tries++) {
        m.error = GetVolumeInformationW(root, label, 64, nullptr, nullptr, nullptr, nullptr, 0) ? 0 : GetLastError();   // fails for an empty card reader
        if (m.error != ERROR_MEDIA_CHANGED) break;   // "the card may have changed": ask once more (DeskDrawer does the same)
    }
    if (UsbNoMedium(m.error)) return m;   // no card: asking for its size too would only keep a slow slot busy for as long again
    ULARGE_INTEGER mine{}, total{}; if (GetDiskFreeSpaceExW(root, &mine, &total, nullptr)) { m.free = mine.QuadPart; m.total = total.QuadPart; }
    wchar_t vol[] = {L'\\', L'\\', L'.', L'\\', letter, L':', 0};
    if (GetDriveTypeW(root) == DRIVE_REMOVABLE)   // USB disks are left to sleep
        if (DWORD gone = CardReadError(vol, m.total); UsbNoMedium(gone)) return {L"", 0, 0, gone};
    m.label = label; return m;
}
}
UsbList& Usb() { static UsbList* u = [] { auto* n = new UsbList(); n->list = ListUsb; n->media = ReadMedia; return n; }(); return *u; }   // never destroyed: a thread may still be inside a hung drive
void UsbList::Refresh() {
    { std::lock_guard<std::mutex> l(mu); if (listing) { again = true; return; } listing = true; }
    std::thread([this] {
        for (;;) {
            auto now = list();
            { std::lock_guard<std::mutex> l(mu); parts = now; std::erase_if(out, [&](wchar_t c) { return std::none_of(parts.begin(), parts.end(), [c](auto& p) { return p.letter == c; }); }); for (auto& p : parts) { if (out.count(p.letter)) continue; if (busy.insert(p.letter).second) std::thread([this, c = p.letter] { Look(c); }).detach(); else stale.insert(p.letter); } }
            if (changed) changed();   // the drives are known: show them before anything has looked inside
            std::lock_guard<std::mutex> l(mu); if (!again) { listing = false; return; } again = false;
        }
    }).detach();
}
// Off the list at once, not when a slow slot gets round to saying so. An answer still on its way is from before, and is thrown away.
void UsbList::Gone(DWORD mask) {
    { std::lock_guard<std::mutex> l(mu); for (int i = 0; i < 26; i++) if (mask & (1u << i)) { wchar_t c = (wchar_t)(L'A' + i); seen.erase(c); if (busy.count(c)) gone.insert(c); } }
    if (changed) changed();
}
void UsbList::Ejected(DWORD mask) {
    { std::lock_guard<std::mutex> l(mu); for (int i = 0; i < 26; i++) if (mask & (1u << i)) out.insert((wchar_t)(L'A' + i)); }
    Gone(mask);
}
void UsbList::Arrived(DWORD mask) { std::lock_guard<std::mutex> l(mu); for (int i = 0; i < 26; i++) if (mask & (1u << i)) out.erase((wchar_t)(L'A' + i)); }
void UsbList::Look(wchar_t letter) {
    auto deviceNow = [&] { for (auto& p : parts) if (p.letter == letter) return p.device; return (DWORD)0; };   // under mu
    for (;;) {
        DWORD dev; { std::lock_guard<std::mutex> l(mu); if (out.count(letter)) { busy.erase(letter); stale.erase(letter); gone.erase(letter); break; } dev = deviceNow(); }   // released meanwhile: a queued look must not mount it again
        UsbMedia m = media(letter); bool done;
        { std::lock_guard<std::mutex> l(mu); DWORD d = deviceNow(); bool asked = stale.erase(letter) > 0, old = gone.erase(letter) > 0; if (d == dev && !old) seen[letter] = {dev, m}; done = !d || (d == dev && !asked); if (done) busy.erase(letter); }   // asked again meanwhile, or another drive got the letter: look again
        if (!done && changed) changed();
        if (done) break;
    }
    if (changed) changed();
}
std::vector<UsbDrive> UsbList::Get() {
    std::lock_guard<std::mutex> l(mu); std::vector<UsbDrive> list;
    for (auto& p : parts) {
        if (out.count(p.letter)) continue;
        UsbMedia m; auto at = seen.find(p.letter); bool known = at != seen.end() && at->second.first == p.device; if (known) m = at->second.second;
        if (p.removable && (!known || UsbNoMedium(m.error))) continue;   // not listed until it has answered, so the icon never comes up just to vanish
        DWORD slot = p.card ? p.disk + 1 : 0;   // each card on its own line: its Eject releases that card only
        auto it = std::find_if(list.begin(), list.end(), [&](const UsbDrive& d) { return d.device == p.device && d.slot == slot; });
        if (it != list.end()) { it->letters += Fmt(L", %c:", p.letter); it->free += m.free; it->total += m.total; continue; }
        ws name = !m.label.empty() ? m.label : p.product;
        list.push_back({name.empty() ? ws(L"USB drive") : name, Fmt(L"%c:", p.letter), p.model, p.device, m.free, m.total, slot});
    }
    return list;
}
// Every letter of the card is locked before any is dismounted: a busy one leaves the whole card as it was. Closing a handle unlocks it.
bool CardRelease(const ws& letters, const CardOps& o) {
    std::vector<HANDLE> held; bool ok = !letters.empty();
    for (wchar_t c : letters) {
        HANDLE h = INVALID_HANDLE_VALUE;
        for (int tries = 0; tries < 10 && h == INVALID_HANDLE_VALUE; tries++) { if (tries) o.wait(); h = o.lock(c); }   // our own watcher, DeskDrawer's or an indexer may still be letting go
        if (h == INVALID_HANDLE_VALUE) { ok = false; break; }
        held.push_back(h);
    }
    if (ok) for (HANDLE h : held) if (!o.dismount(h)) ok = false;   // writes out what is still in memory
    if (ok) ok = o.eject(held[0]);
    for (HANDLE h : held) o.close(h);
    return ok;
}
bool CardEject(const ws& letters) {
    auto ioctl = [](HANDLE h, DWORD code, void* in = nullptr, DWORD size = 0) { DWORD got = 0; return DeviceIoControl(h, code, in, size, nullptr, 0, &got, nullptr) != 0; };
    CardOps o;
    o.lock = [ioctl](wchar_t c) {
        wchar_t vol[] = {L'\\', L'\\', L'.', L'\\', c, L':', 0};
        HANDLE h = CreateFileW(vol, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr);
        if (h != INVALID_HANDLE_VALUE && !ioctl(h, FSCTL_LOCK_VOLUME)) { CloseHandle(h); h = INVALID_HANDLE_VALUE; }   // refused while any file on it is open
        return h;
    };
    o.dismount = [ioctl](HANDLE h) { FlushFileBuffers(h); return ioctl(h, FSCTL_DISMOUNT_VOLUME); };
    o.eject = [ioctl](HANDLE h) { PREVENT_MEDIA_REMOVAL allow{FALSE}; ioctl(h, IOCTL_STORAGE_MEDIA_REMOVAL, &allow, sizeof allow); return ioctl(h, IOCTL_STORAGE_EJECT_MEDIA); };
    o.close = [](HANDLE h) { CloseHandle(h); }; o.wait = [] { Sleep(500); };
    bool ok = CardRelease(letters, o); Log(L"eject: card %s %s", letters.c_str(), ok ? L"released" : L"refused"); return ok;
}
// Takes a few seconds: not on the UI thread. A refusal with no app behind it is Windows still busy with the disk (seen right after plugging in): tried again twice.
bool UsbEject(DWORD device, ws& blocker) {
    for (int tries = 1;; tries++) {
        PNP_VETO_TYPE veto = PNP_VetoTypeUnknown; wchar_t who[MAX_PATH] = L"";
        CONFIGRET r = CM_Request_Device_EjectW(device, &veto, who, MAX_PATH, 0);
        bool ok = r == CR_SUCCESS && veto == PNP_VetoTypeUnknown;
        if (!ok) { Sleep(300); blocker = Blocker(); }   // the record is written a moment after the refusal
        Log(L"eject: %s (try %d, result %lu, veto %d %s) %s", ok ? L"done" : L"refused", tries, r, (int)veto, who, ok ? L"" : blocker.c_str());
        if (ok || !blocker.empty() || tries == 3) return ok;
        Sleep(2000);
    }
}
