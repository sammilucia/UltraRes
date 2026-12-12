using System.Drawing;
using UltraRes.Models;
using UltraRes.Views;
using WinForms = System.Windows.Forms;

namespace UltraRes.Services;

public class NotifyIconManager : IDisposable
{
    private const string AppName = "UltraRes";
    private const string AppVersion = "v1.0.0_rc2";

    private static bool _isDarkMode;

    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.Timer? _displayTimer;
    private AppConfig _config = new();

    private DisplayManager.Resolution _currentRes;
    private uint _currentRate;
    private bool _currentHdr;
    private string? _currentColorProfile;

    // Task 13.2: Overlay status tracking
    private string _overlayStatusText = "Scaling Overlay: Idle";

    public void Initialize(AppConfig config)
    {
        _config = config;

        // Detect dark mode
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("AppsUseLightTheme");
            _isDarkMode = val is int light && light == 0;
        }
        catch { _isDarkMode = false; }

        _trayIcon = new WinForms.NotifyIcon
        {
            Text = $"{AppName} {AppVersion}",
            Visible = true,
        };

        // Load icon from embedded resource
        var asm = typeof(NotifyIconManager).Assembly;
        var stream = asm.GetManifestResourceStream("UltraRes.Assets.icon.ico");
        if (stream != null)
            _trayIcon.Icon = new System.Drawing.Icon(stream);

        // Double-click opens settings
        _trayIcon.DoubleClick += (_, _) => ShowSettingsWindow();

        // Read initial display state
        var di = DisplayManager.GetCurrentDisplay();
        if (di.HasValue)
        {
            _currentRes = di.Value.Resolution;
            _currentRate = di.Value.RefreshRate;
        }
        _currentHdr = DisplayManager.IsHdrEnabled() ?? false;
        _currentColorProfile = DisplayManager.GetCurrentColorProfile();

        BuildContextMenu();

        // ProcessWatcher now handles its own timing via WMI events or internal fallback timer.
        // No _pollTimer needed here.

        _displayTimer = new WinForms.Timer { Interval = 2000 };
        _displayTimer.Tick += (_, _) => PollDisplayState();
        _displayTimer.Start();

        App.Watcher.DisplayChanged += changes =>
        {
            var di = DisplayManager.GetCurrentDisplay();
            if (di.HasValue)
            {
                _currentRes = di.Value.Resolution;
                _currentRate = di.Value.RefreshRate;
            }
            BuildContextMenu();
            if (changes.Count > 0)
                OsdWindow.Show(changes);
        };
        App.Watcher.HdrChanged += hdr =>
        {
            _currentHdr = hdr;
            BuildContextMenu();
        };
        App.Watcher.ColorProfileChanged += cp =>
        {
            _currentColorProfile = cp;
            BuildContextMenu();
        };

