package main

import (
	_ "embed"
	"fmt"
	"log/slog"
	"strings"
	"sync"
	"syscall"
	"time"
	"unsafe"

	"github.com/getlantern/systray"
	"github.com/sammilucia/resolution-changer/displayManager"
)

const (
	appName    = "UltraRes"
	appVersion = "v0.8.1"
)

//go:embed assets/icon_ico.ico
var trayIcon []byte

type resMenu struct {
	item *systray.MenuItem
	res  displayManager.Resolution
}

type rateMenu struct {
	item *systray.MenuItem
	rate displayManager.RefreshRate
}

type hdrMenu struct {
	item    *systray.MenuItem
	enabled bool
}

var (
	resMenus  []resMenu
	rateMenus []rateMenu
	hdrMenus  []hdrMenu

	currentRes  displayManager.Resolution
	currentRate displayManager.RefreshRate
	currentHDR  bool

	stateMu sync.Mutex
)

func applyDisplayInfo(di displayManager.DisplayInfo) {
	stateMu.Lock()
	defer stateMu.Unlock()

	for _, rm := range resMenus {
		if rm.res.Width == di.Resolution.Width && rm.res.Height == di.Resolution.Height {
			rm.item.Check()
		} else {
			rm.item.Uncheck()
		}
	}

	for _, hm := range rateMenus {
		if hm.rate == di.Refresh {
			hm.item.Check()
		} else {
			hm.item.Uncheck()
		}
	}

	currentRes = di.Resolution
	currentRate = di.Refresh
}

func applyHDRState(enabled bool) {
	stateMu.Lock()
	defer stateMu.Unlock()

	for _, hm := range hdrMenus {
		if hm.enabled == enabled {
			hm.item.Check()
		} else {
			hm.item.Uncheck()
		}
	}
	currentHDR = enabled
}

func gcd(a, b uint32) uint32 {
	for b != 0 {
		a, b = b, a%b
	}
	return a
}

func aspectRatio(w, h uint32) string {
	d := gcd(w, h)
	return fmt.Sprintf("%d:%d", w/d, h/d)
}

