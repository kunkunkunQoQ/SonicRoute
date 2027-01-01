using System.Collections.Concurrent;
using System.Diagnostics;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed class PluginSource : IDisposable
{
    private sealed class Output(string id, PluginStreamMeta? meta = null) : IDisposable
    {
        internal readonly string Id = id;
        internal int DspStream;
        internal readonly PluginSink? Plugin = PluginHost.IsSink(id) ? new(id, meta) : null;
        internal readonly DesktopMirrorPlayer? Player = PluginHost.IsSink(id) || PcRoutingApi.IsPhoneOutputDevice(id) ? null :
            new(AudioService.IsSystemDefault(id) ? null : id, new MirrorMeasurement());
#if SONICROUTE_PHONE
        private AndroidPhonePcmPlayer? _phone;
        internal AndroidPcmSource? Pcm;
        internal void Connect()
        {
            if (!PcRoutingApi.IsPhoneOutputDevice(Id)) return;
            Pcm = new();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
            _phone = PcRoutingApi.CreatePhonePcmPlayer(Pcm, Id, timeout.Token);
            try
            {
                _phone.VerifyBeforePlaybackAsync(timeout.Token).GetAwaiter().GetResult();
                _phone.Play();
            }
            catch { Dispose(); throw; }
        }
        internal bool Healthy => _phone?.Failure == null;
#endif
        internal void Gain(float level)
        {
#if SONICROUTE_PHONE
            if (Pcm != null) Pcm.HeaderGain = level;
#endif
            if (Plugin != null) Plugin.Gain = level;
            Player?.SetGain((int)MathF.Round(100 * level), level == 0);
        }
        public void Dispose()
        {
#if SONICROUTE_PHONE
            _phone?.Dispose();
#endif
            Plugin?.Dispose();
            Player?.Dispose();
        }
    }

    internal readonly PluginSession Session;
    internal volatile PluginCapture? Analysis;
    internal readonly string Id;
    private readonly PluginSlot _slot;
    private readonly PluginNode _node;
    private readonly string _key, _stream = Guid.NewGuid().ToString("N");
    private readonly PluginRing _ring;
    private readonly object _gate = new();
    private readonly ConcurrentQueue<Output> _retired = new();
    private volatile PluginRoute _route;
    private volatile Output[] _outputs = [];
    private volatile bool _closed;
    private volatile string? _group;
    private float _groupGain = 1;
    private GroupForward[]? _forwards;
    private Task? _pump;
    internal string[] Outputs => _route.Outputs;

    internal PluginSource(PluginSlot slot, PluginNode node, PluginSession session)
    {
        _slot = slot;
        _node = node;
        Session = session;
        Id = slot.Address(node);
        _key = "ext:" + Id;
        lock (slot.State) _route = slot.State.Sources.GetValueOrDefault(Id) ??
            new([AudioService.SystemDefaultDeviceId], 100, false, []);
        PluginManifest.Check(_route.Outputs is { Length: > 0 and <= 32 } && _route.Gains != null && _route.Volume is >= 0 and <= 100);
        _ring = session.Open(node.Id, _stream);
    }

    internal AudioAppInfo App() => new()
    {
        ProcessId = 0, DisplayName = _node.Label, ProcessName = _key, ExternalSourceId = Id,
        ExternalPreferenceKey = Id, SourceLabel = _slot.Manifest.Title, HasActiveSession = true
    };

    private void Pump()
    {
        var pool = new CapturedPcmPool();
        CapturedPcmPool? wet = null;
        long sequence = 0;
        Span<int> leads = stackalloc int[32];
        Span<int> delays = stackalloc int[32];
        try
        {
            while (!_closed)
            {
                DrainRetired();
                _ring.Event.WaitOne();
                DrainRetired();
                while (!_closed)
                {
                    long now = Stopwatch.GetTimestamp();
                    var packet = pool.Rent(480, new CaptureTiming(now, now, 1, ++sequence, 1), false);
                    try
                    {
                        int read = _ring.Read(packet.Samples.AsSpan(0, 960));
                        if (read == 0) break;
                        if (read != 480) packet.Initialize(read, packet.Timing, false);
                        Analysis?.Write(packet.Span);
                        var effects = _slot.Host.Effects;
                        var group = _group;
                        var outputs = _outputs;
                        ulong dryMask = 0;
                        for (int i = 0; i < outputs.Length; i++)
                            if (outputs[i].Plugin is { Dry: true } dry)
                            {
                                if (i < 64) dryMask |= 1UL << i;
                                dry.Write(packet);
                            }
                        PluginEffects.Apply(effects, _key, group, null, (uint)Id.GetHashCode(), packet, ref wet);
                        for (int i = 0; i < outputs.Length; i++)
                        {
                            var lead = outputs[i].Player?.DeviceLeadAt(now) ?? 0;
                            delays[i] = PluginEffects.Delay(effects, _key, group, outputs[i].Id);
                            leads[i] = lead > 0 ? lead + delays[i] : 0;
                        }
                        for (int i = 0; i < outputs.Length; i++)
                        {
                            var output = outputs[i];
                            if (i < 64 && (dryMask & (1UL << i)) != 0) continue;
                            var delivered = PluginEffects.Apply(effects, _key, group, output.Id,
                                (uint)output.DspStream, packet, ref wet);
                            int target = MirrorSyncPlanner.TargetLeadFor(leads[..outputs.Length], i);
                            output.Player?.Write(delivered, Math.Max(0, target - delays[i]));
                            output.Plugin?.Write(delivered);
#if SONICROUTE_PHONE
                            output.Pcm?.Write(delivered.Span);
#endif
                            if (delivered != packet) delivered.Release();
                        }
                    }
                    finally { packet.Release(); }
                }
            }
        }
        catch (Exception e) { _slot.Log = e.Message; }
    }

    internal void Refresh()
    {
        try { lock (_gate) { if (_group == null) Apply(_route.Outputs); } }
        catch (Exception e) { _slot.Log = e.Message; }
    }

    internal void Group(AudioGroup? group, GroupMember? member, PendingPlaybackRoute? pending)
    {
        lock (_gate)
        {
            var previous = (_group, _groupGain, _forwards);
            try
            {
                _group = group?.Id;
                _groupGain = group == null ? 1 : group.Muted ? 0 : group.Volume / 100f;
                _forwards = group?.EffectiveForwards(member!).ToArray();
                if (group == null && pending != null)
                {
                    var forwards = pending.Forwards ?? [];
                    SetDirect([pending.Output, .. forwards.Select(f => f.Id)], forwards.ToDictionary(f => f.Id, f => f.Gain));
                }
                else Apply(group == null ? _route.Outputs :
                    [group.Output ?? AudioService.SystemDefaultDeviceId, .. _forwards!.Select(f => f.Id)]);
            }
            catch
            {
                (_group, _groupGain, _forwards) = previous;
                throw;
            }
        }
    }

    internal async Task<ControlReply> SelectAsync(AudioAppInfo app, AudioGroups groups, string[] outputs, string preferred)
    {
        using var turn = await RouteCoordinator.EnterAsync(_key).ConfigureAwait(false);
        if (await groups.SelectInTurnAsync(app, preferred, outputs).ConfigureAwait(false) is { } result) return result;
        lock (_gate)
        {
            SetDirect([preferred, .. outputs.Where(o => o != preferred)], _route.Gains);
            return new("ok");
        }
    }

    private void SetDirect(string[] ids, Dictionary<string, MirrorGainState> gains)
    {
        // Prepare the whole fan-out first. A failed write must leave the live
        // pump on the previous outputs, including their DSP stream leases.
        Apply(ids, _route with { Outputs = ids, Gains = gains });
    }

    private void Apply(string[] ids, PluginRoute? commit = null)
    {
        if (_closed) throw new ObjectDisposedException(Id);
        PluginManifest.Check(ids.Length is > 0 and <= 32 && !ids.Any(AudioGroup.IsTarget));
#if !SONICROUTE_PHONE
        PluginManifest.Check(!ids.Any(PcRoutingApi.IsPhoneOutputDevice));
#endif
        var previous = _outputs;
        List<Output> next = [];
        try
        {
            foreach (var id in ids.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var existing = previous.FirstOrDefault(o => string.Equals(o.Id, id, StringComparison.OrdinalIgnoreCase) &&
                    o.Plugin?.Online != false && o.Player?.Failure == null);
                var meta = PluginHost.IsSink(id) ? new PluginStreamMeta(Id, "plugin", _node.Label, _group) : null;
                var output = existing ?? new Output(id, meta) { DspStream = HashCode.Combine(Id, id) };
#if SONICROUTE_PHONE
                if (!output.Healthy) output = new Output(id, meta) { DspStream = HashCode.Combine(Id, id) };
                if (output != existing) output.Connect();
#endif
                next.Add(output);
            }
            if (commit != null) Store(commit, updateLevels: false);
        }
        catch { foreach (var item in next.Except(previous)) item.Dispose(); throw; }
        _outputs = next.ToArray();
        ApplyLevels();
        _pump ??= Task.Factory.StartNew(Pump, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        bool retired = false;
        foreach (var item in previous.Except(next))
        {
            _retired.Enqueue(item);
            retired = true;
        }
        if (retired) _ring.Event.Set();
    }

    private void DrainRetired()
    {
        while (_retired.TryDequeue(out var item))
        {
            PluginHost.ReleaseDspStream((uint)item.DspStream);
            item.Dispose();
        }
    }

    private void ApplyLevels()
    {
        foreach (var output in _outputs)
        {
            var gain = _forwards?.FirstOrDefault(f => f.Id == output.Id)?.Gain ??
                (_group == null && output.Id != _route.Outputs[0] ? Gain(output.Id) : MirrorGainState.Default);
            output.Gain(_route.Muted || gain.Muted ? 0 : _groupGain * _route.Volume * gain.VolumePercent / 10000f);
        }
    }

    private void Store(PluginRoute next, bool updateLevels = true)
    {
        lock (_slot.State)
        {
            bool existed = _slot.State.Sources.ContainsKey(Id);
            _slot.State.Sources[Id] = next;
            try { _slot.Save(); }
            catch
            {
                if (existed) _slot.State.Sources[Id] = _route;
                else _slot.State.Sources.Remove(Id);
                throw;
            }
        }
        _route = next;
        if (updateLevels) ApplyLevels();
    }

    internal VolumeState Volume(int? level, bool? mute, int delta, bool toggle)
    {
        lock (_gate)
        {
            if (level != null || mute != null || delta != 0 || toggle)
                Store(_route with { Volume = Math.Clamp(level ?? _route.Volume + delta, 0, 100),
                    Muted = toggle ? !_route.Muted : mute ?? _route.Muted });
            return new(_route.Volume, _route.Muted, 1);
        }
    }

    internal MirrorGainState Gain(string sink) => _route.Gains.GetValueOrDefault(sink, MirrorGainState.Default);
    internal MirrorGainState SetGain(string sink, int? level, bool? mute, bool toggle, int? maximum)
    {
        lock (_gate)
        {
            var gain = Gain(sink).WithChange(level, mute, toggle, maximum);
            Store(_route with { Gains = new(_route.Gains) { [sink] = gain } });
            return gain;
        }
    }

    public void Dispose()
    {
        Task? pump;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            pump = _pump;
            _ring.Event.Set();
        }
        void Cleanup()
        {
            DrainRetired();
            PluginHost.ReleaseDspStream((uint)Id.GetHashCode());
            foreach (var output in _outputs)
            {
                PluginHost.ReleaseDspStream((uint)output.DspStream);
                output.Dispose();
            }
            Session.Close(_stream);
        }
        if (pump == null || pump.IsCompleted) { Cleanup(); return; }
        try
        {
            if (pump.Wait(500)) { Cleanup(); return; }
        }
        catch { Cleanup(); return; }
        _ = pump.ContinueWith(_ => Cleanup(), TaskScheduler.Default);
    }
}
