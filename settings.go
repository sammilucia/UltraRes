package main

import (
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"sort"
	"strings"
	"syscall"

	"github.com/lxn/walk"
	. "github.com/lxn/walk/declarative"
	"github.com/sammilucia/resolution-changer/displayManager"
)

func showAboutDialog() {
	var dlg *walk.Dialog
	var webLink, ghLink *walk.LinkLabel

	Dialog{
		AssignTo: &dlg,
		Title:    "About " + appName,
		MinSize:  Size{Width: 300, Height: 180},
		MaxSize:  Size{Width: 300, Height: 180},
		Layout:   VBox{Margins: Margins{Left: 20, Top: 20, Right: 20, Bottom: 20}, Spacing: 6},
		Children: []Widget{
			Label{
				Text:      appName + " " + appVersion,
				Alignment: AlignHCenterVCenter,
			},
			Label{
				Text:      "by SammiLucia and BanAaron",
				Alignment: AlignHCenterVCenter,
			},
			VSpacer{Size: 6},
			LinkLabel{
				AssignTo:  &webLink,
				Text:      `<a href="https://theultraplace.com/">theultraplace.com</a>`,
				Alignment: AlignHCenterVCenter,
			},
			LinkLabel{
				AssignTo:  &ghLink,
				Text:      `<a href="https://github.com/sammilucia/UltraRes">github.com/sammilucia/UltraRes</a>`,
				Alignment: AlignHCenterVCenter,
			},
			VSpacer{},
			Composite{
				Layout: HBox{MarginsZero: true},
				Children: []Widget{
					HSpacer{},
					PushButton{
						Text:    "OK",
						MinSize: Size{Width: 75, Height: 25},
						OnClicked: func() {
							dlg.Accept()
						},
					},
					HSpacer{},
				},
			},
		},
	}.Create(nil)

	openURL := func(link *walk.LinkLabelLink) {
		exec.Command("cmd", "/c", "start", link.URL()).Start()
	}
	webLink.LinkActivated().Attach(openURL)
	ghLink.LinkActivated().Attach(openURL)

	dlg.Run()
}

// placeholderFields tracks which LineEdits are currently showing placeholder text
var placeholderFields = make(map[*walk.LineEdit]bool)

// triggerText returns the real text of a trigger field, returning "" if it's showing placeholder
func triggerText(le *walk.LineEdit) string {
	if placeholderFields[le] {
		return ""
	}
	return le.Text()
}

// setupPlaceholder configures a LineEdit to show grey italic placeholder text
// when empty, and normal text when the user types.
func setupPlaceholder(le *walk.LineEdit, placeholder string) {
	normalFont := le.Font()
	greyColor := walk.RGB(160, 160, 160)
	blackColor := walk.RGB(0, 0, 0)

	italicFont, _ := walk.NewFont(normalFont.Family(), normalFont.PointSize(), walk.FontItalic)

	applyPlaceholder := func() {
		if le.Text() == "" {
			placeholderFields[le] = true
			le.SetTextColor(greyColor)
			if italicFont != nil {
				le.SetFont(italicFont)
			}
			le.SetText(placeholder)
		}
	}

	clearPlaceholder := func() {
		if placeholderFields[le] {
			placeholderFields[le] = false
			le.SetText("")
			le.SetTextColor(blackColor)
			normalWalkFont, _ := walk.NewFont(normalFont.Family(), normalFont.PointSize(), 0)
			if normalWalkFont != nil {
				le.SetFont(normalWalkFont)
			}
		}
	}

	le.FocusedChanged().Attach(func() {
		if le.Focused() {
			clearPlaceholder()
		} else {
			applyPlaceholder()
		}
	})

	// apply initially if empty
	applyPlaceholder()
}

var (
	resolutionRows  []*resolutionRowWidgets
	refreshRateRows []*refreshRateRowWidgets
	hdrRows         []*hdrRowWidgets
	resContainer    *walk.Composite
	rateContainer   *walk.Composite
	hdrContainer    *walk.Composite
	mainDlg         *walk.Dialog
)

type resolutionRowWidgets struct {
	container *walk.Composite
	width     *walk.LineEdit
	height    *walk.LineEdit
	triggers  *walk.LineEdit
}

type refreshRateRowWidgets struct {
	container *walk.Composite
	rate      *walk.LineEdit
	triggers  *walk.LineEdit
}

