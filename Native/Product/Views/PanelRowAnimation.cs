using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed class DeviceReveal
{
    internal PanelAppRow? Source;
    internal PanelRowLayout Layout;
    internal UiTransition Amount;
    internal float CollapsedHeight, DeviceWidth;
    internal bool ShowInputs;
    internal string? Language;
}

internal static class PanelRowAnimation
{
    internal static void Retarget(Dictionary<string, DeviceReveal> rows, string? previous, string? selected, long now)
    {
        if (previous != null && previous != selected && rows.TryGetValue(previous, out var oldReveal))
            oldReveal.Amount.Retarget(0f, now, 140);
        if (selected != null)
        {
            if (!rows.TryGetValue(selected, out var reveal))
                rows.Add(selected, reveal = new DeviceReveal());
            reveal.Amount.Retarget(1f, now, 180);
        }
    }

    internal static bool Advance(Dictionary<string, DeviceReveal> rows, string? selected, bool animate, long now)
    {
        bool revealChanged = false;
        foreach (var (id, reveal) in rows)
        {
            if (reveal.Amount.Running && !animate)
            {
                reveal.Amount.Set(id == selected ? 1f : 0f);
                revealChanged = true;
            }
            else revealChanged |= reveal.Amount.Advance(now);
            if (!reveal.Amount.Running && reveal.Amount.Value == 0f) rows.Remove(id);
        }
        return revealChanged;
    }
}
