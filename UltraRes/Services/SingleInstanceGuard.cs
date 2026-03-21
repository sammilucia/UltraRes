namespace UltraRes.Services;

public sealed class SingleInstanceGuard : IDisposable
{
    private readonly Mutex _mutex;
    public bool IsOwned { get; }

    public SingleInstanceGuard()
    {
        _mutex = new Mutex(true, @"Global\UltraRes_SingleInstance", out var created);
        IsOwned = created;
    }

    public void Dispose() => _mutex.Dispose();
}
