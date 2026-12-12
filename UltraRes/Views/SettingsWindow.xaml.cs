using System.Windows;
using System.Windows.Controls;
using Wpf.Ui.Controls;
using UltraRes.Controls;
using UltraRes.Models;
using UltraRes.Services;

namespace UltraRes.Views;

public partial class SettingsWindow : FluentWindow
{
    public AppConfig? ResultConfig { get; private set; }
    private readonly AppConfig _config;

    public SettingsWindow(AppConfig config)
    {
        _config = config;
        InitializeComponent();
        Wpf.Ui.Appearance.SystemThemeWatcher.Watch(this);
        BuildRows();
    }

    private void BuildRows()
    {
        ResolutionPanel.Children.Clear();
        foreach (var r in _config.Resolutions)
            AddResolutionRow(r.Width, r.Height, r.Triggers);
        AddPlusButton(ResolutionPanel, AddResolution_Click);

        RefreshRatePanel.Children.Clear();
        foreach (var r in _config.RefreshRates)
            AddRefreshRateRow(r.Rate, r.Triggers);
        AddPlusButton(RefreshRatePanel, AddRefreshRate_Click);

        HdrPanel.Children.Clear();
        string hdrOnTriggers = "", hdrOffTriggers = "";
        foreach (var h in _config.Hdr)
        {
            if (h.Enabled) hdrOnTriggers = h.Triggers;
            else hdrOffTriggers = h.Triggers;
        }
        AddHdrRow(true, hdrOnTriggers);
        AddHdrRow(false, hdrOffTriggers);

        ColorProfilePanel.Children.Clear();
        foreach (var cp in _config.ColorProfiles)
            AddColorProfileRow(cp.ProfileName, cp.Triggers);
        AddPlusButton(ColorProfilePanel, AddColorProfile_Click);

        ScalingOverlayPanel.Children.Clear();
        foreach (var sp in _config.ScalingOverlay)
            AddScalingOverlayRow(sp.Mode, sp.Factor, sp.SharpenPercent, sp.Triggers);
        AddPlusButton(ScalingOverlayPanel, AddScalingOverlay_Click);
    }

    // ── Row builders ──

    private void AddResolutionRow(uint w, uint h, string triggers)
    {
        var label = $"{w}x{h} [{DisplayManager.AspectRatio(w, h)}]";
        var row = MakeRow(label, triggers, 150, ResolutionPanel);
        var btn = MakeRemoveButton();
        btn.Click += (_, _) => { ResolutionPanel.Children.Remove(row); };
        ((Grid)row).Children.Add(btn);
        Grid.SetColumn(btn, 2);
        InsertBeforePlusButton(ResolutionPanel, row);
    }

    private void AddRefreshRateRow(uint rate, string triggers)
    {
        var row = MakeRow($"{rate} Hz", triggers, 150, RefreshRatePanel);
        var btn = MakeRemoveButton();
        btn.Click += (_, _) => { RefreshRatePanel.Children.Remove(row); };
        ((Grid)row).Children.Add(btn);
        Grid.SetColumn(btn, 2);
        InsertBeforePlusButton(RefreshRatePanel, row);
    }

    private void AddHdrRow(bool enabled, string triggers)
    {
        var row = MakeRow(enabled ? "HDR On" : "HDR Off", triggers, 150, HdrPanel);
        HdrPanel.Children.Add(row);
    }

    private void AddColorProfileRow(string profileName, string triggers)
    {
        var row = MakeRow(profileName, triggers, 200, ColorProfilePanel);
        var btn = MakeRemoveButton();
        btn.Click += (_, _) => { ColorProfilePanel.Children.Remove(row); };
        ((Grid)row).Children.Add(btn);
        Grid.SetColumn(btn, 2);
        InsertBeforePlusButton(ColorProfilePanel, row);
    }

