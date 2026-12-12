#pragma once

#include <string>
#include <windows.h>

// ---------------------------------------------------------------------------
// Display helpers shared by main and the overlay window
// ---------------------------------------------------------------------------

namespace DisplayUtil {

// Finds the monitor whose GDI device name (e.g. "\\.\DISPLAY3") matches.
// Monitor positions change when the primary display is swapped, so callers
// should re-resolve rather than cache the rectangle.
inline HMONITOR FindMonitorByName(const std::wstring& deviceName, RECT* outRect = nullptr)
{
    struct Search {
        const std::wstring* name;
        HMONITOR            found;
        RECT                rect;
    } search{ &deviceName, nullptr, {} };

    EnumDisplayMonitors(nullptr, nullptr,
        [](HMONITOR mon, HDC, LPRECT, LPARAM lp) -> BOOL {
            auto* s = reinterpret_cast<Search*>(lp);
            MONITORINFOEXW info{};
            info.cbSize = sizeof(info);
            if (GetMonitorInfoW(mon, &info) && _wcsicmp(info.szDevice, s->name->c_str()) == 0) {
                s->found = mon;
                s->rect  = info.rcMonitor;
                return FALSE;
            }
            return TRUE;
        },
        reinterpret_cast<LPARAM>(&search));

    if (search.found && outRect)
        *outRect = search.rect;
    return search.found;
}

inline bool GetMonitorRect(HMONITOR monitor, RECT& rect)
{
    MONITORINFO info{};
    info.cbSize = sizeof(info);
    if (!GetMonitorInfoW(monitor, &info))
        return false;
    rect = info.rcMonitor;
    return true;
}

inline std::wstring Widen(const std::string& s)
{
    if (s.empty())
        return {};
    int len = MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()), nullptr, 0);
    std::wstring out(static_cast<size_t>(len), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()), out.data(), len);
    return out;
}

} // namespace DisplayUtil