        // Task 13.2: Subscribe to overlay lifecycle events
        if (App.OverlayManager is not null)
        {
            App.OverlayManager.StatusChanged += OnOverlayStatusChanged;
            App.OverlayManager.ErrorOccurred += OnOverlayError;
        }
    }

    private static string NormProfileName(string? s)
        => string.IsNullOrEmpty(s) ? "" : System.IO.Path.GetFileName(s).Trim();

    private void RefreshDisplayState()
    {
        var di = DisplayManager.GetCurrentDisplay();
        if (di.HasValue)
        {
            _currentRes = di.Value.Resolution;
            _currentRate = di.Value.RefreshRate;
        }
        BuildContextMenu();
    }

    // Task 13.2: Overlay event handlers
    private void OnOverlayStatusChanged(string status)
    {
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            UpdateOverlayStatusText();
            BuildContextMenu();
        });
    }

    private void OnOverlayError(string error)
    {
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            _overlayStatusText = $"Scaling Overlay: Error — {error}";
            BuildContextMenu();
        });
    }

    private void UpdateOverlayStatusText()
    {
        var mgr = App.OverlayManager;
        if (mgr is null || !mgr.IsOverlayActive || mgr.ActiveProfile is null)
        {
            _overlayStatusText = "Scaling Overlay: Idle";
            return;
        }

        var profile = mgr.ActiveProfile;
        var mode = profile.Mode.ToString();
        var factor = profile.Mode != Models.ScalingMode.PixelPerfect
            ? $" {ScalingMath.GetScalingFactorLabel(profile.Factor)}"
            : "";
        var triggers = string.IsNullOrEmpty(profile.Triggers) ? "" : $" → {profile.Triggers}";
        _overlayStatusText = $"Scaling: {mode}{factor}{triggers}";
    }

    private void BuildContextMenu()
    {
        var menu = new WinForms.ContextMenuStrip();
        menu.ShowImageMargin = false;
        menu.ShowCheckMargin = true;
        if (_isDarkMode)
            menu.Renderer = new DarkMenuRenderer();

        // ── Resolutions ──
        foreach (var r in _config.Resolutions)
        {
            var label = $"{r.Width}x{r.Height} [{DisplayManager.AspectRatio(r.Width, r.Height)}]";
            if (!string.IsNullOrEmpty(r.Triggers)) label += $"   ({r.Triggers})";
            var item = new WinForms.ToolStripMenuItem(label)
            {
                Checked = r.Width == _currentRes.Width && r.Height == _currentRes.Height,
            };
            var res = new DisplayManager.Resolution(r.Width, r.Height);
            item.Click += (_, _) =>
            {
                DisplayManager.ChangeResolution(res);
                RefreshDisplayState();
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(new WinForms.ToolStripSeparator());

        // ── Refresh Rates ──
        foreach (var r in _config.RefreshRates)
        {
            var label = $"{r.Rate} Hz";
            if (!string.IsNullOrEmpty(r.Triggers)) label += $"   ({r.Triggers})";
            var item = new WinForms.ToolStripMenuItem(label)
            {
                Checked = r.Rate == _currentRate,
            };
            var rate = r.Rate;
            item.Click += (_, _) =>
            {
                DisplayManager.ChangeRefreshRate(rate);
                RefreshDisplayState();
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(new WinForms.ToolStripSeparator());

        // ── HDR ──
        foreach (var h in _config.Hdr)
        {
            var label = h.Enabled ? "HDR On" : "HDR Off";
            if (!string.IsNullOrEmpty(h.Triggers)) label += $"   ({h.Triggers})";
            var item = new WinForms.ToolStripMenuItem(label)
            {
                Checked = h.Enabled == _currentHdr,
            };
            var enable = h.Enabled;
            item.Click += (_, _) =>
            {
                DisplayManager.SetHdr(enable);
                _currentHdr = enable;
                BuildContextMenu();
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(new WinForms.ToolStripSeparator());

        // ── Color Profiles ──
        var currentNorm = NormProfileName(_currentColorProfile);
        foreach (var cp in _config.ColorProfiles)
        {
            var label = cp.ProfileName;
            if (!string.IsNullOrEmpty(cp.Triggers)) label += $"   ({cp.Triggers})";
            var item = new WinForms.ToolStripMenuItem(label)
            {
                Checked = string.Equals(NormProfileName(cp.ProfileName), currentNorm, StringComparison.OrdinalIgnoreCase),
            };
            var profile = cp.ProfileName;
            item.Click += (_, _) =>
            {
                DisplayManager.SetColorProfile(profile);
                _currentColorProfile = profile;
                BuildContextMenu();
            };
            menu.Items.Add(item);
        }

        if (_config.ColorProfiles.Count > 0)
            menu.Items.Add(new WinForms.ToolStripSeparator());

        // ── Scaling Overlay (Task 13.2) ──
        var overlayItem = new WinForms.ToolStripMenuItem(_overlayStatusText)
        {
            Enabled = false // Informational only, not clickable
        };
        menu.Items.Add(overlayItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());

        // ── Settings / About / Exit ──
        var settingsItem = new WinForms.ToolStripMenuItem("Settings...");
        settingsItem.Click += (_, _) => ShowSettingsWindow();
        menu.Items.Add(settingsItem);

        var aboutItem = new WinForms.ToolStripMenuItem("About");
        aboutItem.Click += (_, _) => ShowAboutWindow();
        menu.Items.Add(aboutItem);

        menu.Items.Add(new WinForms.ToolStripSeparator());

        var exitItem = new WinForms.ToolStripMenuItem("Exit");
        exitItem.Click += (_, _) =>
        {
            Dispose();
            System.Windows.Application.Current?.Shutdown();
        };
        menu.Items.Add(exitItem);

        if (_trayIcon != null)
            _trayIcon.ContextMenuStrip = menu;
    }

    private SettingsWindow? _settingsWindow;

    private void ShowSettingsWindow()
    {
        // Single-instance: if already open, just activate it
        if (_settingsWindow is { IsLoaded: true })
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_config);
        if (_settingsWindow.ShowDialog() == true && _settingsWindow.ResultConfig != null)
        {
            _config = _settingsWindow.ResultConfig;
            App.Config = _config;
            ConfigService.Save(App.ConfigPath, _config);
            App.Watcher.UpdateConfig(_config);
            BuildContextMenu();
        }
        _settingsWindow = null;
    }

    private void ShowAboutWindow()
    {
        var win = new AboutWindow();
        win.ShowDialog();
    }

    private void PollDisplayState()
    {
        var di = DisplayManager.GetCurrentDisplay();
        if (di.HasValue)
        {
            bool changed = false;
            if (di.Value.Resolution.Width != _currentRes.Width ||
                di.Value.Resolution.Height != _currentRes.Height)
            {
                _currentRes = di.Value.Resolution;
                changed = true;
            }
            if (di.Value.RefreshRate != _currentRate)
            {
                _currentRate = di.Value.RefreshRate;
                changed = true;
            }

            // HDR state is managed by the ProcessWatcher events — don't poll it here
            // to avoid overwriting the watcher's desired state before Windows catches up.

            var cp = DisplayManager.GetCurrentColorProfile();
            if (!string.Equals(NormProfileName(cp), NormProfileName(_currentColorProfile), StringComparison.OrdinalIgnoreCase))
            {
                _currentColorProfile = cp;
                changed = true;
            }

            if (changed)
                BuildContextMenu();
        }
    }

    public void Dispose()
    {
        _displayTimer?.Stop();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
    }
}

/// <summary>
/// Custom renderer that paints ContextMenuStrip in dark colors matching Windows 11 dark theme.
/// </summary>
file class DarkMenuRenderer : WinForms.ToolStripProfessionalRenderer
{
    private static readonly Color BgColor = Color.FromArgb(44, 44, 44);
    private static readonly Color FgColor = Color.FromArgb(240, 240, 240);
    private static readonly Color HighlightBg = Color.FromArgb(65, 65, 65);
    private static readonly Color SepColor = Color.FromArgb(70, 70, 70);
    private static readonly Color CheckColor = Color.FromArgb(200, 200, 200);
    private static readonly Color BorderColor = Color.FromArgb(60, 60, 60);

    public DarkMenuRenderer() : base(new DarkColorTable()) { }

    protected override void OnRenderToolStripBackground(WinForms.ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(BgColor);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(WinForms.ToolStripRenderEventArgs e)
    {
        using var pen = new Pen(BorderColor);
        var r = e.AffectedBounds;
        e.Graphics.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
    }

    protected override void OnRenderMenuItemBackground(WinForms.ToolStripItemRenderEventArgs e)
    {
        var rc = new Rectangle(Point.Empty, e.Item.Size);
        var color = e.Item.Selected && e.Item.Enabled ? HighlightBg : BgColor;
        using var brush = new SolidBrush(color);
        e.Graphics.FillRectangle(brush, rc);
    }

    protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? FgColor : Color.FromArgb(120, 120, 120);
        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(WinForms.ToolStripSeparatorRenderEventArgs e)
    {
        var bounds = e.Item.Bounds;
        int y = bounds.Height / 2;
        using var pen = new Pen(SepColor);
        e.Graphics.DrawLine(pen, 4, y, e.Item.Width - 4, y);
    }

    protected override void OnRenderItemCheck(WinForms.ToolStripItemImageRenderEventArgs e)
    {
        var rect = e.ImageRectangle;
        // Draw a simple checkmark
        using var pen = new Pen(CheckColor, 2f);
        int cx = rect.X + rect.Width / 2 - 1;
        int cy = rect.Y + rect.Height / 2;
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        e.Graphics.DrawLines(pen, new Point[]
        {
            new(cx - 4, cy),
            new(cx - 1, cy + 3),
            new(cx + 5, cy - 4),
        });
    }

    private class DarkColorTable : WinForms.ProfessionalColorTable
    {
        public override Color MenuBorder => BorderColor;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => HighlightBg;
        public override Color MenuItemSelectedGradientBegin => HighlightBg;
        public override Color MenuItemSelectedGradientEnd => HighlightBg;
        public override Color MenuStripGradientBegin => BgColor;
        public override Color MenuStripGradientEnd => BgColor;
        public override Color ToolStripDropDownBackground => BgColor;
        public override Color ImageMarginGradientBegin => BgColor;
        public override Color ImageMarginGradientMiddle => BgColor;
        public override Color ImageMarginGradientEnd => BgColor;
        public override Color SeparatorDark => SepColor;
        public override Color SeparatorLight => SepColor;
        public override Color CheckBackground => Color.Transparent;
        public override Color CheckSelectedBackground => Color.Transparent;
        public override Color CheckPressedBackground => Color.Transparent;
    }
}
