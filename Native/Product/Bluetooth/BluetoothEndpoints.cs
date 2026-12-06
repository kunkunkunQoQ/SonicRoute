#if SONICROUTE_PHONE
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using SonicRoute.Core;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed record BluetoothAudioDevice(string Id, string Name);

internal static unsafe partial class BluetoothEndpoints
{
    private static readonly Guid AudioInterface = new("6994ad04-93ef-11d0-a3cc-00a0c9223196");
    private const string SourcePrefix = @"\\?\BTHENUM#{0000110a-0000-1000-8000-00805f9b34fb}";
    private const string SinkSuffix = @"#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\SNK";
    private const string CaptureKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture";
    private const string WaveInterfaceKey = "{233164c8-1b2c-4c7d-bc68-b671687a2567},1";
    internal const string CaptureIdPrefix = "{0.0.1.00000000}.";
    private static readonly PropertyKey WaveInterface = new() { Format = new("233164c8-1b2c-4c7d-bc68-b671687a2567"), Id = 1 };
    private static readonly PropertyKey MonitorEnabled = new() { Format = new("24dbb0fc-9311-4b3d-9cf0-18ff155639d4"), Id = 1 };

    // The native AudioPlaybackConnection selector matches enabled KSCATEGORY_AUDIO
    // interfaces for the A2DP Source service (110A). SNK is the corresponding local driver interface.
    internal static bool IsSink(string? path) => path is { Length: <= 1024 }
        && path.StartsWith(SourcePrefix, StringComparison.OrdinalIgnoreCase)
        && path.EndsWith(SinkSuffix, StringComparison.OrdinalIgnoreCase);

