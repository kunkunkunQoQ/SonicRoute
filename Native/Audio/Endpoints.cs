using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace SonicRoute.Native.Audio;

internal enum Flow { Render, Capture }
internal enum Role { Console, Multimedia, Communications }
internal sealed record Endpoint(string Id, string Name, string? VisibilityId = null,
    int? SampleRate = null, int? Channels = null, int? BitsPerSample = null)
{
    internal string PreferenceId => VisibilityId ?? Id;
}
internal sealed record SessionInfo(uint ProcessId, uint State);

internal sealed unsafe class Endpoints : IDisposable
{
    internal readonly Com Enumerator = Com.Create(new("BCDE0395-E52F-467C-8E3D-C4579291692E"), new("A95664D2-9614-4F35-A746-DE8DB63617E6"));
    internal static readonly Guid AudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    internal static readonly Guid SessionManager = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    internal static readonly Guid VolumeInterface = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    internal static readonly Guid SessionControl2 = new("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D");
    internal static readonly Guid SimpleVolume = new("87CE5498-68D6-44E5-9215-6DA47EF883D8");
    internal static Com Activate(Com endpoint, Guid iid)
    {
        nint result = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, nint*, int>)endpoint.Slot(3))(endpoint.Handle,&iid,23,0,&result), "IMMDevice.Activate");
        return new(result);
    }
    internal static string Id(Com device)
    {
        nint value = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint,nint*,int>)device.Slot(5))(device.Handle,&value), "IMMDevice.GetId");
        try { return Marshal.PtrToStringUni(value)!; }
        finally { Marshal.FreeCoTaskMem(value); }
    }
    internal static (string Name, int? Rate, int? Channels, int? Bits) ReadProperties(Com device)
    {
        nint value = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint,uint,nint*,int>)device.Slot(4))(device.Handle,0,&value), "OpenPropertyStore");
        using var store = new Com(value);
        string friendly = "";
        PropertyKey nameKey = new() { Format = new("A45C254E-DF1C-4EFD-8020-67D146A850E0"), Id = 14 };
        PropVariant name = default;
        try
        {
            if (((delegate* unmanaged[Stdcall]<nint,PropertyKey*,PropVariant*,int>)store.Slot(5))(store.Handle,&nameKey,&name) >= 0 && name.Type == 31)
                friendly = Marshal.PtrToStringUni(name.Value) ?? "";
        }
        finally { NativeMethods.PropVariantClear(&name); }

        int? rate = null, channels = null, bits = null;
        PropertyKey fmtKey = new() { Format = new("F19F064D-082C-4E27-BC73-6882A1BB8E4C"), Id = 0 };
        PropVariant fmt = default;
        try
        {
            if (((delegate* unmanaged[Stdcall]<nint,PropertyKey*,PropVariant*,int>)store.Slot(5))(store.Handle,&fmtKey,&fmt) >= 0 &&
                fmt.Type == 65 /*VT_BLOB*/ && fmt.BlobSize >= 18 && fmt.Blob != 0)
            {
                var wave = *(PcmFormat*)fmt.Blob;
                if (wave.Rate > 0) rate = (int)wave.Rate;
                if (wave.Channels > 0) channels = wave.Channels;
                if (wave.Bits > 0) bits = wave.Bits;
            }
        }
        catch { }
        finally { NativeMethods.PropVariantClear(&fmt); }
        return (friendly, rate, channels, bits);
    }

    internal static string ReadName(Com device) => ReadProperties(device).Name;

    internal Endpoint[] Active(Flow flow) => Active(flow, out _);

    internal Endpoint[] Active(Flow flow, out bool complete)
    {
        complete = true;
        nint ptr = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint,Flow,uint,nint*,int>)Enumerator.Slot(3))(Enumerator.Handle,flow,1,&ptr), "EnumAudioEndpoints");
        using var list = new Com(ptr);
        uint count = list.UInt32(3);
        var result = new Endpoint[count];
        int written = 0;
        for (uint i = 0; i < count; i++)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint,uint,nint*,int>)list.Slot(4))(list.Handle,i,&ptr);
            if (hr < 0 || ptr == 0) { complete = false; continue; }
            using var device = new Com(ptr);
            string id;
            try { id = Id(device); }
            catch (COMException ex) { AudioDiagnosticHook.Record("Audio.Endpoints.ActiveId", ex); complete = false; continue; } // An unplugged item must not hide its siblings.
            string name = "";
            int? rate = null, channels = null, bits = null;
            try { (name, rate, channels, bits) = ReadProperties(device); }
            catch (COMException ex) { AudioDiagnosticHook.Record("Audio.Endpoints.ReadName", ex); } // The stable endpoint ID is usable without its friendly name.
            result[written++] = new(id, name, null, rate, channels, bits);
        }
        if (written != result.Length) Array.Resize(ref result, written);
        return result;
    }

    // Lightweight active-device walk that skips OpenPropertyStore / friendly-name reads and
    // hands each opened IMMDevice directly to the caller. Returns false if any item failed
    // to enumerate so fail-closed isolation checks can reject incomplete snapshots.
    internal bool ForEachActiveDevice(Flow flow, Func<string, Com, bool> visit)
    {
        nint ptr = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint,Flow,uint,nint*,int>)Enumerator.Slot(3))(Enumerator.Handle,flow,1,&ptr), "EnumAudioEndpoints");
        using var list = new Com(ptr);
        uint count = list.UInt32(3);
        for (uint i = 0; i < count; i++)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint,uint,nint*,int>)list.Slot(4))(list.Handle,i,&ptr);
            if (hr < 0 || ptr == 0) return false;
            using var device = new Com(ptr);
            string id;
            try { id = Id(device); }
            catch (COMException ex) { AudioDiagnosticHook.Record("Audio.Endpoints.ActiveId", ex); return false; }
            if (!visit(id, device)) return true;
        }
        return true;
    }
    internal Com Default(Flow flow, Role role)
    {
        nint ptr = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint,Flow,Role,nint*,int>)Enumerator.Slot(4))(Enumerator.Handle,flow,role,&ptr), "GetDefaultAudioEndpoint");
        return new(ptr);
    }
    internal Com Open(string id)
    {
        nint ptr = 0;
        fixed (char* name = id)
            Com.Check(((delegate* unmanaged[Stdcall]<nint,char*,nint*,int>)Enumerator.Slot(5))(Enumerator.Handle,name,&ptr),"GetDevice");
        return new(ptr);
    }
    internal static List<SessionInfo> Sessions(Com device)
    {
        var result = new List<SessionInfo>();
        VisitSessions(device, (pid, state, _) => result.Add(new(pid, state)));
        return result;
    }

    // The control is borrowed only during visit. A client retaining it must Query its own reference.
    internal static void VisitSessions(Com device, Action<uint, uint, Com> visit) => TryVisitSessions(device, visit);

    // Snapshot consumers can skip a disappearing session. A compatibility probe must
    // distinguish a complete quiet snapshot from a partially unreadable enumeration.
    internal static bool TryVisitSessions(Com device, Action<uint, uint, Com> visit)
    {
        bool complete = true;
        using var manager = Activate(device, SessionManager);
        nint ptr = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint,nint*,int>)manager.Slot(5))(manager.Handle,&ptr), "GetSessionEnumerator");
        using var sessions = new Com(ptr);
        uint count = sessions.UInt32(3);
        for (uint i = 0; i < count; i++)
        {
            if (((delegate* unmanaged[Stdcall]<nint,uint,nint*,int>)sessions.Slot(4))(sessions.Handle,i,&ptr) < 0 || ptr == 0)
            {
                complete = false;
                continue;
            }
            using var control = new Com(ptr);
            uint pid, state;
            try
            {
                using var control2 = control.Query(SessionControl2);
                pid = control2.UInt32(14);
                state = control.UInt32(3);
            }
            catch (COMException ex) { AudioDiagnosticHook.Record("Audio.Endpoints.VisitSession", ex); complete = false; continue; } // The session can disappear during enumeration.
            visit(pid, state, control);
        }
        return complete;
    }

    internal static string? DisplayName(Com control)
    {
        nint text = 0;
        try
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint,nint*,int>)control.Slot(4))(control.Handle,&text);
            return hr >= 0 ? Marshal.PtrToStringUni(text) : null;
        }
        finally { Marshal.FreeCoTaskMem(text); }
    }

    internal static string SessionId(Com control2, bool instance)
    {
        nint text = 0;
        try
        {
            Com.Check(((delegate* unmanaged[Stdcall]<nint,nint*,int>)control2.Slot(instance ? 13 : 12))(control2.Handle,&text),
                instance ? "GetSessionInstanceIdentifier" : "GetSessionIdentifier");
            return Marshal.PtrToStringUni(text) ?? "";
        }
        finally { Marshal.FreeCoTaskMem(text); }
    }

    internal static string? ConnectedAdapterId(Com device)
    {
        using var topology = Activate(device, new Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"));
        nint connection = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint,uint,nint*,int>)topology.Slot(4))(topology.Handle,0,&connection),
            "IDeviceTopology.GetConnector");
        using var connector = new Com(connection);
        nint text = 0;
        try
        {
            Com.Check(((delegate* unmanaged[Stdcall]<nint,nint*,int>)connector.Slot(10))(connector.Handle,&text),
                "IConnector.GetDeviceIdConnectedTo");
            return Marshal.PtrToStringUni(text);
        }
        finally { Marshal.FreeCoTaskMem(text); }
    }

    internal static string? IconPath(Com control)
    {
        nint text = 0;
        try
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint,nint*,int>)control.Slot(6))(control.Handle,&text);
            return hr >= 0 ? Marshal.PtrToStringUni(text) : null;
        }
        finally { Marshal.FreeCoTaskMem(text); }
    }

    internal static void SetDefault(string endpointId, Role role)
    {
        using var policy = Com.Create(new("870af99c-171d-4f9e-af0d-e63df40c2bc9"),new("f8679f50-850a-41cf-9c72-430f290290c8"));
        fixed (char* id = endpointId)
            Com.Check(((delegate* unmanaged[Stdcall]<nint,char*,Role,int>)policy.Slot(13))(policy.Handle,id,role),"SetDefaultEndpoint");
    }
    internal static (float Level, bool Muted) ReadVolume(Com volume, bool endpoint)
        => (volume.Scalar(endpoint ? 9 : 4),volume.UInt32(endpoint ? 15 : 6) != 0);
    internal static void SetVolume(Com volume, bool endpoint, float level, Guid context)
        => Com.Check(((delegate* unmanaged[Stdcall]<nint,float,Guid*,int>)volume.Slot(endpoint ? 7 : 3))(volume.Handle,level,&context),"set volume");
    internal static void SetMute(Com volume, bool endpoint, bool mute, Guid context)
        => Com.Check(((delegate* unmanaged[Stdcall]<nint,int,Guid*,int>)volume.Slot(endpoint ? 14 : 5))(volume.Handle,mute ? 1 : 0,&context),"set mute");
    public void Dispose() => Enumerator.Dispose();
}
