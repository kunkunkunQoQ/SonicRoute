namespace SonicRoute.Native.Audio;

/// <summary>
/// Zero-dependency hook allowing the decoupled Native.Audio assembly to report
/// rate-limited operational failures into the host's structured diagnostic counters.
/// </summary>
internal static class AudioDiagnosticHook
{
    private static Action<string, Exception?>? _sink;

    internal static void Attach(Action<string, Exception?>? sink) =>
        Volatile.Write(ref _sink, sink);

    internal static void Record(string category, Exception? error = null) =>
        Volatile.Read(ref _sink)?.Invoke(category, error);
}
