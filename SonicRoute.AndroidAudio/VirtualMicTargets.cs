namespace SonicRoute.AndroidAudio;

/// <summary>A render→capture loopback pair that can stand in for a microphone.</summary>
public sealed record VirtualMicPair(string RenderId, string RenderName, string CaptureId, string CaptureName);

/// <summary>
/// Finds "virtual cable" loopback pairs (VB-CABLE, VAC, VoiceMeeter, SonicRoute 虚拟麦克风, …):
/// audio rendered into the pair's render endpoint is capturable from its capture endpoint,
/// which is what makes "phone as PC microphone" possible in user mode.
/// Only known loopback-cable families pair. Generic "virtual audio" devices (UU远程、
/// Steam Streaming、远控音频) expose independent render/capture endpoints whose render
/// side plays to the loudspeakers — pairing those would blast microphone audio instead
/// of exposing it as a recording endpoint.
/// </summary>
public static class VirtualMicTargets
{
    // Direction words stripped when comparing endpoint names; only devices whose group name
    // looks virtual are paired, so real "扬声器 (Realtek)" / "麦克风 (Realtek)" never match.
    private static readonly string[] DirectionWords =
        ["麦克风阵列", "麦克风", "扬声器", "输入", "输出", "Input", "Output", "(", ")", " "];

    /// <summary>Matches render endpoints to capture endpoints of the same virtual loopback device.</summary>
    public static List<VirtualMicPair> Match(
        IReadOnlyList<(string Id, string Name)> render,
        IReadOnlyList<(string Id, string Name)> capture)
    {
        var pairs = new List<VirtualMicPair>();
        foreach (var r in render)
        {
            string group = Normalize(r.Name);
            if (group.Length == 0 || !IsLoopbackCable(r.Name)) continue;
            foreach (var c in capture)
            {
                if (!string.Equals(group, Normalize(c.Name), StringComparison.OrdinalIgnoreCase)) continue;
                pairs.Add(new VirtualMicPair(r.Id, r.Name, c.Id, c.Name));
                break;
            }
        }
        // Preferred self-owned driver first, then the most common free cables.
        pairs.Sort((a, b) => Priority(a.RenderName).CompareTo(Priority(b.RenderName)));
        return pairs;
    }

    private static int Priority(string name) => name.ToLowerInvariant() switch
    {
        var n when n.Contains("sonicroute") => 0,
        var n when n.Contains("cable") => 1,
        var n when n.Contains("virtual audio cable") || n.Contains("line 1") => 2,
        var n when n.Contains("voicemeeter") => 3,
        _ => 4
    };

    // Whitelist of true render→capture loopback cable families. Everything else —
    // including UU远程/Steam Streaming and any real hardware — is never paired.
    private static bool IsLoopbackCable(string name)
    {
        string lower = name.ToLowerInvariant();
        return lower.Contains("vb-audio")              // VB-CABLE "CABLE Input/Output (VB-Audio Virtual Cable)", VoiceMeeter
            || lower.Contains("virtual audio cable")   // VAC "Line N (Virtual Audio Cable)"
            || lower.Contains("voicemeeter")
            || lower.Contains("sonicroute virtual");   // SonicRoute 自研虚拟麦克风
    }

    private static string Normalize(string name)
    {
        string result = name;
        foreach (string word in DirectionWords)
            result = result.Replace(word, "", StringComparison.OrdinalIgnoreCase);
        return result.Trim();
    }
}
