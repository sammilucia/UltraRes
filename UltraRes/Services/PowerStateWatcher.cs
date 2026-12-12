using System.Windows.Forms;

namespace UltraRes.Services;

/// <summary>
/// Monitors AC/battery power state and raises events on change.
/// Polls every 1 second.
/// </summary>
public class PowerStateWatcher : IDisposable
{
    public enum PowerState
    {
        PluggedIn,
        Battery
    }

    /// <summary>
    /// Fired when power state changes (plugged-in ↔ battery).
    /// </summary>
    public event Action<PowerState>? PowerStateChanged;

    /// <summary>
    /// Current power state.
    /// </summary>
    public PowerState CurrentState { get; private set; }

    private System.Threading.Timer? _timer;
    private bool _disposed;

    public void Start()
    {
        CurrentState = GetCurrentPowerState();
        AppLogger.Info("Power", $"Initial power state: {CurrentState}");

        _timer = new System.Threading.Timer(CheckPowerState, null,
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    private void CheckPowerState(object? state)
    {
        var newState = GetCurrentPowerState();
        if (newState != CurrentState)
        {
            CurrentState = newState;
            AppLogger.Info("Power", $"Power state changed to: {CurrentState}");

            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                PowerStateChanged?.Invoke(CurrentState));
        }
    }

    private static PowerState GetCurrentPowerState()
    {
        var status = SystemInformation.PowerStatus;
        return status.PowerLineStatus == PowerLineStatus.Online
            ? PowerState.PluggedIn
            : PowerState.Battery;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Dispose();
        _timer = null;
    }
}
