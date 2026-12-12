#pragma once

#include <cstdint>
#include <string>

// ---------------------------------------------------------------------------
// Logger — file-based logger writing to %AppData%\UltraRes\Logs\
// ---------------------------------------------------------------------------

namespace Logger {

// Initialize the logger. Creates the log directory if needed and opens
// a timestamped log file. Safe to call multiple times (no-op after first).
void Init();

// Close the log file. Called automatically at process exit.
void Shutdown();

// Log a message with a severity tag.
void Info(const char* component, const char* fmt, ...);
void Warn(const char* component, const char* fmt, ...);
void Error(const char* component, const char* fmt, ...);

// Log an HRESULT with context.
void HResult(const char* component, const char* context, long hr);

} // namespace Logger