    private void AddScalingOverlayRow(ScalingMode mode, ScalingFactor factor, int sharpen, string triggers)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });  // Mode
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });      // Factor + Sharpen inline
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Triggers
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });      // Remove

        // Column 0: Mode ComboBox
        var modeCombo = new System.Windows.Controls.ComboBox
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
        };
        modeCombo.Items.Add(new ComboBoxItem { Content = "Downscale", Tag = ScalingMode.Downscale });
        modeCombo.Items.Add(new ComboBoxItem { Content = "FSR 1.0", Tag = ScalingMode.Fsr1 });
        modeCombo.Items.Add(new ComboBoxItem { Content = "Lanczos Upscale", Tag = ScalingMode.LanczosUpscale });
        modeCombo.Items.Add(new ComboBoxItem { Content = "Pixel-Perfect", Tag = ScalingMode.PixelPerfect });
        modeCombo.SelectedIndex = (int)mode;
        grid.Children.Add(modeCombo);
        Grid.SetColumn(modeCombo, 0);

        // Column 1: Factor ComboBox + Sharpen inline (horizontal)
        var factorAndSharpenStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var factorCombo = new System.Windows.Controls.ComboBox
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 4, 0),
        };
        // All expressed as area multipliers, ordered lowest to highest
        factorCombo.Items.Add(new ComboBoxItem { Content = "1.78x area", Tag = ScalingFactor.Area178x });
        factorCombo.Items.Add(new ComboBoxItem { Content = "2.25x area", Tag = ScalingFactor.Area225x });
        factorCombo.Items.Add(new ComboBoxItem { Content = "4.0x area", Tag = ScalingFactor.Area400x });
        factorCombo.SelectedIndex = (int)factor;
        factorAndSharpenStack.Children.Add(factorCombo);

        // Sharpen (label + slider + value) inline next to factor
        var sharpenPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 4, 0),
        };
        var sharpenLabelText = new System.Windows.Controls.TextBlock
        {
            Text = "Sharpen",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
            FontSize = 11,
            Opacity = 0.7,
        };
        var slider = new System.Windows.Controls.Slider
        {
            Minimum = 0,
            Maximum = 100,
            Value = sharpen,
            Width = 60,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var sharpenValueLabel = new System.Windows.Controls.TextBlock
        {
            Text = sharpen.ToString(),
            Width = 24,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 0, 0),
            FontSize = 11,
        };
        slider.ValueChanged += (_, args) =>
        {
            sharpenValueLabel.Text = ((int)args.NewValue).ToString();
        };
        sharpenPanel.Children.Add(sharpenLabelText);
        sharpenPanel.Children.Add(slider);
        sharpenPanel.Children.Add(sharpenValueLabel);
        factorAndSharpenStack.Children.Add(sharpenPanel);

        grid.Children.Add(factorAndSharpenStack);
        Grid.SetColumn(factorAndSharpenStack, 1);

        // Column 2: ChipTextBox for triggers
        var chipBox = new ChipTextBox
        {
            Margin = new Thickness(4, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Suggestions = ProcessWatcher.RunningProcessNames,
        };
        chipBox.Text = triggers;
        chipBox.ChipAdded += addedText =>
        {
            foreach (UIElement child in ScalingOverlayPanel.Children)
            {
                if (child is Grid g)
                {
                    foreach (UIElement gc in g.Children)
                    {
                        if (gc is ChipTextBox other && other != chipBox)
                            other.RemoveChipByText(addedText);
                    }
                }
            }
        };
        grid.Children.Add(chipBox);
        Grid.SetColumn(chipBox, 2);

        // Column 3: Remove button
        var removeBtn = MakeRemoveButton();
        removeBtn.Click += (_, _) => { ScalingOverlayPanel.Children.Remove(grid); };
        grid.Children.Add(removeBtn);
        Grid.SetColumn(removeBtn, 3);

        // Apply initial visibility based on mode
        ApplyScalingModeVisibility(mode, factorCombo, sharpenPanel);

        // Wire mode selection change to toggle visibility
        modeCombo.SelectionChanged += (_, _) =>
        {
            if (modeCombo.SelectedItem is ComboBoxItem item && item.Tag is ScalingMode selectedMode)
                ApplyScalingModeVisibility(selectedMode, factorCombo, sharpenPanel);
        };

        // Tag the grid as scaling overlay row for save parsing
        grid.Tag = "ScalingOverlay";

        InsertBeforePlusButton(ScalingOverlayPanel, grid);
    }

    private static void ApplyScalingModeVisibility(ScalingMode mode, System.Windows.Controls.ComboBox factorCombo, StackPanel sharpenPanel)
    {
        // The factor is how far the game's render size is from native: above it
        // for downscale, below it for the upscale modes
        switch (mode)
        {
            case ScalingMode.Downscale:
            case ScalingMode.Fsr1:
            case ScalingMode.LanczosUpscale:
                factorCombo.Visibility = Visibility.Visible;
                sharpenPanel.Visibility = Visibility.Visible;
                break;
            case ScalingMode.PixelPerfect:
                factorCombo.Visibility = Visibility.Collapsed;
                sharpenPanel.Visibility = Visibility.Collapsed;
                break;
        }
    }

    // ── Helpers ──

    private static Grid MakeRow(string label, string triggers, int labelWidth, StackPanel groupPanel)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelWidth) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tb = new System.Windows.Controls.TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        grid.Children.Add(tb);
        Grid.SetColumn(tb, 0);

        var chipBox = new ChipTextBox
        {
            Margin = new Thickness(8, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Suggestions = ProcessWatcher.RunningProcessNames,
        };
        chipBox.Text = triggers;

        // When a chip is added, remove it from all other rows in the same group
        chipBox.ChipAdded += addedText =>
        {
            foreach (UIElement child in groupPanel.Children)
            {
                if (child is Grid g)
                {
                    foreach (UIElement gc in g.Children)
                    {
                        if (gc is ChipTextBox other && other != chipBox)
                            other.RemoveChipByText(addedText);
                    }
                }
            }
        };

        grid.Children.Add(chipBox);
        Grid.SetColumn(chipBox, 1);

        grid.Tag = label; // store label for parsing later
        return grid;
    }

    private static Wpf.Ui.Controls.Button MakeRemoveButton()
    {
        return new Wpf.Ui.Controls.Button
        {
            Content = "−",
            Width = 32,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static void AddPlusButton(StackPanel panel, RoutedEventHandler handler)
    {
        var btn = new Wpf.Ui.Controls.Button { Content = "+", Margin = new Thickness(0, 4, 0, 0) };
        btn.Click += handler;
        panel.Children.Add(btn);
    }

    private static void InsertBeforePlusButton(StackPanel panel, UIElement row)
    {
        int idx = panel.Children.Count > 0 ? panel.Children.Count - 1 : 0;
        if (panel.Children.Count > 0 && panel.Children[^1] is Wpf.Ui.Controls.Button)
            panel.Children.Insert(idx, row);
        else
            panel.Children.Add(row);
    }

    private static string GetTriggers(Grid row)
    {
        foreach (UIElement child in row.Children)
        {
            if (child is ChipTextBox chip)
                return chip.Text;
        }
        return "";
    }

    // ── Add buttons ──

    private void AddResolution_Click(object sender, RoutedEventArgs e)
    {
        var available = DisplayManager.GetAvailableResolutions();
        var existing = new HashSet<string>();
        foreach (UIElement child in ResolutionPanel.Children)
        {
            if (child is Grid g && g.Tag is string lbl)
                existing.Add(lbl.Split('[')[0].Trim());
        }
        var options = available
            .Where(r => !existing.Contains($"{r.Width}x{r.Height}"))
            .OrderByDescending(r => r.Width * r.Height)
            .ToList();
        if (options.Count == 0) return;

        var picker = new PickerWindow("Add Resolution",
            options.Select(r => $"{r.Width}x{r.Height} [{DisplayManager.AspectRatio(r.Width, r.Height)}]").ToList());
        picker.Owner = this;
        if (picker.ShowDialog() == true && picker.SelectedIndex >= 0)
        {
            var res = options[picker.SelectedIndex];
            AddResolutionRow(res.Width, res.Height, "");
        }
    }

    private void AddRefreshRate_Click(object sender, RoutedEventArgs e)
    {
        var available = DisplayManager.GetAvailableRefreshRates();
        var existing = new HashSet<uint>();
        foreach (UIElement child in RefreshRatePanel.Children)
        {
            if (child is Grid g && g.Tag is string lbl && uint.TryParse(lbl.Split(' ')[0], out var r))
                existing.Add(r);
        }
        var options = available.Where(r => !existing.Contains(r)).OrderByDescending(r => r).ToList();
        if (options.Count == 0) return;

        var picker = new PickerWindow("Add Refresh Rate",
            options.Select(r => $"{r} Hz").ToList());
        picker.Owner = this;
        if (picker.ShowDialog() == true && picker.SelectedIndex >= 0)
            AddRefreshRateRow(options[picker.SelectedIndex], "");
    }

    private void AddColorProfile_Click(object sender, RoutedEventArgs e)
    {
        var available = DisplayManager.GetInstalledColorProfiles();
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (UIElement child in ColorProfilePanel.Children)
        {
            if (child is Grid g && g.Tag is string lbl)
                existing.Add(lbl);
        }
        var options = available.Where(p => !existing.Contains(p)).ToList();
        if (options.Count == 0) return;

        var picker = new PickerWindow("Add Color Profile", options);
        picker.Owner = this;
        if (picker.ShowDialog() == true && picker.SelectedIndex >= 0)
            AddColorProfileRow(options[picker.SelectedIndex], "");
    }

    private void AddScalingOverlay_Click(object sender, RoutedEventArgs e)
    {
        AddScalingOverlayRow(ScalingMode.Downscale, ScalingFactor.Area225x, 50, "");
    }

    // ── Save / Cancel ──

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var cfg = new AppConfig();

        foreach (UIElement child in ResolutionPanel.Children)
        {
            if (child is Grid g && g.Tag is string lbl && lbl.Contains('x'))
            {
                var parts = lbl.Split('[')[0].Trim().Split('x');
                if (parts.Length == 2 && uint.TryParse(parts[0], out var w) && uint.TryParse(parts[1], out var h))
                    cfg.Resolutions.Add(new ResolutionConfig { Width = w, Height = h, Triggers = ConfigService.NormalizeTriggers(GetTriggers(g)) });
            }
        }

        foreach (UIElement child in RefreshRatePanel.Children)
        {
            if (child is Grid g && g.Tag is string lbl && uint.TryParse(lbl.Split(' ')[0], out var rate))
                cfg.RefreshRates.Add(new RefreshRateConfig { Rate = rate, Triggers = ConfigService.NormalizeTriggers(GetTriggers(g)) });
        }

        int hdrIdx = 0;
        foreach (UIElement child in HdrPanel.Children)
        {
            if (child is Grid g)
            {
                cfg.Hdr.Add(new HdrConfig { Enabled = hdrIdx == 0, Triggers = ConfigService.NormalizeTriggers(GetTriggers(g)) });
                hdrIdx++;
            }
        }

        foreach (UIElement child in ColorProfilePanel.Children)
        {
            if (child is Grid g && g.Tag is string profileName && !string.IsNullOrEmpty(profileName) && !profileName.Contains('x'))
                cfg.ColorProfiles.Add(new ColorProfileConfig { ProfileName = profileName, Triggers = ConfigService.NormalizeTriggers(GetTriggers(g)) });
        }

        // Read scaling overlay rows
        foreach (UIElement child in ScalingOverlayPanel.Children)
        {
            if (child is Grid g && g.Tag is string tag && tag == "ScalingOverlay")
            {
                var profile = ReadScalingOverlayRow(g);
                if (profile != null)
                    cfg.ScalingOverlay.Add(profile);
            }
        }

        // Validate trigger uniqueness across scaling profiles
        var duplicates = ConfigService.ValidateScalingTriggers(cfg.ScalingOverlay);
        if (duplicates.Count > 0)
        {
            HighlightDuplicateScalingTriggers(duplicates);
            System.Windows.MessageBox.Show(
                $"Duplicate scaling triggers found: {string.Join(", ", duplicates)}\nEach trigger can only be assigned to one scaling profile.",
                "Validation Error",
                System.Windows.MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        ResultConfig = cfg;
        DialogResult = true;
        Close();
    }

    private static ScalingProfileConfig? ReadScalingOverlayRow(Grid row)
    {
        ScalingMode mode = ScalingMode.Downscale;
        ScalingFactor factor = ScalingFactor.Area225x;
        int sharpen = 50;
        string triggers = "";

        foreach (UIElement child in row.Children)
        {
            int col = Grid.GetColumn(child);

            if (col == 0 && child is System.Windows.Controls.ComboBox modeCombo
                && modeCombo.SelectedItem is ComboBoxItem modeItem
                && modeItem.Tag is ScalingMode m)
            {
                mode = m;
            }
            else if (col == 1 && child is StackPanel factorStack)
            {
                // Column 1: StackPanel with factor combo + sharpen panel
                foreach (UIElement stackChild in factorStack.Children)
                {
                    if (stackChild is System.Windows.Controls.ComboBox combo
                        && combo.SelectedItem is ComboBoxItem factorItem
                        && factorItem.Tag is ScalingFactor f)
                    {
                        factor = f;
                    }
                    else if (stackChild is StackPanel sharpenPanel)
                    {
                        foreach (UIElement spChild in sharpenPanel.Children)
                        {
                            if (spChild is System.Windows.Controls.Slider slider)
                                sharpen = (int)slider.Value;
                        }
                    }
                }
            }
            else if (child is ChipTextBox chip)
            {
                triggers = ConfigService.NormalizeTriggers(chip.Text);
            }
        }

        return new ScalingProfileConfig
        {
            Mode = mode,
            Factor = factor,
            SharpenPercent = sharpen,
            Triggers = triggers
        };
    }

    private void HighlightDuplicateScalingTriggers(List<string> duplicates)
    {
        var dupSet = new HashSet<string>(duplicates, StringComparer.OrdinalIgnoreCase);
        foreach (UIElement child in ScalingOverlayPanel.Children)
        {
            if (child is Grid g && g.Tag is string tag && tag == "ScalingOverlay")
            {
                foreach (UIElement gc in g.Children)
                {
                    if (gc is ChipTextBox chip)
                    {
                        var chipTriggers = chip.Text.Split(',', StringSplitOptions.TrimEntries);
                        bool hasDup = chipTriggers.Any(t => dupSet.Contains(t));
                        chip.BorderBrush = hasDup
                            ? System.Windows.Media.Brushes.Red
                            : null;
                    }
                }
            }
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}