func onReady() {
	slog.Info("onReady")

	systray.SetIcon(trayIcon)
	systray.SetTitle(appName)
	systray.SetTooltip(appName + " " + appVersion)

	cfg, err := loadConfig(configPath())
	if err != nil {
		slog.Warn("using built-in defaults; failed to load config.ini", "err", err)
		cfg = AppConfig{
			Resolutions: []ResolutionConfig{
				{Resolution: displayManager.Resolution{Width: 2560, Height: 1600}, Triggers: "default"},
				{Resolution: displayManager.Resolution{Width: 2560, Height: 1440}},
			},
			RefreshRates: []RefreshRateConfig{
				{Rate: 240, Triggers: "default"},
				{Rate: 60},
			},
		}
	}

	// build resolution menu
	resMenus = nil
	for _, r := range cfg.Resolutions {
		label := fmt.Sprintf("%dx%d [%s]", r.Resolution.Width, r.Resolution.Height, aspectRatio(r.Resolution.Width, r.Resolution.Height))
		if r.Triggers != "" {
			label += fmt.Sprintf("   (%s)", r.Triggers)
		}
		item := systray.AddMenuItem(label, label)
		resMenus = append(resMenus, resMenu{item: item, res: r.Resolution})
	}

	systray.AddSeparator()

	// build refresh rate menu
	rateMenus = nil
	for _, hz := range cfg.RefreshRates {
		label := fmt.Sprintf("%dhz", hz.Rate)
		if hz.Triggers != "" {
			label += fmt.Sprintf("   (%s)", hz.Triggers)
		}
		item := systray.AddMenuItem(label, label)
		rateMenus = append(rateMenus, rateMenu{item: item, rate: hz.Rate})
	}

	systray.AddSeparator()

	// build HDR menu
	hdrMenus = nil
	for _, h := range cfg.HDR {
		var label string
		if h.Enabled {
			label = "HDR On"
		} else {
			label = "HDR Off"
		}
		if h.Triggers != "" {
			label += fmt.Sprintf("   (%s)", h.Triggers)
		}
		item := systray.AddMenuItem(label, label)
		hdrMenus = append(hdrMenus, hdrMenu{item: item, enabled: h.Enabled})
	}

	systray.AddSeparator()
	settings := systray.AddMenuItem("Settings", "Open settings")
	about := systray.AddMenuItem("About", "About UltraRes")
	quit := systray.AddMenuItem("Exit", "exit")

	// initial state
	if di, err := displayManager.GetCurrentDisplay(); err != nil {
		slog.Error("GetCurrentDisplay failed", "err", err)
	} else {
		applyDisplayInfo(di)
	}
	if hdrOn, err := displayManager.IsHDREnabled(); err != nil {
		slog.Warn("IsHDREnabled failed", "err", err)
	} else {
		applyHDRState(hdrOn)
	}

	// resolution click handlers
	for _, rm := range resMenus {
		rm := rm
		go func() {
			for range rm.item.ClickedCh {
				if err := displayManager.ChangeResolution(rm.res); err != nil {
					slog.Error("failed to change resolution", "err", err)
					continue
				}
				if di, err := displayManager.GetCurrentDisplay(); err == nil {
					applyDisplayInfo(di)
				}
			}
		}()
	}

	// refresh rate click handlers
	for _, hm := range rateMenus {
		hm := hm
		go func() {
			for range hm.item.ClickedCh {
				if err := displayManager.ChangeRefreshRate(hm.rate); err != nil {
					slog.Error("failed to change refresh rate", "err", err)
					continue
				}
				if di, err := displayManager.GetCurrentDisplay(); err == nil {
					applyDisplayInfo(di)
				}
			}
		}()
	}

	// HDR click handlers
	for _, hm := range hdrMenus {
		hm := hm
		go func() {
			for range hm.item.ClickedCh {
				if err := displayManager.SetHDR(hm.enabled); err != nil {
					slog.Error("failed to set HDR", "err", err)
					continue
				}
				applyHDRState(hm.enabled)
			}
		}()
	}

	// quit handler
	go func() {
		for range quit.ClickedCh {
			systray.Quit()
		}
	}()

	// settings handler
	go func() {
		for range settings.ClickedCh {
			cfg, _ := loadConfig(configPath())
			showSettingsWindow(cfg, restartApp)
			restartApp()
		}
	}()

	// about handler
	go func() {
		for range about.ClickedCh {
			showAboutDialog()
		}
	}()

	// process watcher: poll every second for exe triggers
	go processWatcher(cfg)

	// display state poller
	go func() {
		for {
			time.Sleep(2 * time.Second)
			di, err := displayManager.GetCurrentDisplay()
			if err != nil {
				continue
			}
			stateMu.Lock()
			same := di.Resolution.Width == currentRes.Width &&
				di.Resolution.Height == currentRes.Height &&
				di.Refresh == currentRate
			stateMu.Unlock()
			if !same {
				applyDisplayInfo(di)
			}

			if hdrOn, err := displayManager.IsHDREnabled(); err == nil {
				stateMu.Lock()
				hdrSame := hdrOn == currentHDR
				stateMu.Unlock()
				if !hdrSame {
					applyHDRState(hdrOn)
				}
			}
		}
	}()
}