type hdrRowWidgets struct {
	container *walk.Composite
	enabled   bool
	triggers  *walk.LineEdit
}

func showSettingsWindow(cfg AppConfig, onSave func()) {
	resolutionRows = nil
	refreshRateRows = nil
	hdrRows = nil

	Dialog{
		AssignTo: &mainDlg,
		Title:    appName + " Settings",
		MinSize:  Size{Width: 520, Height: 200},
		MaxSize:  Size{Width: 520, Height: 800},
		Layout:   VBox{Margins: Margins{Left: 10, Top: 10, Right: 10, Bottom: 10}, Spacing: 6},
		Children: []Widget{
			GroupBox{
				Title:  "Resolutions",
				Layout: VBox{Spacing: 6, Margins: Margins{Left: 10, Top: 10, Right: 10, Bottom: 10}},
				Children: []Widget{
					Composite{
						AssignTo: &resContainer,
						Layout:   VBox{MarginsZero: true, Spacing: 6},
					},
					Composite{
						Layout: HBox{MarginsZero: true, Spacing: 8},
						Children: []Widget{
							Composite{
								MinSize: Size{Width: 114, Height: 25},
								MaxSize: Size{Width: 114, Height: 25},
								Layout:  HBox{MarginsZero: true},
								Children: []Widget{
									PushButton{
										Text:      "+",
										MinSize:   Size{Width: 20, Height: 25},
										MaxSize:   Size{Width: 20, Height: 25},
										OnClicked: onAddResolution,
									},
									HSpacer{},
								},
							},
							HSpacer{},
						},
					},
				},
			},
			GroupBox{
				Title:  "Refresh Rates",
				Layout: VBox{Spacing: 6, Margins: Margins{Left: 10, Top: 10, Right: 10, Bottom: 10}},
				Children: []Widget{
					Composite{
						AssignTo: &rateContainer,
						Layout:   VBox{MarginsZero: true, Spacing: 6},
					},
					Composite{
						Layout: HBox{MarginsZero: true, Spacing: 8},
						Children: []Widget{
							Composite{
								MinSize: Size{Width: 120, Height: 25},
								MaxSize: Size{Width: 120, Height: 25},
								Layout:  HBox{MarginsZero: true},
								Children: []Widget{
									PushButton{
										Text:      "+",
										MinSize:   Size{Width: 20, Height: 25},
										MaxSize:   Size{Width: 20, Height: 25},
										OnClicked: onAddRefreshRate,
									},
									HSpacer{},
								},
							},
							HSpacer{},
						},
					},
				},
			},
			GroupBox{
				Title:  "HDR",
				Layout: VBox{Spacing: 6, Margins: Margins{Left: 10, Top: 10, Right: 10, Bottom: 10}},
				Children: []Widget{
					Composite{
						AssignTo: &hdrContainer,
						Layout:   VBox{MarginsZero: true, Spacing: 6},
					},
				},
			},
			Composite{
				Layout: HBox{},
				Children: []Widget{
					HSpacer{},
					PushButton{
						Text:    "Save",
						MinSize: Size{Width: 75, Height: 25},
						OnClicked: func() {
							saveCurrentConfig()
							mainDlg.Accept()
							onSave()
						},
					},
					PushButton{
						Text:    "Cancel",
						MinSize: Size{Width: 75, Height: 25},
						OnClicked: func() {
							mainDlg.Cancel()
						},
					},
				},
			},
		},
	}.Create(nil)

	for _, r := range cfg.Resolutions {
		addResolutionRow(r.Resolution.Width, r.Resolution.Height, r.Triggers)
	}
	for _, r := range cfg.RefreshRates {
		addRefreshRateRow(uint32(r.Rate), r.Triggers)
	}
	for _, h := range cfg.HDR {
		addHDRRow(h.Enabled, h.Triggers)
	}

	// Ensure both HDR On and HDR Off rows always exist
	hasOn := false
	hasOff := false
	for _, h := range cfg.HDR {
		if h.Enabled {
			hasOn = true
		} else {
			hasOff = true
		}
	}
	if !hasOn {
		addHDRRow(true, "")
	}
	if !hasOff {
		addHDRRow(false, "")
	}

	mainDlg.Run()
}

