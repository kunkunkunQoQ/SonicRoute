using System.Diagnostics;

namespace SonicRoute.Native.Ui;

internal sealed partial class UiHitMap
{
    private struct Interaction(string id)
    {
        internal readonly string Id = id;
        internal float Target;
        internal UiTransition Amount;
    }

    private List<Interaction>? _interactions;
    private bool _animateInteraction;
    internal bool HasInteractionAnimation { get; private set; }

    internal bool PrepareInteraction(bool enabled)
    {
        if (!enabled)
        {
            ResetInteraction();
            return false;
        }

        _animateInteraction = true;
        string? id = Hovered is { AnimateColor: true } item ? item.Id : null;
        if (id == null && _interactions == null) return false;
        var interactions = _interactions ??= new List<Interaction>(3);
        float desired = id == ActiveId ? 2f : 1f;
        long now = Stopwatch.GetTimestamp();
        for (int i = 0; i < interactions.Count; i++)
        {
            var state = interactions[i];
            bool current = id == state.Id;
            float target = current ? desired : 0f;
            if (target != state.Target)
            {
                state.Target = target;
                state.Amount.Retarget(target, now, target == 2f ? 60 : 85);
                interactions[i] = state;
                HasInteractionAnimation |= state.Amount.Running;
            }
            if (current) id = null;
        }
        if (id != null)
        {
            var next = new Interaction(id) { Target = desired };
            next.Amount.Retarget(desired, now, desired == 2f ? 60 : 85);
            interactions.Add(next);
            HasInteractionAnimation = true;
        }
        return HasInteractionAnimation;
    }

    internal bool AdvanceInteraction(long now)
    {
        if (!HasInteractionAnimation || _interactions is not { } states) return false;
        HasInteractionAnimation = false;
        for (int i = states.Count - 1; i >= 0; i--)
        {
            var state = states[i];
            state.Amount.Advance(now);
            if (state.Amount.Value == 0f && !state.Amount.Running) states.RemoveAt(i);
            else states[i] = state;
            HasInteractionAnimation |= state.Amount.Running;
        }
        return true;
    }

    internal UiColor InteractionColor(string id, UiColor normal, UiColor hover, UiColor pressed, bool keepInstantHover = false)
    {
        if (!_animateInteraction) return !keepInstantHover && IsActive(id) ? pressed : IsHover(id) ? hover : normal;
        if (_interactions is not { } states) return normal;
        foreach (var state in states)
        {
            if (state.Id != id) continue;
            float value = state.Amount.Value;
            return value <= 1f ? UiColor.Blend(normal, hover, value) : UiColor.Blend(hover, pressed, value - 1f);
        }
        return normal;
    }

    internal void ResetInteraction()
    {
        _interactions?.Clear();
        _animateInteraction = HasInteractionAnimation = false;
    }
}