    internal static BluetoothAudioDevice[] Discover()
    {
        Guid category = AudioInterface;
        const int bufferSmall = 0x1a;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            Check(GetListSize(out uint length, &category, null, 0));
            if (length <= 1) return [];
            char[] paths = new char[length];
            fixed (char* buffer = paths)
            {
                int result = GetList(&category, null, buffer, length, 0);
                if (result == bufferSmall) continue;
                Check(result);
            }
            return new string(paths).Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Where(IsSink).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(id => new BluetoothAudioDevice(id, NameFor(id))).ToArray();
        }
        throw new IOException("The Bluetooth audio interface list changed during enumeration.");
    }

    private static void Check(int result)
    {
        if (result != 0) throw new Win32Exception(result, $"Configuration Manager returned CR 0x{result:X}.");
    }

    private static string NameFor(string id)
    {
        string instance = id[4..^SinkSuffix.Length].Replace('#', '\\');
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + instance);
        // The paired-device devnode has the actual display name, separate from the
        // localized description of the driver's A2DP interface.
        int lastSeparator = instance.LastIndexOf('\\');
        int suffixStart = instance.IndexOf('_', lastSeparator + 1);
        int addressStart = suffixStart < 0 ? -1 : instance.LastIndexOf('&', suffixStart);
        if (addressStart > lastSeparator && instance.Length - addressStart >= 14 &&
            instance[addressStart + 13] == '_' && instance.AsSpan(addressStart + 1, 12).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0)
        {
            string address = instance.Substring(addressStart + 1, 12);
            string parent = instance[(lastSeparator + 1)..(addressStart + 1)];
            using var paired = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Enum\BTHENUM\DEV_{address}\{parent}BLUETOOTHDEVICE_{address}");
            if (paired?.GetValue("FriendlyName") is string friendly && !string.IsNullOrWhiteSpace(friendly))
                return CleanName(friendly);
        }
        string name = key?.GetValue("FriendlyName") as string ?? "";
        // The inbox driver can store the paired name as the argument to an indirect
        // localized "name A2DP SNK" resource instead of storing the display name itself.
        if (name.StartsWith('@'))
        {
            int argument = name.IndexOf(";(", StringComparison.Ordinal);
            name = argument >= 0 && name.EndsWith(')') ? name[(argument + 2)..^1] : "";
        }
        const string suffix = " A2DP SNK";
        if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) name = name[..^suffix.Length];
        name = CleanName(name);
        return name.Length == 0 ? L10n.T("Bluetooth.Device") : name;
    }

    private static string CleanName(string name) => name.Replace('\r', ' ').Replace('\n', ' ').Trim();

    internal static RegistryKey? OpenCaptureRegistry() => Registry.LocalMachine.OpenSubKey(CaptureKey);

    // A2DP capture endpoints can be omitted from public MMDevice enumeration and
    // notifications. Observe their state changes as well, without an idle poll.
    internal static bool WatchCaptureRegistry(RegistryKey capture, EventWaitHandle wake)
    {
        const uint keyNamesAndValues = 0x00000001 | 0x00000004;
        return NotifyRegistry(capture.Handle, 1, keyNamesAndValues, wake.SafeWaitHandle, 1) == 0;
    }

    // Windows keeps these Microsoft inbox endpoints out of EnumAudioEndpoints even with
    // DEVICE_STATEMASK_ALL. Read the endpoint IDs, then validate identity and state via IMMDevice.
    // Registry access is read only. All monitor changes use the endpoint's IPropertyStore.
    internal static string? FindCaptureId(string deviceId, bool activeOnly = true)
    {
        if (!IsSink(deviceId)) return null;
        using var capture = OpenCaptureRegistry();
        if (capture == null) return null;
        string? found = null;
        foreach (string id in capture.GetSubKeyNames())
        {
            if (!Guid.TryParseExact(id, "B", out _)) continue;
            using var endpoint = capture.OpenSubKey(id);
            if (endpoint == null || activeOnly && (endpoint.GetValue("DeviceState") is not int state || (state & 15) != 1)) continue;
            using var properties = endpoint.OpenSubKey("Properties");
            if (!Matches(properties?.GetValue(WaveInterfaceKey) as string, deviceId)) continue;
            if (found != null) return null;
            found = CaptureIdPrefix + id;
        }
        return found;
    }

    private static bool Matches(string? wavePath, string deviceId) =>
        string.Equals(wavePath, "{2}." + deviceId, StringComparison.OrdinalIgnoreCase);

    internal static bool IsWindowsMonitor(Com session)
    {
        try
        {
            using var control = session.Query(Endpoints.SessionControl2);
            return IsMonitorSessionId(Endpoints.SessionId(control, instance: false));
        }
        catch (COMException) { return false; }
    }

    internal static bool IsMonitorSessionId(string sessionId)
    {
        // Windows binds its Listen To render session to the source capture
        // endpoint GUID. Other svchost sessions must retain their own identity.
        const string service = @"\svchost.exe%b";
        int separator = sessionId.LastIndexOf(service, StringComparison.OrdinalIgnoreCase);
        if (separator < 0 || !Guid.TryParseExact(sessionId.AsSpan(separator + service.Length), "B", out Guid id))
            return false;
        using var props = Registry.LocalMachine.OpenSubKey($@"{CaptureKey}\{id:B}\Properties");
        return props?.GetValue(WaveInterfaceKey) is string path && path.StartsWith("{2}.", StringComparison.Ordinal)
            && IsSink(path[4..]);
    }

    internal static void Verify(Com endpoint, string deviceId)
    {
        using var store = OpenStore(endpoint, writable: false);
        var value = Read(store, WaveInterface);
        try
        {
            if (!IsSink(deviceId) || value.Type != 31 || !Matches(Marshal.PtrToStringUni(value.Value), deviceId))
                throw new InvalidOperationException("The capture endpoint cannot be attributed to this Bluetooth device.");
        }
        finally { NativeMethods.PropVariantClear(&value); }
    }

    private static Com OpenStore(Com endpoint, bool writable)
    {
        nint store = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)endpoint.Slot(4))
            (endpoint.Handle, writable ? 2u : 0u, &store), "IMMDevice.OpenPropertyStore");
        return new(store);
    }

    private static PropVariant Read(Com store, PropertyKey key)
    {
        PropVariant value = default;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)store.Slot(5))
            (store.Handle, &key, &value), "IPropertyStore.GetValue");
        return value;
    }

    internal static bool ReadMonitor(Com endpoint)
    {
        using var store = OpenStore(endpoint, writable: false);
        var value = Read(store, MonitorEnabled);
        try
        {
            if (value.Type != 11 || (short)value.Value is not (0 or -1))
                throw new InvalidOperationException("The Bluetooth capture endpoint has no readable Windows monitor setting.");
            return (short)value.Value == -1;
        }
        finally { NativeMethods.PropVariantClear(&value); }
    }

    private static void SetMonitor(Com endpoint, bool enabled)
    {
        using var store = OpenStore(endpoint, writable: true);
        var key = MonitorEnabled;
        PropVariant value = new() { Type = 11, Value = enabled ? 0xffff : 0 };
        Com.Check(((delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)store.Slot(6))
            (store.Handle, &key, &value), "IPropertyStore.SetValue (Bluetooth monitor)");
        Com.Check(store.Call(7), "IPropertyStore.Commit (Bluetooth monitor)");
        if (ReadMonitor(endpoint) != enabled)
            throw new InvalidOperationException("Windows did not apply the Bluetooth monitor setting.");
    }

    internal static IDisposable Isolate(Com endpoint, string id, string deviceId, string directory)
    {
        Verify(endpoint, deviceId);
        var key = Guid.Parse(id[CaptureIdPrefix.Length..]);
        var lease = new MonitorLease(endpoint, key, directory);
        try
        {
            if (File.Exists(lease.Marker) && !string.Equals(File.ReadAllText(lease.Marker), deviceId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The monitor recovery entry belongs to another Bluetooth device.");
            lease.RestoreOnDispose();
            if (ReadMonitor(endpoint))
            {
                Directory.CreateDirectory(directory);
                AtomicFile.WriteAllText(lease.Marker, deviceId);
                SetMonitor(endpoint, enabled: false);
            }
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    internal static void Recover(string directory)
    {
        if (!Directory.Exists(directory)) return;
        using var mta = new MtaScope();
        using var endpoints = new Endpoints();
        foreach (string marker in Directory.EnumerateFiles(directory, "*.listen"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(marker), "D", out Guid key)) continue;
            try
            {
                string device = File.ReadAllText(marker);
                if (!IsSink(device)) continue;
                using var endpoint = endpoints.Open(CaptureIdPrefix + key.ToString("B"));
                Verify(endpoint, device);
                using var lease = new MonitorLease(endpoint, key, directory);
                lease.RestoreOnDispose();
            }
            catch (Exception error) { ExceptionDiagnostics.Record("Bluetooth.Monitor.Recovery", error); }
        }
    }

    private sealed class MonitorLease : IDisposable
    {
        private readonly Com _endpoint;
        private readonly Mutex _mutex;
        private bool _restore;
        internal readonly string Marker;

        internal MonitorLease(Com endpoint, Guid key, string directory)
        {
            _endpoint = endpoint;
            Marker = Path.Combine(directory, key.ToString("D") + ".listen");
            _mutex = new Mutex(false, @"Local\SonicRoute.BluetoothMonitor." + key.ToString("N"));
            bool acquired;
            try { acquired = _mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
            {
                _mutex.Dispose();
                throw new InvalidOperationException("This Bluetooth endpoint is already routed by another SonicRoute instance.");
            }
        }

        internal void RestoreOnDispose() => _restore = true;

        public void Dispose()
        {
            try
            {
                if (!_restore || !File.Exists(Marker)) return;
                if (!ReadMonitor(_endpoint)) SetMonitor(_endpoint, enabled: true);
                File.Delete(Marker);
            }
            finally { _mutex.ReleaseMutex(); _mutex.Dispose(); }
        }
    }

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_List_SizeW")]
    private static partial int GetListSize(out uint length, Guid* category, char* device, uint flags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_ListW")]
    private static partial int GetList(Guid* category, char* device, char* paths, uint length, uint flags);

    [LibraryImport("advapi32.dll", EntryPoint = "RegNotifyChangeKeyValue")]
    private static partial int NotifyRegistry(SafeRegistryHandle key, int subtree, uint filter, SafeWaitHandle signal, int asynchronous);
}
#endif
