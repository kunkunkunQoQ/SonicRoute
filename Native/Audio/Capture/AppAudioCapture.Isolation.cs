using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace SonicRoute.Native.Audio;

internal static unsafe partial class AppAudioCapture
{
    [GeneratedComClass]
    private sealed partial class FallbackTopologyWatch(Action onTopologyChanged) : IDeviceNotifications
    {
        private Action? _onTopologyChanged = onTopologyChanged;
        internal void Stop() => Interlocked.Exchange(ref _onTopologyChanged, null);
        public int OnDeviceStateChanged(nint id, uint state) { Volatile.Read(ref _onTopologyChanged)?.Invoke(); return 0; }
        public int OnDeviceAdded(nint id) { Volatile.Read(ref _onTopologyChanged)?.Invoke(); return 0; }
        public int OnDeviceRemoved(nint id) { Volatile.Read(ref _onTopologyChanged)?.Invoke(); return 0; }
        public int OnDefaultDeviceChanged(int flow, int role, nint id)
        {
            if (flow == 0) Volatile.Read(ref _onTopologyChanged)?.Invoke();
            return 0;
        }
        public int OnPropertyValueChanged(nint id, PropertyKey key)
        {
            if (id != 0 && DeviceBroadcast.IsFormatOrEnhancementKey(key))
                Volatile.Read(ref _onTopologyChanged)?.Invoke();
            return 0;
        }
    }

    [GeneratedComClass]
    private sealed partial class TopologyWatch(string sourceId, Action<EndpointFallbackReason> invalidate) : IDeviceNotifications
    {
        private Action<EndpointFallbackReason>? _invalidate = invalidate;
        internal void Stop() => Interlocked.Exchange(ref _invalidate, null);
        public int OnDeviceStateChanged(nint id, uint state)
        {
            // Ignore unrelated endpoints becoming disabled/unplugged; invalidate if our source changes
            // or if a new endpoint becomes ACTIVE (1) where the target app might start outputting.
            if (state == 1 || id == 0 || Ids.Equals(Marshal.PtrToStringUni(id), sourceId))
                Volatile.Read(ref _invalidate)?.Invoke(EndpointFallbackReason.TopologyChanged);
            return 0;
        }
        public int OnDeviceAdded(nint id) { Volatile.Read(ref _invalidate)?.Invoke(EndpointFallbackReason.TopologyChanged); return 0; }
        public int OnDeviceRemoved(nint id)
        {
            if (id == 0 || Ids.Equals(Marshal.PtrToStringUni(id), sourceId))
                Volatile.Read(ref _invalidate)?.Invoke(EndpointFallbackReason.TopologyChanged);
            return 0;
        }
        public int OnDefaultDeviceChanged(int flow, int role, nint id)
        {
            // Render default device changes can migrate the target app off our captured endpoint.
            if (flow == 0) Volatile.Read(ref _invalidate)?.Invoke(EndpointFallbackReason.TopologyChanged);
            return 0;
        }
        public int OnPropertyValueChanged(nint id, PropertyKey key)
        {
            // Only invalidate on format / SysFx / APO changes, never on volume/peak/icon metadata updates.
            if (id != 0 && DeviceBroadcast.IsFormatOrEnhancementKey(key) &&
                Ids.Equals(Marshal.PtrToStringUni(id), sourceId))
                Volatile.Read(ref _invalidate)?.Invoke(EndpointFallbackReason.TopologyChanged);
            return 0;
        }
    }

    [GeneratedComClass]
    private sealed partial class ActiveSessionWatch(Action<EndpointFallbackReason> invalidate, EndpointFallbackReason reason) : ISessionNotifications
    {
        private Action<EndpointFallbackReason>? _invalidate = invalidate;
        internal void Stop() => Interlocked.Exchange(ref _invalidate, null);
        public int OnDisplayNameChanged(nint name, nint context) => 0;
        public int OnIconPathChanged(nint path, nint context) => 0;
        public int OnSimpleVolumeChanged(float level, int mute, nint context) => 0;
        public int OnChannelVolumeChanged(uint count, nint levels, uint channel, nint context) => 0;
        public int OnGroupingParamChanged(nint grouping, nint context) => 0;
        public int OnStateChanged(int state)
        {
            if (state == 1) Volatile.Read(ref _invalidate)?.Invoke(reason);
            return 0;
        }
        public int OnSessionDisconnected(int reason) => 0;
    }

