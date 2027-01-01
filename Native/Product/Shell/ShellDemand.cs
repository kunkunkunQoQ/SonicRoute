namespace SonicRoute.Native.Product;

// STA-owned demand is independent of which Win32 registrations succeeded.
// A subsequent reconciliation can retry a failed registration.
internal struct ShellDemand
{
    private int _clipboard;
    private bool _resident;
    internal bool Foreground { readonly get; private set; }
    internal readonly ShellInterest Requested
    {
        get
        {
            var flags = Foreground ? ShellInterest.Foreground : ShellInterest.None;
            if (_clipboard != 0) flags |= ShellInterest.Clipboard;
            return _resident ? ApplicationHost.ResidentInterest(flags) : flags;
        }
    }

    internal void Start() => _resident = true;
    internal void SetForeground(bool automation, bool currentApp, bool plugins) =>
        Foreground = automation || currentApp || plugins;
    internal void AddClipboard() => ++_clipboard;
    internal void RemoveClipboard() { if (_clipboard > 0) --_clipboard; }
}

internal sealed unsafe partial class NativeApplicationWindow
{
    private ShellDemand _demand;

    internal void StartResidentInterests()
    {
        VerifyOwner();
        _demand.Start();
        SetInterest(_demand.Requested);
    }

    internal bool UpdateForeground(bool automation, bool currentApp, bool plugins)
    {
        VerifyOwner();
        _demand.SetForeground(automation, currentApp, plugins);
        SetInterest(_demand.Requested);
        return _demand.Foreground;
    }

#if SONICROUTE_PHONE
    internal IDisposable? WatchClipboard()
    {
        VerifyOwner();
        _demand.AddClipboard();
        SetInterest(_demand.Requested);
        if (Interest.HasFlag(ShellInterest.Clipboard)) return new ClipboardLease(this);
        _demand.RemoveClipboard();
        return null;
    }

    private sealed class ClipboardLease(NativeApplicationWindow owner) : IDisposable
    {
        private bool _released;
        public void Dispose()
        {
            if (_released || owner.disposed) return;
            owner.VerifyOwner();
            _released = true;
            owner._demand.RemoveClipboard();
            owner.SetInterest(owner._demand.Requested);
        }
    }
#endif
}