func addResolutionRow(width, height uint32, triggers string) {
	row := &resolutionRowWidgets{}
	var removeBtn *walk.PushButton

	builder := NewBuilder(resContainer)
	Composite{
		AssignTo: &row.container,
		Layout:   HBox{MarginsZero: true, Spacing: 8},
		Children: []Widget{
			Composite{
				MinSize: Size{Width: 114, Height: 25},
				MaxSize: Size{Width: 114, Height: 25},
				Layout:  HBox{MarginsZero: true, SpacingZero: true},
				Children: []Widget{
					LineEdit{
						AssignTo: &row.width,
						Text:     fmt.Sprintf("%d", width),
						MinSize:  Size{Width: 45, Height: 25},
						MaxSize:  Size{Width: 45, Height: 25},
						ReadOnly: true,
					},
					Label{Text: " x ", MinSize: Size{Width: 10, Height: 25}, MaxSize: Size{Width: 10, Height: 25}},
					LineEdit{
						AssignTo: &row.height,
						Text:     fmt.Sprintf("%d", height),
						MinSize:  Size{Width: 45, Height: 25},
						MaxSize:  Size{Width: 45, Height: 25},
						ReadOnly: true,
					},
					HSpacer{},
				},
			},
			LineEdit{
				AssignTo: &row.triggers,
				Text:     triggers,
				MinSize:  Size{Width: 300, Height: 25},
			},
			PushButton{
				AssignTo: &removeBtn,
				Text:     "-",
				MinSize:  Size{Width: 20, Height: 25},
				MaxSize:  Size{Width: 20, Height: 25},
			},
			HSpacer{},
		},
	}.Create(builder)

	removeBtn.Clicked().Attach(func() {
		removeResolutionRow(row)
	})

	resolutionRows = append(resolutionRows, row)
	setupPlaceholder(row.triggers, "default,game.exe,app.exe")
	resizeDialog()
}

func removeResolutionRow(row *resolutionRowWidgets) {
	for i, r := range resolutionRows {
		if r == row {
			resolutionRows = append(resolutionRows[:i], resolutionRows[i+1:]...)
			break
		}
	}
	row.container.SetVisible(false)
	row.container.Dispose()
	resizeDialog()
}

func addRefreshRateRow(rate uint32, triggers string) {
	row := &refreshRateRowWidgets{}
	var removeBtn *walk.PushButton

	builder := NewBuilder(rateContainer)
	Composite{
		AssignTo: &row.container,
		Layout:   HBox{MarginsZero: true, Spacing: 8},
		Children: []Widget{
			Composite{
				MinSize: Size{Width: 120, Height: 25},
				MaxSize: Size{Width: 120, Height: 25},
				Layout:  HBox{MarginsZero: true, SpacingZero: true},
				Children: []Widget{
					LineEdit{
						AssignTo: &row.rate,
						Text:     fmt.Sprintf("%d", rate),
						MinSize:  Size{Width: 45, Height: 25},
						MaxSize:  Size{Width: 45, Height: 25},
						ReadOnly: true,
					},
					Label{Text: " Hz", MinSize: Size{Width: 22, Height: 25}, MaxSize: Size{Width: 22, Height: 25}},
					HSpacer{},
				},
			},
			LineEdit{
				AssignTo: &row.triggers,
				Text:     triggers,
				MinSize:  Size{Width: 300, Height: 25},
			},
			PushButton{
				AssignTo: &removeBtn,
				Text:     "-",
				MinSize:  Size{Width: 20, Height: 25},
				MaxSize:  Size{Width: 20, Height: 25},
			},
			HSpacer{},
		},
	}.Create(builder)

	removeBtn.Clicked().Attach(func() {
		removeRefreshRateRow(row)
	})

	refreshRateRows = append(refreshRateRows, row)
	setupPlaceholder(row.triggers, "default,app.exe")
	resizeDialog()
}

func removeRefreshRateRow(row *refreshRateRowWidgets) {
	for i, r := range refreshRateRows {
		if r == row {
			refreshRateRows = append(refreshRateRows[:i], refreshRateRows[i+1:]...)
			break
		}
	}
	row.container.SetVisible(false)
	row.container.Dispose()
	resizeDialog()
}