func processWatcher(cfg AppConfig) {
	// find default resolution and rate
	var defaultRes *displayManager.Resolution
	var defaultRate *displayManager.RefreshRate
	var defaultHDR *bool

	type trigger struct {
		exeNames []string
		res      *displayManager.Resolution
		rate     *displayManager.RefreshRate
		hdr      *bool
	}
	var triggers []trigger

	for i, r := range cfg.Resolutions {
		names := strings.Split(r.Triggers, ",")
		for _, n := range names {
			n = strings.TrimSpace(strings.ToLower(n))
			if n == "default" {
				res := cfg.Resolutions[i].Resolution
				defaultRes = &res
			}
		}
		if r.Triggers != "" && !isDefault(r.Triggers) {
			res := cfg.Resolutions[i].Resolution
			triggers = append(triggers, trigger{
				exeNames: strings.Split(r.Triggers, ","),
				res:      &res,
			})
		}
	}

	for i, r := range cfg.RefreshRates {
		names := strings.Split(r.Triggers, ",")
		for _, n := range names {
			n = strings.TrimSpace(strings.ToLower(n))
			if n == "default" {
				rate := cfg.RefreshRates[i].Rate
				defaultRate = &rate
			}
		}
		if r.Triggers != "" && !isDefault(r.Triggers) {
			rate := cfg.RefreshRates[i].Rate
			triggers = append(triggers, trigger{
				exeNames: strings.Split(r.Triggers, ","),
				rate:     &rate,
			})
		}
	}

	for _, h := range cfg.HDR {
		names := strings.Split(h.Triggers, ",")
		for _, n := range names {
			n = strings.TrimSpace(strings.ToLower(n))
			if n == "default" {
				val := h.Enabled
				defaultHDR = &val
			}
		}
		if h.Triggers != "" && !isDefault(h.Triggers) {
			val := h.Enabled
			triggers = append(triggers, trigger{
				exeNames: strings.Split(h.Triggers, ","),
				hdr:      &val,
			})
		}
	}

	activeRes := false  // is a triggered resolution active?
	activeRate := false // is a triggered rate active?
	activeHDR := false  // is a triggered HDR state active?

	for {
		time.Sleep(1 * time.Second)

		running := getRunningProcesses()

		resTriggered := false
		rateTriggered := false
		hdrTriggered := false

		for _, t := range triggers {
			if isProcessRunning(t.exeNames, running) {
				if t.res != nil {
					resTriggered = true
					if !activeRes {
						slog.Info("process detected, changing resolution", "res", fmt.Sprintf("%dx%d", t.res.Width, t.res.Height))
						if err := displayManager.ChangeResolution(*t.res); err != nil {
							slog.Error("failed to change resolution", "err", err)
						} else if di, err := displayManager.GetCurrentDisplay(); err == nil {
							applyDisplayInfo(di)
						}
						activeRes = true
					}
				}
				if t.rate != nil {
					rateTriggered = true
					if !activeRate {
						slog.Info("process detected, changing refresh rate", "rate", *t.rate)
						if err := displayManager.ChangeRefreshRate(*t.rate); err != nil {
							slog.Error("failed to change refresh rate", "err", err)
						} else if di, err := displayManager.GetCurrentDisplay(); err == nil {
							applyDisplayInfo(di)
						}
						activeRate = true
					}
				}
				if t.hdr != nil {
					hdrTriggered = true
					if !activeHDR {
						slog.Info("process detected, changing HDR", "enabled", *t.hdr)
						if err := displayManager.SetHDR(*t.hdr); err != nil {
							slog.Error("failed to set HDR", "err", err)
						} else {
							applyHDRState(*t.hdr)
						}
						activeHDR = true
					}
				}
			}
		}

		// Revert to default when triggered process closes
		if !resTriggered && activeRes && defaultRes != nil {
			slog.Info("process closed, reverting resolution", "res", fmt.Sprintf("%dx%d", defaultRes.Width, defaultRes.Height))
			if err := displayManager.ChangeResolution(*defaultRes); err != nil {
				slog.Error("failed to revert resolution", "err", err)
			} else if di, err := displayManager.GetCurrentDisplay(); err == nil {
				applyDisplayInfo(di)
			}
			activeRes = false
		}

		if !rateTriggered && activeRate && defaultRate != nil {
			slog.Info("process closed, reverting refresh rate", "rate", *defaultRate)
			if err := displayManager.ChangeRefreshRate(*defaultRate); err != nil {
				slog.Error("failed to revert refresh rate", "err", err)
			} else if di, err := displayManager.GetCurrentDisplay(); err == nil {
				applyDisplayInfo(di)
			}
			activeRate = false
		}

		if !hdrTriggered && activeHDR && defaultHDR != nil {
			slog.Info("process closed, reverting HDR", "enabled", *defaultHDR)
			if err := displayManager.SetHDR(*defaultHDR); err != nil {
				slog.Error("failed to revert HDR", "err", err)
			} else {
				applyHDRState(*defaultHDR)
			}
			activeHDR = false
		}
	}
}


func isDefault(triggers string) bool {
	for _, t := range strings.Split(triggers, ",") {
		if strings.TrimSpace(strings.ToLower(t)) != "default" {
			return false
		}
	}
	return true
}

func onExit() {
	slog.Info("onExit")
}

var instanceMutex uintptr

func main() {
	// Single-instance check via named mutex
	kernel32 := syscall.NewLazyDLL("kernel32.dll")
	createMutex := kernel32.NewProc("CreateMutexW")
	name, _ := syscall.UTF16PtrFromString("Global\\UltraRes_SingleInstance")
	handle, _, err := createMutex.Call(0, 0, uintptr(unsafe.Pointer(name)))
	if err.(syscall.Errno) == 183 { // ERROR_ALREADY_EXISTS
		return
	}
	instanceMutex = handle

	systray.Run(onReady, onExit)
}
