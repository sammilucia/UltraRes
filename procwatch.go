package main

import (
	"log/slog"
	"strings"
	"syscall"
	"unsafe"
)

var (
	kernel32              = syscall.NewLazyDLL("kernel32.dll")
	procCreateToolhelp32  = kernel32.NewProc("CreateToolhelp32Snapshot")
	procProcess32FirstW   = kernel32.NewProc("Process32FirstW")
	procProcess32NextW    = kernel32.NewProc("Process32NextW")
	procCloseHandle       = kernel32.NewProc("CloseHandle")
)

const TH32CS_SNAPPROCESS = 0x00000002

type PROCESSENTRY32W struct {
	Size            uint32
	Usage           uint32
	ProcessID       uint32
	DefaultHeapID   uintptr
	ModuleID        uint32
	Threads         uint32
	ParentProcessID uint32
	PriClassBase    int32
	Flags           uint32
	ExeFile         [260]uint16
}

// getRunningProcesses returns a set of lowercase exe names currently running
func getRunningProcesses() map[string]bool {
	procs := make(map[string]bool)

	handle, _, _ := procCreateToolhelp32.Call(TH32CS_SNAPPROCESS, 0)
	if handle == uintptr(^uintptr(0)) {
		slog.Error("CreateToolhelp32Snapshot failed")
		return procs
	}
	defer procCloseHandle.Call(handle)

	var entry PROCESSENTRY32W
	entry.Size = uint32(unsafe.Sizeof(entry))

	ret, _, _ := procProcess32FirstW.Call(handle, uintptr(unsafe.Pointer(&entry)))
	if ret == 0 {
		return procs
	}

	for {
		name := syscall.UTF16ToString(entry.ExeFile[:])
		procs[strings.ToLower(name)] = true

		ret, _, _ = procProcess32NextW.Call(handle, uintptr(unsafe.Pointer(&entry)))
		if ret == 0 {
			break
		}
	}

	return procs
}

// isProcessRunning checks if any of the given exe names are running
func isProcessRunning(exeNames []string, running map[string]bool) bool {
	for _, name := range exeNames {
		name = strings.TrimSpace(strings.ToLower(name))
		if name != "" && name != "default" && running[name] {
			return true
		}
	}
	return false
}
