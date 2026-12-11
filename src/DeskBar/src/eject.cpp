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

// One entry per physical USB drive, with every letter on it. shortcut: USB only (not a built-in SD card slot), add its bus type if one is ever wanted.
std::vector<UsbDrive> UsbDrives() {
    std::vector<UsbDrive> out; DWORD mask = GetLogicalDrives();
    for (int i = 0; i < 26; i++) {
        if (!(mask & (1u << i))) continue;
        wchar_t letter = (wchar_t)(L'A' + i), root[] = {letter, L':', L'\\', 0}, vol[] = {L'\\', L'\\', L'.', L'\\', letter, L':', 0};
        UINT type = GetDriveTypeW(root); if (type != DRIVE_FIXED && type != DRIVE_REMOVABLE) continue;
        HANDLE h = OpenForQuery(vol); if (h == INVALID_HANDLE_VALUE) continue;
        STORAGE_PROPERTY_QUERY q{StorageDeviceProperty, PropertyStandardQuery}; BYTE buf[1024] = {}; DWORD got = 0, num = 0;
        bool usb = DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, &q, sizeof q, buf, sizeof buf - 1, &got, nullptr) && ((STORAGE_DEVICE_DESCRIPTOR*)buf)->BusType == BusTypeUsb && DiskNumber(h, num);
        CloseHandle(h); if (!usb) continue;
        DWORD dev = UsbDeviceOfDisk(num); if (!dev) continue;
        wchar_t label[64] = L""; GetVolumeInformationW(root, label, 64, nullptr, nullptr, nullptr, nullptr, 0);   // fails for an empty card reader: no media, nothing to eject
        auto it = std::find_if(out.begin(), out.end(), [&](const UsbDrive& d) { return d.device == dev; });
        ULARGE_INTEGER mine{}, total{}; GetDiskFreeSpaceExW(root, &mine, &total, nullptr);
        if (it != out.end()) { it->letters += Fmt(L", %c:", letter); it->free += mine.QuadPart; it->total += total.QuadPart; continue; }
        auto* d = (STORAGE_DEVICE_DESCRIPTOR*)buf;
        auto text = [&](DWORD off) { ws t = off && off < got ? Widen((const char*)buf + off) : ws(); while (!t.empty() && t.back() == L' ') t.pop_back(); while (!t.empty() && t.front() == L' ') t.erase(0, 1); return t; };
        ws vendor = text(d->VendorIdOffset), product = text(d->ProductIdOffset), model = vendor.empty() ? product : vendor + L" " + product;
        ws name = label[0] ? ws(label) : product;
        out.push_back({name.empty() ? ws(L"USB drive") : name, Fmt(L"%c:", letter), model, dev, mine.QuadPart, total.QuadPart});
    }
    return out;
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
