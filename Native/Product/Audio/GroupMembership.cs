using SonicRoute.Core;
using SonicRoute.Core.Models;

namespace SonicRoute.Native.Product;

internal static class GroupMembership
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    // Moving a primary route transfers the mic and forwarding state with it.
    // A physical destination creates a durable pending write in the same edit.
    internal static (AudioGroup[] Groups, PendingPlaybackRoute[]? Pending) Move(
        AppConfig.PlaybackRoutes state, string key, string label, string target, GroupForward[] forwards)
    {
        var (before, member) = state.Members.GetValueOrDefault(key);
        var group = state.Groups.FirstOrDefault(g => Ids.Equals(g.Target, target));
        if (AudioGroup.IsTarget(target) && group == null) throw new InvalidOperationException(L10n.T("Group.Missing"));
        if (group != null && Ids.Equals(before?.Id, group.Id)) return (state.Groups, state.Pending);
        var input = member?.Input ?? state.Pending?.FirstOrDefault(p => p.Key == key)?.Input;
        var pending = (state.Pending ?? []).Where(p => p.Key != key).ToList();
        if (group == null)
            pending.Add(new(key, target, input, forwards));
        // A record contains array fields; equality does not identify an ownership edge.
        var next = state.Groups.Select(g =>
        {
            if (Ids.Equals(g.Id, group?.Id)) return g with
            {
                Members = [.. g.Members, new GroupMember(key, member?.Label ?? label) { Input = input, Forwards = forwards }]
            };
            if (Ids.Equals(g.Id, before?.Id)) return g with { Members = g.Members.Where(m => m.Key != key).ToArray() };
            return g;
        }).ToArray();
        return (next, pending.Count == 0 ? null : pending.ToArray());
    }
}