func addHDRRow(enabled bool, triggers string) {
	row := &hdrRowWidgets{}

	var label string
	if enabled {
		label = "HDR On"
	} else {
		label = "HDR Off"
	}

	builder := NewBuilder(hdrContainer)
	Composite{
		AssignTo: &row.container,
		Layout:   HBox{MarginsZero: true, Spacing: 8},
		Children: []Widget{
			Composite{
				MinSize: Size{Width: 120, Height: 25},
				MaxSize: Size{Width: 120, Height: 25},
				Layout:  HBox{MarginsZero: true, SpacingZero: true},
				Children: []Widget{
					Label{Text: label, MinSize: Size{Width: 50, Height: 25}, MaxSize: Size{Width: 50, Height: 25}},
					HSpacer{},
				},
			},
			LineEdit{
				AssignTo: &row.triggers,
				Text:     triggers,
				MinSize:  Size{Width: 300, Height: 25},
			},
			// invisible spacer matching the "-" button width in other sections
			Composite{
				MinSize: Size{Width: 20, Height: 25},
				MaxSize: Size{Width: 20, Height: 25},
				Layout:  HBox{MarginsZero: true},
			},
			HSpacer{},
		},
	}.Create(builder)

	// store enabled state on the row
	row.enabled = enabled

	hdrRows = append(hdrRows, row)
	setupPlaceholder(row.triggers, "default,game.exe,app.exe")
	resizeDialog()
}

func onAddResolution() {
	available := displayManager.GetAvailableResolutions()
	existing := make(map[string]bool)
	for _, row := range resolutionRows {
		existing[row.width.Text()+"x"+row.height.Text()] = true
	}

	var options []string
	resMap := make(map[string]displayManager.Resolution)
	for _, res := range available {
		key := fmt.Sprintf("%dx%d", res.Width, res.Height)
		if !existing[key] {
			label := fmt.Sprintf("%dx%d [%s]", res.Width, res.Height, aspectRatio(res.Width, res.Height))
			options = append(options, label)
			resMap[label] = res
		}
	}
	sort.Slice(options, func(i, j int) bool { return options[i] > options[j] })

	if len(options) == 0 {
		walk.MsgBox(mainDlg, "Info", "All available resolutions are already added.", walk.MsgBoxIconInformation)
		return
	}

	var dlg *walk.Dialog
	var combo *walk.ComboBox
	Dialog{
		AssignTo: &dlg,
		Title:    "Add Resolution",
		MinSize:  Size{Width: 250, Height: 100},
		Layout:   VBox{},
		Children: []Widget{
			ComboBox{AssignTo: &combo, Model: options},
			Composite{
				Layout: HBox{},
				Children: []Widget{
					HSpacer{},
					PushButton{Text: "Add", OnClicked: func() {
						if combo.CurrentIndex() >= 0 {
							res := resMap[options[combo.CurrentIndex()]]
							addResolutionRow(res.Width, res.Height, "")
							dlg.Accept()
						}
					}},
					PushButton{Text: "Cancel", OnClicked: func() { dlg.Cancel() }},
				},
			},
		},
	}.Run(mainDlg)
}

func onAddRefreshRate() {
	available := displayManager.GetAvailableRefreshRates()
	existing := make(map[uint32]bool)
	for _, row := range refreshRateRows {
		var rate uint32
		fmt.Sscanf(row.rate.Text(), "%d", &rate)
		existing[rate] = true
	}

	var options []string
	rateMap := make(map[string]displayManager.RefreshRate)
	for _, rate := range available {
		if !existing[uint32(rate)] {
			label := fmt.Sprintf("%d Hz", rate)
			options = append(options, label)
			rateMap[label] = rate
		}
	}
	sort.Slice(options, func(i, j int) bool { return options[i] > options[j] })

	if len(options) == 0 {
		walk.MsgBox(mainDlg, "Info", "All available refresh rates are already added.", walk.MsgBoxIconInformation)
		return
	}

	var dlg *walk.Dialog
	var combo *walk.ComboBox
	Dialog{
		AssignTo: &dlg,
		Title:    "Add Refresh Rate",
		MinSize:  Size{Width: 200, Height: 100},
		Layout:   VBox{},
		Children: []Widget{
			ComboBox{AssignTo: &combo, Model: options},
			Composite{
				Layout: HBox{},
				Children: []Widget{
					HSpacer{},
					PushButton{Text: "Add", OnClicked: func() {
						if combo.CurrentIndex() >= 0 {
							rate := rateMap[options[combo.CurrentIndex()]]
							addRefreshRateRow(uint32(rate), "")
							dlg.Accept()
						}
					}},
					PushButton{Text: "Cancel", OnClicked: func() { dlg.Cancel() }},
				},
			},
		},
	}.Run(mainDlg)
}

