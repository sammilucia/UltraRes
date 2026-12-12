#include "logger.h"

#include <cstdarg>
#include <cstdio>
#include <ctime>
#include <mutex>
#include <string>
#include <windows.h>
#include <shlobj.h>   // SHGetFolderPathW

namespace Logger {

static FILE*      s_file  = nullptr;
static std::mutex s_mutex;
static bool       s_init  = false;

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

static std::string Timestamp() {
    SYSTEMTIME st;
    GetLocalTime(&st);
    char buf[64];
    snprintf(buf, sizeof(buf), "%04d-%02d-%02d %02d:%02d:%02d.%03d",
             st.wYear, st.wMonth, st.wDay,
             st.wHour, st.wMinute, st.wSecond, st.wMilliseconds);
    return buf;
}

static std::wstring GetLogDir() {
    wchar_t appdata[MAX_PATH] = {};
    if (SUCCEEDED(SHGetFolderPathW(nullptr, CSIDL_APPDATA, nullptr, 0, appdata))) {
        std::wstring dir = std::wstring(appdata) + L"\\UltraRes\\Logs";
        return dir;
    }
    return L".\\Logs";
}

// ---------------------------------------------------------------------------
// Init / Shutdown
// ---------------------------------------------------------------------------

void Init() {
    std::lock_guard<std::mutex> lock(s_mutex);
    if (s_init) return;
    s_init = true;

    std::wstring dir = GetLogDir();

    // Create directory tree (ignore errors if it already exists)
    CreateDirectoryW((dir.substr(0, dir.rfind(L'\\'))).c_str(), nullptr);
    CreateDirectoryW(dir.c_str(), nullptr);

    // Build filename: OverlayHost_YYYYMMDD_HHMMSSmmm.log
    SYSTEMTIME st;
    GetLocalTime(&st);
    wchar_t fname[MAX_PATH];
    swprintf_s(fname, MAX_PATH, L"%s\\OverlayHost_%04d%02d%02d_%02d%02d%02d%03d.log",
               dir.c_str(), st.wYear, st.wMonth, st.wDay,
               st.wHour, st.wMinute, st.wSecond, st.wMilliseconds);

    s_file = _wfopen(fname, L"w");
    if (s_file) {
        // Also write to stderr for console debugging
        fprintf(s_file, "[%s] [INFO ] [Logger] Log file opened\n", Timestamp().c_str());
        fflush(s_file);
    }
}

void Shutdown() {
    std::lock_guard<std::mutex> lock(s_mutex);
    if (s_file) {
        fprintf(s_file, "[%s] [INFO ] [Logger] Log file closed\n", Timestamp().c_str());
        fclose(s_file);
        s_file = nullptr;
    }
    s_init = false;
}

// ---------------------------------------------------------------------------
// Logging functions
// ---------------------------------------------------------------------------

static void LogV(const char* level, const char* component, const char* fmt, va_list args) {
    std::lock_guard<std::mutex> lock(s_mutex);
    if (!s_file) return;

    std::string ts = Timestamp();
    fprintf(s_file, "[%s] [%-5s] [%s] ", ts.c_str(), level, component);
    vfprintf(s_file, fmt, args);
    fprintf(s_file, "\n");
    fflush(s_file);

    // Mirror to stderr
    fprintf(stderr, "[%s] [%-5s] [%s] ", ts.c_str(), level, component);
    va_list args2;
    va_copy(args2, args);
    vfprintf(stderr, fmt, args2);
    va_end(args2);
    fprintf(stderr, "\n");
}

void Info(const char* component, const char* fmt, ...) {
    va_list args;
    va_start(args, fmt);
    LogV("INFO", component, fmt, args);
    va_end(args);
}

void Warn(const char* component, const char* fmt, ...) {
    va_list args;
    va_start(args, fmt);
    LogV("WARN", component, fmt, args);
    va_end(args);
}

void Error(const char* component, const char* fmt, ...) {
    va_list args;
    va_start(args, fmt);
    LogV("ERROR", component, fmt, args);
    va_end(args);
}

void HResult(const char* component, const char* context, long hr) {
    Error(component, "%s failed, hr=0x%08lX", context, hr);
}

} // namespace Logger