    private sealed class SessionEventSubscription : IDisposable
    {
        private readonly Com _control;
        private readonly ActiveSessionWatch _watch;
        private nint _ptr;
        internal SessionEventSubscription(Com control, Action<EndpointFallbackReason> invalidate, EndpointFallbackReason reason)
        {
            _control = control;
            _watch = new ActiveSessionWatch(invalidate, reason);
            _ptr = (nint)ComInterfaceMarshaller<ISessionNotifications>.ConvertToUnmanaged(_watch);
            try
            {
                Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)_control.Slot(10))(_control.Handle, _ptr),
                    "RegisterAudioSessionNotification");
            }
            catch
            {
                Com.Release(Interlocked.Exchange(ref _ptr, 0));
                throw;
            }
        }
        public void Dispose()
        {
            nint ptr = Interlocked.Exchange(ref _ptr, 0);
            if (ptr == 0) return;
            _watch.Stop();
            try { ((delegate* unmanaged[Stdcall]<nint, nint, int>)_control.Slot(11))(_control.Handle, ptr); }
            finally { Com.Release(ptr); }
        }
    }

    [GeneratedComClass]
    private sealed partial class SourceSessionCreatedWatch(string sessionSuffix, Func<int, bool> isTargetProcess, Action<EndpointFallbackReason> invalidate) : ISessionCreated
    {
        private Action<EndpointFallbackReason>? _invalidate = invalidate;
        internal void Stop() => Interlocked.Exchange(ref _invalidate, null);
        public int OnSessionCreated(nint borrowedSession)
        {
            var emit = Volatile.Read(ref _invalidate);
            if (emit == null) return 0;
            if (borrowedSession == 0) { emit(EndpointFallbackReason.ForeignSession); return 0; }
            Guid iid = Endpoints.SessionControl2;
            nint owned = 0;
            try
            {
                int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Com.Slot(borrowedSession, 0))(borrowedSession, &iid, &owned);
                if (hr < 0 || owned == 0) { emit(EndpointFallbackReason.ForeignSession); return 0; }
                if (((delegate* unmanaged[Stdcall]<nint, int>)Com.Slot(owned, 15))(owned) != 1) { emit(EndpointFallbackReason.SystemSound); return 0; }
                uint pid = 0;
                hr = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Com.Slot(owned, 14))(owned, &pid);
                if (hr != 0 || pid == 0) { emit(EndpointFallbackReason.SystemSound); return 0; }
                if (pid == (uint)Environment.ProcessId)
                {
                    if (!string.IsNullOrEmpty(sessionSuffix))
                    {
                        nint text = 0;
                        try
                        {
                            if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Com.Slot(owned, 12))(owned, &text) >= 0 && text != 0)
                            {
                                string id = Marshal.PtrToStringUni(text) ?? "";
                                if (id.EndsWith(sessionSuffix, StringComparison.OrdinalIgnoreCase)) return 0;
                            }
                        }
                        finally { Marshal.FreeCoTaskMem(text); }
                    }
                    // Any non-loopback session owned by SonicRoute itself (e.g. a render sink) would form a feedback loop.
                    emit(EndpointFallbackReason.SinkConflict);
                    return 0;
                }
                if (pid > int.MaxValue || !isTargetProcess((int)pid)) emit(EndpointFallbackReason.ForeignSession);
            }
            catch { emit(EndpointFallbackReason.ForeignSession); }
            finally { Com.Release(owned); }
            return 0;
        }
    }

    private sealed class SourceSessionCreationSubscription : IDisposable
    {
        private readonly Com _manager;
        private readonly SourceSessionCreatedWatch _sink;
        private nint _callback;
        internal SourceSessionCreationSubscription(Com device, string sessionSuffix, Func<int, bool> isTargetProcess, Action<EndpointFallbackReason> invalidate)
        {
            _manager = Endpoints.Activate(device, Endpoints.SessionManager);
            _sink = new(sessionSuffix, isTargetProcess, invalidate);
            bool registered = false;
            try
            {
                _callback = (nint)ComInterfaceMarshaller<ISessionCreated>.ConvertToUnmanaged(_sink);
                Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)_manager.Slot(6))(_manager.Handle, _callback), "RegisterSessionNotification");
                registered = true;
                nint enumerator = 0;
                Com.Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)_manager.Slot(5))(_manager.Handle, &enumerator), "GetSessionEnumerator");
                using var sessions = new Com(enumerator);
                _ = sessions.UInt32(3);
            }
            catch
            {
                _sink.Stop();
                if (registered) ((delegate* unmanaged[Stdcall]<nint, nint, int>)_manager.Slot(7))(_manager.Handle, _callback);
                Com.Release(_callback);
                _manager.Dispose();
                throw;
            }
        }
        public void Dispose()
        {
            nint cb = Interlocked.Exchange(ref _callback, 0);
            if (cb == 0) return;
            _sink.Stop();
            try { ((delegate* unmanaged[Stdcall]<nint, nint, int>)_manager.Slot(7))(_manager.Handle, cb); }
            finally { Com.Release(cb); _manager.Dispose(); }
        }
    }

    // Purely event-driven isolation monitor: zero timers, zero background polling,
    // lightweight device walk, and strict fail-closed on incomplete session enumeration.
    private sealed class IsolationGuard : IDisposable
    {
        private readonly string _sessionSuffix;
        private readonly Func<int, bool> _isTargetProcess;
        private readonly Action<EndpointFallbackReason> _invalidate;
        private readonly TopologyWatch _topologyWatch;
        private readonly List<IDisposable> _watches = [];
        private readonly List<Com> _sessionControls = [];
        private int _disposed;

        internal IsolationGuard(string sourceId, string sessionSuffix, Func<int, bool> isTargetProcess, Action<EndpointFallbackReason> invalidate)
        {
            _sessionSuffix = sessionSuffix;
            _isTargetProcess = isTargetProcess;
            _invalidate = invalidate;
            _topologyWatch = new TopologyWatch(sourceId, invalidate);
            try
            {
                _watches.Add(DeviceNotificationHub.Subscribe(_topologyWatch));
                using var endpoints = new Endpoints();
                bool sourceSeen = false;
                bool failed = false;
                bool walked = endpoints.ForEachActiveDevice(Flow.Render, (epId, dev) =>
                {
                    bool isSource = Ids.Equals(epId, sourceId);
                    if (isSource) sourceSeen = true;
                    try
                    {
                        if (isSource)
                        {
                            _watches.Add(new SourceSessionCreationSubscription(dev, _sessionSuffix, _isTargetProcess, _invalidate));
                            // Watch ALL existing dormant/active non-target sessions (including System Sounds PID 0).
                            bool complete = Endpoints.TryVisitSessions(dev, (sessionPid, state, control) =>
                            {
                                if (state == 2 || IsOwnLoopback(sessionPid, control, _sessionSuffix)) return;
                                bool isSys = IsSystemSoundsSession(control) || sessionPid == 0;
                                bool isTarget = !isSys && sessionPid > 0 &&
                                    sessionPid != (uint)Environment.ProcessId && sessionPid <= int.MaxValue && _isTargetProcess((int)sessionPid);
                                if (isTarget) return;
                                var watchReason = isSys ? EndpointFallbackReason.SystemSound
                                    : sessionPid == (uint)Environment.ProcessId ? EndpointFallbackReason.SinkConflict
                                    : EndpointFallbackReason.ForeignSession;
                                var ctrl2 = control.Query(Endpoints.SessionControl2);
                                try
                                {
                                    var sub = new SessionEventSubscription(ctrl2, _invalidate, watchReason);
                                    _sessionControls.Add(ctrl2);
                                    _watches.Add(sub);
                                }
                                catch { ctrl2.Dispose(); throw; }
                            });
                            if (!complete) { failed = true; return false; }
                        }
                        else
                        {
                            _watches.Add(new SessionCreationWatch(dev, pid =>
                            {
                                if (_isTargetProcess(pid)) _invalidate(EndpointFallbackReason.TargetMultiEndpoint);
                            }, includeSystem: false));

                            bool complete = Endpoints.TryVisitSessions(dev, (sessionPid, state, control) =>
                            {
                                if (state == 2 || IsOwnLoopback(sessionPid, control, _sessionSuffix)) return;
                                if (sessionPid == 0 || sessionPid > int.MaxValue || !_isTargetProcess((int)sessionPid)) return;
                                var ctrl2 = control.Query(Endpoints.SessionControl2);
                                try
                                {
                                    var sub = new SessionEventSubscription(ctrl2, _invalidate, EndpointFallbackReason.TargetMultiEndpoint);
                                    _sessionControls.Add(ctrl2);
                                    _watches.Add(sub);
                                }
                                catch { ctrl2.Dispose(); throw; }
                            });
                            if (!complete) { failed = true; return false; }
                        }
                        return true;
                    }
                    catch (COMException ex)
                    {
                        if (!isSource && IsEndpointAudioGraphUnavailable(dev, ex.HResult))
                            return true;
                        failed = true;
                        return false;
                    }
                });
                if (!walked || failed || !sourceSeen)
                    _invalidate(EndpointFallbackReason.IncompleteEnumeration);
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _topologyWatch.Stop();
            for (int i = _watches.Count - 1; i >= 0; i--)
            {
                try { _watches[i].Dispose(); } catch { }
            }
            _watches.Clear();
            foreach (var ctrl in _sessionControls)
            {
                try { ctrl.Dispose(); } catch { }
            }
            _sessionControls.Clear();
        }
    }
}