func saveCurrentConfig() {
	var resolutions []ResolutionConfig
	var rates []RefreshRateConfig
	var hdrEntries []HDRConfig

	for _, row := range resolutionRows {
		var w, h uint32
		fmt.Sscanf(row.width.Text(), "%d", &w)
		fmt.Sscanf(row.height.Text(), "%d", &h)
		if w > 0 && h > 0 {
			resolutions = append(resolutions, ResolutionConfig{
				Resolution: displayManager.Resolution{Width: w, Height: h},
				Triggers:   normalizeTriggers(triggerText(row.triggers)),
			})
		}
	}
	for _, row := range refreshRateRows {
		var rate uint32
		fmt.Sscanf(row.rate.Text(), "%d", &rate)
		if rate > 0 {
			rates = append(rates, RefreshRateConfig{
				Rate:     displayManager.RefreshRate(rate),
				Triggers: normalizeTriggers(triggerText(row.triggers)),
			})
		}
	}
	for _, row := range hdrRows {
		hdrEntries = append(hdrEntries, HDRConfig{
			Enabled:  row.enabled,
			Triggers: normalizeTriggers(triggerText(row.triggers)),
		})
	}
	saveConfig(configPath(), resolutions, rates, hdrEntries)
}

// normalizeTriggers strips spaces around commas: "default, game.exe" -> "default,game.exe"
func normalizeTriggers(s string) string {
	parts := strings.Split(s, ",")
	for i, p := range parts {
		parts[i] = strings.TrimSpace(p)
	}
	return strings.Join(parts, ",")
}

func saveConfig(path string, resolutions []ResolutionConfig, rates []RefreshRateConfig, hdrEntries []HDRConfig) error {
	// ensure parent directory exists
	if dir := filepath.Dir(path); dir != "." {
		os.MkdirAll(dir, 0755)
	}

	var sb strings.Builder
	sb.WriteString("; UltraRes Configuration\n")
	sb.WriteString(";\n")
	sb.WriteString("; Format: resolution = trigger1.exe,trigger2.exe\n")
	sb.WriteString("; Use 'default' for the resolution/rate to revert to when no triggers are running\n")
	sb.WriteString("; Leave empty for manual-only switching\n\n")

	sb.WriteString("[Resolutions]\n")
	for _, r := range resolutions {
		line := fmt.Sprintf("%dx%d", r.Resolution.Width, r.Resolution.Height)
		if r.Triggers != "" {
			line += " = " + r.Triggers
		}
		sb.WriteString(line + "\n")
	}
	sb.WriteString("\n[RefreshRates]\n")
	for _, r := range rates {
		line := fmt.Sprintf("%d", r.Rate)
		if r.Triggers != "" {
			line += " = " + r.Triggers
		}
		sb.WriteString(line + "\n")
	}
	sb.WriteString("\n[HDR]\n")
	for _, h := range hdrEntries {
		var label string
		if h.Enabled {
			label = "on"
		} else {
			label = "off"
		}
		if h.Triggers != "" {
			label += " = " + h.Triggers
		}
		sb.WriteString(label + "\n")
	}
	return os.WriteFile(path, []byte(sb.String()), 0644)
}

func restartApp() {
	// Release the single-instance mutex so the new process can start
	if instanceMutex != 0 {
		syscall.CloseHandle(syscall.Handle(instanceMutex))
	}
	exe, _ := os.Executable()
	cmd := exec.Command(exe)
	cmd.Start()
	os.Exit(0)
}

func resizeDialog() {
	if mainDlg == nil {
		return
	}
	rowHeight := 31
	baseHeight := 250
	resHeight := len(resolutionRows) * rowHeight
	rateHeight := len(refreshRateRows) * rowHeight
	hdrHeight := len(hdrRows) * rowHeight
	newHeight := baseHeight + resHeight + rateHeight + hdrHeight
	if newHeight < 200 {
		newHeight = 200
	}
	bounds := mainDlg.Bounds()
	bounds.Height = newHeight
	mainDlg.SetBounds(bounds)
}
