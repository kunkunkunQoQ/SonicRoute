using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace SonicRoute.Native.Audio;

// Share the IMMDeviceEnumerator registration between PC controls, restore and the phone renderer.
internal static unsafe partial class DeviceNotificationHub
{
    private static readonly object Gate = new();
    private static Sources? _active;
    private static long _revision;
    internal static long Revision => Interlocked.Read(ref _revision);
    internal static bool Observed => Volatile.Read(ref _active) != null;
    internal static void Invalidate() => Interlocked.Increment(ref _revision);
    internal static event Action<nint>? EndpointInvalidated;
    internal static void NotifyEndpointInvalidated(nint id) => EndpointInvalidated?.Invoke(id);
    internal static IDisposable Subscribe(IDeviceNotifications observer)
    {
        lock (Gate)
        {
            if (_active == null)
            {
                var source = new Sources();
                Invalidate();
                Volatile.Write(ref _active, source);
            }
            _active.Sink.Add(observer);
            return new Lease(_active, observer);
        }
    }

    private sealed class Lease(Sources source, IDeviceNotifications observer) : IDisposable
    {
        private bool _released;
        public void Dispose()
        {
            Sources? last = null;
            lock (Gate)
            {
                if (_released) return;
                _released = true;
                if (source.Sink.Remove(observer)) { Volatile.Write(ref _active, null); Invalidate(); last = source; }
            }
            last?.Dispose();
        }
    }

    private sealed class Sources : IDisposable
    {
        internal readonly DeviceBroadcast Sink = new();
        private readonly Endpoints _endpoints;
        private readonly MtaLifetime _mta = new();
        private readonly nint _callback;
        internal Sources()
        {
            try
            {
                _endpoints = new Endpoints();
                _callback = (nint)ComInterfaceMarshaller<IDeviceNotifications>.ConvertToUnmanaged(Sink);
                Com.Check(Change(6), "RegisterEndpointNotificationCallback");
            }
            catch
            {
                Com.Release(_callback);
                _endpoints?.Dispose();
                _mta.Dispose();
                throw;
            }
        }
        private int Change(int slot) => ((delegate* unmanaged[Stdcall]<nint,nint,int>)_endpoints.Enumerator.Slot(slot))
            (_endpoints.Enumerator.Handle, _callback);
        public void Dispose()
        {
            try { Com.Check(Change(7), "UnregisterEndpointNotificationCallback"); }
            finally { Com.Release(_callback); _endpoints.Dispose(); _mta.Dispose(); }
        }
    }
}

[GeneratedComClass]
internal sealed partial class DeviceBroadcast : IDeviceNotifications
{
    private IDeviceNotifications[] _listeners = [];
    internal void Add(IDeviceNotifications listener) => Volatile.Write(ref _listeners, [.. _listeners, listener]);
    internal bool Remove(IDeviceNotifications listener)
    {
        var next = _listeners.Where(sub => !ReferenceEquals(sub, listener)).ToArray();
        Volatile.Write(ref _listeners, next);
        return next.Length == 0;
    }
    public int OnDeviceStateChanged(nint id, uint state)
    {
        DeviceNotificationHub.Invalidate();
        DeviceNotificationHub.NotifyEndpointInvalidated(id);
        foreach (var listener in Volatile.Read(ref _listeners)) listener.OnDeviceStateChanged(id, state);
        return 0;
    }
    public int OnDeviceAdded(nint id)
    {
        DeviceNotificationHub.Invalidate();
        DeviceNotificationHub.NotifyEndpointInvalidated(id);
        foreach (var listener in Volatile.Read(ref _listeners)) listener.OnDeviceAdded(id);
        return 0;
    }
    public int OnDeviceRemoved(nint id)
    {
        DeviceNotificationHub.Invalidate();
        DeviceNotificationHub.NotifyEndpointInvalidated(id);
        foreach (var listener in Volatile.Read(ref _listeners)) listener.OnDeviceRemoved(id);
        return 0;
    }
    public int OnDefaultDeviceChanged(int flow, int role, nint id)
    {
        DeviceNotificationHub.Invalidate();
        foreach (var listener in Volatile.Read(ref _listeners)) listener.OnDefaultDeviceChanged(flow, role, id);
        return 0;
    }
    private static readonly Guid AudioEngineProps = new("F19F064D-082C-4E27-BC73-6882A1BB8E4C");
    private static readonly Guid AudioOemFormat = new("E4870E26-3CC5-4CD2-BA46-CA0A9A70ED04");
    private static readonly Guid AudioEndpointProps = new("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E");

    internal static bool IsFormatOrEnhancementKey(PropertyKey key) =>
        (key.Format == AudioEngineProps && key.Id == 0) ||
        (key.Format == AudioOemFormat && key.Id == 3) ||
        (key.Format == AudioEndpointProps && key.Id == 5);

    public int OnPropertyValueChanged(nint id, PropertyKey key)
    {
        DeviceNotificationHub.Invalidate();
        if (IsFormatOrEnhancementKey(key)) DeviceNotificationHub.NotifyEndpointInvalidated(id);
        foreach (var listener in Volatile.Read(ref _listeners)) listener.OnPropertyValueChanged(id, key);
        return 0;
    }
}
