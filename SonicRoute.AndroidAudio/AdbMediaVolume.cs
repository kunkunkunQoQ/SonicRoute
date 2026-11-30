using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace SonicRoute.AndroidAudio;

// A scoped, observable STREAM_MUSIC level. Reading never writes, wakes a helper, or implies
// permission to change an individual app's gain. All work is initiated by an open menu or a command.
internal sealed partial class AdbMediaVolume
{
    private readonly ConditionalWeakTable<AndroidDevice, State> states = new();
    private sealed class State
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal volatile Sample? Latest;
    }
    private sealed record Sample(CancellationToken Lease, Level? Level, long ValidUntil, long RejectWritesUntil);
    internal readonly record struct Level(int Index, int Min, int Max)
    {
        internal int Percent => (int)Math.Round((Index - Min) * 100d / (Max - Min), MidpointRounding.AwayFromZero);
        internal int FromPercent(int percent) => Min + (int)Math.Round(percent * (Max - Min) / 100d, MidpointRounding.AwayFromZero);
    }

    [GeneratedRegex(@"^\[V\] volume is ([0-9]+) in range \[([0-9]+)\.\.([0-9]+)\]$", RegexOptions.CultureInvariant)]
    private static partial Regex LevelLine();
    internal static Level? Parse(string output)
    {
        bool music = false;
        Level? level = null;
        foreach (string line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (line == "[V] will control stream=3 (STREAM_MUSIC)") music = true;
            if (!line.StartsWith("[V] volume is ", StringComparison.Ordinal)) continue;
            var match = LevelLine().Match(line);
            if (level != null || !match.Success || !int.TryParse(match.Groups[1].Value, out int index)
                || !int.TryParse(match.Groups[2].Value, out int min) || !int.TryParse(match.Groups[3].Value, out int max)
                || max <= min || max > 100000 || index < min || index > max) return null;
            level = new(index, min, max);
        }
        return music ? level : null;
    }

    private Sample? Latest(AndroidDevice device, CancellationToken lease) =>
        !lease.IsCancellationRequested && states.TryGetValue(device, out var state) && state.Latest is { } value
            && value.Lease == lease && Environment.TickCount64 < value.ValidUntil ? value : null;
    internal bool HasRecentProbe(AndroidDevice device, CancellationToken lease) => Latest(device, lease) != null;
    internal bool Readable(AndroidDevice device, CancellationToken lease) => !lease.IsCancellationRequested &&
        states.TryGetValue(device, out var state) && state.Latest is { Level: not null } sample && sample.Lease == lease;
    internal bool CanAdjust(AndroidDevice device, CancellationToken lease) =>
        Readable(device, lease) && states.TryGetValue(device, out var state) && state.Latest is { } sample &&
            Environment.TickCount64 >= sample.RejectWritesUntil;

    internal async Task<int> RunAsync(AdbClient adb, AndroidDevice device, int? percent, bool probe,
        CancellationToken lease, CancellationToken cancel)
    {
        if (device.IsApp || device.AndroidUserId is not (>= 0 and <= 21474)) throw new SrapException("unsupported");
        if (percent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(percent));
        var state = states.GetValue(device, static _ => new());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lease, cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var ct = timeout.Token;
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var saved = Latest(device, lease);
            if (probe && saved != null) return saved.Level?.Percent ?? throw new SrapException("unsupported");
            var transport = await adb.ResolveTransportAsync(ct).ConfigureAwait(false);
            long rejected = saved?.RejectWritesUntil ?? 0;
            if (percent.HasValue && rejected > Environment.TickCount64) throw new SrapException("unavailable");
            string prefix = "[ \"$(am get-current-user)\" = " + device.AndroidUserId.Value.ToString(CultureInfo.InvariantCulture)
                + " ] && cmd media_session volume --stream 3 ";
            async Task<Level> ReadOrSet(int? index)
            {
                ct.ThrowIfCancellationRequested();
                string command = prefix + (index == null ? "--get" : "--set " + index.Value.ToString(CultureInfo.InvariantCulture) + " --get");
                // The general AdbClient.RunAsync retries a socket failure. A lost write response is ambiguous.
                var result = await transport.RunShellAsync(device.CommandTarget, command, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error)) throw new SrapException("unavailable");
                return Parse(result.Output) ?? throw new SrapException("unsupported");
            }
            void Publish(Level? read, long reject) =>
                state.Latest = new(lease, read, Environment.TickCount64 + 30000, reject);
            Level actual;
            try
            {
                actual = percent.HasValue && saved?.Level is { } previous ? previous : await ReadOrSet(null).ConfigureAwait(false);
            }
            catch when (!lease.IsCancellationRequested && !cancel.IsCancellationRequested)
            {
                Publish(null, 0);
                throw;
            }
            if (percent is { } requested)
            {
                int index = actual.FromPercent(requested);
                try
                {
                    actual = await ReadOrSet(index).ConfigureAwait(false);
                    if (actual.Index != index) throw new SrapException("unavailable");
                    rejected = 0;
                }
                catch when (!lease.IsCancellationRequested && !cancel.IsCancellationRequested)
                {
                    // Keep read-only access. The next explicit refresh reads the actual level.
                    Publish(actual, Environment.TickCount64 + 30000);
                    throw;
                }
            }
            Publish(actual, rejected);
            return actual.Percent;
        }
        finally { state.Gate.Release(); }
    }
}
