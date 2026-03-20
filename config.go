package main

import (
	"bufio"
	"fmt"
	"io"
	"log/slog"
	"os"
	"path/filepath"
	"strconv"
	"strings"

	"github.com/sammilucia/resolution-changer/displayManager"
)

// configPath returns the path to config.ini in %APPDATA%\UltraRes\.
// On first run, if no config exists there but one exists next to the exe,
// it copies it over (migration from older versions).
func configPath() string {
	appData := os.Getenv("APPDATA")
	if appData == "" {
		// fallback to exe directory
		return "config.ini"
	}

	dir := filepath.Join(appData, "UltraRes")
	dest := filepath.Join(dir, "config.ini")

	// if config already exists in appdata, use it
	if _, err := os.Stat(dest); err == nil {
		return dest
	}

	// create the directory
	if err := os.MkdirAll(dir, 0755); err != nil {
		slog.Warn("failed to create appdata config dir, using local", "err", err)
		return "config.ini"
	}

	// try to migrate from exe-local config.ini
	exePath, err := os.Executable()
	if err == nil {
		localConfig := filepath.Join(filepath.Dir(exePath), "config.ini")
		if src, err := os.Open(localConfig); err == nil {
			defer src.Close()
			if dst, err := os.Create(dest); err == nil {
				defer dst.Close()
				io.Copy(dst, src)
				slog.Info("migrated config.ini to appdata", "path", dest)
				return dest
			}
		}
	}

	// no existing config anywhere — return appdata path (will be created on first save)
	return dest
}

type ResolutionConfig struct {
	Resolution displayManager.Resolution
	Triggers   string // comma-separated exe names, or "default"
}

type RefreshRateConfig struct {
	Rate     displayManager.RefreshRate
	Triggers string
}

type AppConfig struct {
	Resolutions  []ResolutionConfig
	RefreshRates []RefreshRateConfig
	HDR          []HDRConfig
}

type HDRConfig struct {
	Enabled  bool   // true = HDR On, false = HDR Off
	Triggers string
}

func loadConfig(path string) (AppConfig, error) {
	var cfg AppConfig

	f, err := os.Open(path)
	if err != nil {
		return cfg, fmt.Errorf("open config: %w", err)
	}
	defer f.Close()

	scanner := bufio.NewScanner(f)
	currentSection := ""

	for scanner.Scan() {
		line := strings.TrimSpace(scanner.Text())
		if line == "" || strings.HasPrefix(line, ";") || strings.HasPrefix(line, "#") {
			continue
		}

		// strip inline comments
		if idx := strings.Index(line, ";"); idx != -1 {
			line = strings.TrimSpace(line[:idx])
		}
		if idx := strings.Index(line, "#"); idx != -1 {
			line = strings.TrimSpace(line[:idx])
		}
		if line == "" {
			continue
		}

		if strings.HasPrefix(line, "[") && strings.HasSuffix(line, "]") {
			currentSection = strings.TrimSpace(line[1 : len(line)-1])
			continue
		}

		switch currentSection {
		case "Resolutions":
			// format: 2560x1600 = default
			// format: 2560x1440 = cyberpunk2077.exe, game2.exe
			value, triggers := splitKeyValue(line)
			parts := strings.Split(value, "x")
			if len(parts) != 2 {
				slog.Warn("invalid resolution line", "line", line)
				continue
			}
			w, err1 := strconv.Atoi(strings.TrimSpace(parts[0]))
			h, err2 := strconv.Atoi(strings.TrimSpace(parts[1]))
			if err1 != nil || err2 != nil {
				slog.Warn("invalid resolution values", "line", line)
				continue
			}
			cfg.Resolutions = append(cfg.Resolutions, ResolutionConfig{
				Resolution: displayManager.Resolution{
					Width:  uint32(w),
					Height: uint32(h),
				},
				Triggers: triggers,
			})

		case "RefreshRates":
			// format: 240 = default
			// format: 60 = vlc.exe
			value, triggers := splitKeyValue(line)
			hz, err := strconv.Atoi(strings.TrimSpace(value))
			if err != nil {
				slog.Warn("invalid refresh rate", "line", line)
				continue
			}
			cfg.RefreshRates = append(cfg.RefreshRates, RefreshRateConfig{
				Rate:     displayManager.RefreshRate(hz),
				Triggers: triggers,
			})

		case "HDR":
			// format: on = default
			// format: off = game.exe
			value, triggers := splitKeyValue(line)
			value = strings.ToLower(strings.TrimSpace(value))
			var enabled bool
			switch value {
			case "on":
				enabled = true
			case "off":
				enabled = false
			default:
				slog.Warn("invalid HDR value (use 'on' or 'off')", "line", line)
				continue
			}
			cfg.HDR = append(cfg.HDR, HDRConfig{
				Enabled:  enabled,
				Triggers: triggers,
			})
		default:
			// ignore other sections
		}
	}

	if err := scanner.Err(); err != nil {
		return cfg, fmt.Errorf("scan config: %w", err)
	}

	return cfg, nil
}

// splitKeyValue splits "2560x1600 = default" into ("2560x1600", "default")
func splitKeyValue(line string) (value, triggers string) {
	if idx := strings.Index(line, "="); idx != -1 {
		return strings.TrimSpace(line[:idx]), strings.TrimSpace(line[idx+1:])
	}
	return line, ""
}
