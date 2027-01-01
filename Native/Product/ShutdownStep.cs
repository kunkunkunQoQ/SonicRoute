using SonicRoute.Core;

namespace SonicRoute.Native.Product;

// One failure must not strand other resources during process shutdown.
internal static class ShutdownStep
{
    internal static void Run(string component, Action stop)
    {
        try { stop(); }
        catch (Exception ex) { ExceptionDiagnostics.Record("Shutdown." + component, ex); }
    }
}
