using Murmur.Abstractions;

namespace Murmur.Platform.Windows;

/// <summary>Allows one Murmur process per Windows user and session.</summary>
/// <remarks>
/// Construct and dispose on the entry-point thread: mutex ownership is thread-bound.
/// The OS releases ownership after a crash. The activation event is created first so
/// a second launch during startup can leave a request for the UI to consume later.
/// </remarks>
public sealed class WindowsAppInstance : IAppInstance
{
    private readonly EventWaitHandle _activation;
    private readonly Mutex _mutex;
    private RegisteredWaitHandle? _listener;
    private bool _disposed;

    /// <summary>Coordinates normal Murmur launches, regardless of executable location.</summary>
    public WindowsAppInstance() : this("Murmur.Desktop") { }

    /// <summary>Creates an isolated coordination scope, also used by the hardware check.</summary>
    public WindowsAppInstance(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var scope = new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true };
        _activation = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Activate", scope);
        try
        {
            _mutex = new Mutex(false, name + ".Instance", scope);
            try { IsPrimary = _mutex.WaitOne(0); }
            catch (AbandonedMutexException) { IsPrimary = true; }
        }
        catch
        {
            _activation.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public bool IsPrimary { get; }

    /// <inheritdoc />
    public void ActivateExisting()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _activation.Set();
    }

    /// <inheritdoc />
    public void ListenForActivation(Action showWindow)
    {
        ArgumentNullException.ThrowIfNull(showWindow);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsPrimary) throw new InvalidOperationException("Only the primary instance can listen for launches.");
        if (_listener is not null) throw new InvalidOperationException("Already listening for launches.");
        _listener = ThreadPool.RegisterWaitForSingleObject(
            _activation, (_, _) => showWindow(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _listener?.Unregister(null);
        if (IsPrimary) _mutex.ReleaseMutex();
        _mutex.Dispose();
        _activation.Dispose();
    }
}
