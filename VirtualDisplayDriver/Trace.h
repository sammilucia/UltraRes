/*
 * UltraRes Virtual Display Driver — WPP Tracing Stub
 * In a production driver you'd configure WPP tracing properly.
 * For now we just define the macros as no-ops.
 */
#pragma once

#define WPP_INIT_TRACING(...)
#define WPP_CLEANUP(...)

// Stub trace functions used by Driver.cpp
#define TraceEvents(level, flags, msg, ...) DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_INFO_LEVEL, msg "\n", ##__VA_ARGS__)
