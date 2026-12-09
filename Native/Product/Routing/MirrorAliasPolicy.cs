namespace SonicRoute.Native.Product;

internal static class MirrorAliasPolicy
{
    // Called on the capture thread. No maps or temporary arrays per packet. Return
    // the loudest live alias ONCE, at the first occurrence; ties retain their order.
    internal static int Winner<T>(T[] sinks, int index, Func<T, string?> endpoint, Func<T, int> gain)
    {
        var id = endpoint(sinks[index]);
        if (string.IsNullOrEmpty(id)) return -1;
        for (int i = 0; i < index; i++)
            if (string.Equals(endpoint(sinks[i]), id, StringComparison.OrdinalIgnoreCase)) return -1;

        int best = index, level = gain(sinks[index]);
        for (int i = index + 1; i < sinks.Length; i++)
        {
            if (!string.Equals(endpoint(sinks[i]), id, StringComparison.OrdinalIgnoreCase)) continue;
            int candidate = gain(sinks[i]);
            if (candidate > level) { best = i; level = candidate; }
        }
        return level < 0 ? -1 : best;
    }
}
