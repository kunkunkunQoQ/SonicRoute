using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SonicRoute.Native.Product;

internal sealed unsafe partial class PluginDsp
{
    private delegate* unmanaged[Cdecl]<int*, int, float*, int, int> _curve;
    private volatile int[] _values = [];
    private int _samplingCurve, _samplingTelemetry;
    internal PluginField[] Fields { get; private set; } = [];
    private Lazy<Task<float[]>>? _preview;
    internal Lazy<Task<float[]>>? Preview => Volatile.Read(ref _preview);

    private void InitializeControls(PluginState state)
    {
        if (_processV2 != null && NativeLibrary.TryGetExport(_library, "sr_parameters_v1", out var address))
        {
            var describe = (delegate* unmanaged[Cdecl]<byte*, int, int>)address;
            var bytes = new byte[32768];
            int size;
            fixed (byte* buffer = bytes) size = describe(buffer, bytes.Length);
            PluginManifest.Check(size > 0 && size <= bytes.Length);
            Fields = JsonSerializer.Deserialize(bytes.AsSpan(0, size), PluginJson.Default.PluginFieldArray)
                ?? throw new InvalidDataException();
            PluginManifest.Check(Fields.Length <= 256);
            var keys = new HashSet<string>(state.Settings.Keys);
            foreach (var field in Fields)
            {
                PluginManifest.Check(field != null && field.Type != "string" && keys.Add(field.Key));
                field.Validate();
            }
        }
        if (NativeLibrary.TryGetExport(_library, "sr_curve_v1", out var curve))
            _curve = (delegate* unmanaged[Cdecl]<int*, int, float*, int, int>)curve;
        if (Fields.Length > 0 || _curve != null) Publish(state.Parameters);
    }

    // Only the management queue builds snapshots. The audio callback reads a
    // single immutable array reference for the entire packet, including tails.
    internal void Publish(Dictionary<string, string>? saved)
    {
        int[] values = new int[Fields.Length];
        for (int i = 0; i < Fields.Length; i++)
        {
            var field = Fields[i];
            string value = saved?.GetValueOrDefault(field.Key) ?? field.Default;
            if (!field.Accepts(value)) value = field.Default;
            values[i] = field.Type switch
            {
                "bool" => value == "true" ? 1 : 0,
                "enum" => Array.IndexOf(field.Choices, value),
                _ => int.Parse(value, CultureInfo.InvariantCulture)
            };
        }
        _values = values;
        if (_curve != null)
        {
            Lazy<Task<float[]>>? lazy = null;
            lazy = new(() => Task.Run(() => SampleCurve(values, retryTarget: lazy)));
            Volatile.Write(ref _preview, lazy);
        }
    }

    internal string Display(int index)
    {
        int value = _values[index];
        return Fields[index].Type switch
        {
            "bool" => value == 0 ? "false" : "true",
            "enum" => Fields[index].Choices[value],
            _ => value.ToString(CultureInfo.InvariantCulture)
        };
    }

    private float[] SampleCurve(int[] values, int length = 128, bool normalized = true, Lazy<Task<float[]>>? retryTarget = null)
    {
        if (Bypassed || Volatile.Read(ref _closed) != 0) return [];
        bool acquired = Interlocked.CompareExchange(ref _samplingCurve, 1, 0) == 0;
        if (!acquired && retryTarget != null)
        {
            for (int attempt = 0; attempt < 30 && !acquired && !Bypassed && Volatile.Read(ref _closed) == 0; attempt++)
            {
                Thread.Sleep(5);
                acquired = Interlocked.CompareExchange(ref _samplingCurve, 1, 0) == 0;
            }
        }
        if (!acquired)
        {
            if (retryTarget != null && !Bypassed && Volatile.Read(ref _closed) == 0)
            {
                Lazy<Task<float[]>>? retry = null;
                retry = new(() => Task.Run(() => SampleCurve(values, length, normalized, retryTarget: retry)));
                Interlocked.CompareExchange(ref _preview, retry, retryTarget);
            }
            return [];
        }
        if (!Enter())
        {
            Volatile.Write(ref _samplingCurve, 0);
            return [];
        }
        try
        {
            var samples = new float[length];
            int count;
            fixed (int* p = values)
            fixed (float* y = samples) count = _curve(p, values.Length, y, samples.Length);
            if (count < 2 || count > samples.Length) return [];
            for (int i = 0; i < count; i++)
                if (!float.IsFinite(samples[i]) || normalized && samples[i] is < 0 or > 1) return [];
            return count == samples.Length ? samples : samples[..count];
        }
        catch (Exception)
        {
            FaultReason = "exception";
            Volatile.Write(ref _bypass, 1);
            return [];
        }
        finally
        {
            Volatile.Write(ref _samplingCurve, 0);
            Interlocked.Decrement(ref _active);
        }
    }
}
