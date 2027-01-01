using SonicRoute.Native.Audio;
using SonicRoute.Native.Product;

internal static partial class Program
{
    private static void CheckTopology()
    {
        var catalog = new AudioTopologyService.Catalog();
        Endpoint[] devices = [new("first", "A"), new("second", "B")];
        int reads = 0;
        bool valid = true;
        AudioTopologyService.Snapshot Probe()
        {
            Interlocked.Increment(ref reads);
            return new(valid ? devices : [devices[0]], DeviceNotificationHub.Revision, valid);
        }
        AudioTopologyService.Snapshot Read(bool force = false) => catalog.Read(Flow.Render, null, force, Probe);
        var first = Read();
        Parallel.For(0, 24, i => { if (Read().Items != devices) throw new InvalidOperationException(); });
        Check(reads == 1 && first.Current, "simultaneous readers share one complete endpoint walk");
        DeviceNotificationHub.Invalidate();
        Check(!first.Current && Read().Current && reads == 2, "topology notification expires a published generation");
        valid = false;
        var partial = Read(force: true);
        bool refused = false;
        try { partial.RequireComplete(); }
        catch (System.Runtime.InteropServices.COMException) { refused = true; }
        Check(refused && !partial.Current && partial.Items.Length == 1, "a partial walk cannot authorize removal or routing");
        valid = true;
        Check(Read().RequireComplete().Length == 2 && reads == 4, "a failed forced refresh is not cached as an empty endpoint");
        var raced = catalog.Read(Flow.Render, null, true, () =>
        {
            var snapshot = Probe();
            DeviceNotificationHub.Invalidate();
            return snapshot;
        });
        Check(!raced.Current && Read().Current && reads == 6, "a notification during enumeration invalidates the whole read");
        using var resumed = new ManualResetEventSlim();
        int count = 0;
        using var retry = new AudioTopologyService.Recovery(() => { Interlocked.Increment(ref count); resumed.Set(); });
        retry.Report(false);
        retry.Report(false);
        Check(resumed.Wait(3000) && count == 1, "incomplete topology coalesces one delayed retry");
        retry.Report(true);
        retry.Report(false);
        retry.Dispose();
        Thread.Sleep(420);
        Check(count == 1, "releasing the last watcher cancels recovery");
    }
}
