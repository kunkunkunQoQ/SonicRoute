namespace SonicRoute.Native.Product;

// Owned by one pointer gesture. Coalesced requests retain it until their final write.
internal sealed class VolumeDrag
{
    private string[]? _selection;
    private string? _source, _route;
    private int _start, _last;
    private readonly Dictionary<string, (int Start, int Last)> _peers = new(StringComparer.OrdinalIgnoreCase);
    internal volatile bool Save = false;

    internal int Delta(string[] selection, string route, string source, int before, int actual)
    {
        if (_selection != selection || _source != source || _route != route || _last != before)
        {
            _selection = selection;
            _source = source;
            _route = route;
            _start = before;
            _peers.Clear();
        }
        _last = actual;
        return actual - _start;
    }

    internal int Start(string id, int before, int step, int delta)
    {
        if (_peers.TryGetValue(id, out var peer) && peer.Last == before) return peer.Start;
        // A newly connected or independently edited peer joins from its current level.
        int start = before + step - delta;
        _peers[id] = (start, before);
        return start;
    }

    internal void Applied(string id, int actual) => _peers[id] = (_peers[id].Start, actual);
}

internal readonly record struct VolumeLink(string[] Selection, string Source, int Step, int Delta,
    bool? Mute, VolumeDrag? Drag)
{
    internal static VolumeLink Begin(string[] selection, string route, string source, int before, int actual,
        bool? mute, VolumeDrag? drag)
    {
        int step = actual - before;
        return new(selection, source, step, drag?.Delta(selection, route, source, before, actual) ?? step, mute, drag);
    }

    internal bool Changed => Step != 0 || Mute.HasValue;
    internal bool Peer(string id) => !StringComparer.OrdinalIgnoreCase.Equals(id, Source);

    internal (int? Level, bool? Mute) Target(string id, int level, bool muted, int maximum = 100)
    {
        int? next = null;
        if (Step != 0)
        {
            int start = Drag?.Start(id, level, Step, Delta) ?? level;
            int value = Math.Clamp(start + Delta, 0, Math.Min(100, maximum));
            if (value != level) next = value;
        }
        return (next, Mute == muted ? null : Mute);
    }
}
