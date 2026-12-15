namespace SonicRoute.AndroidAudio;

// Shared only by requests for the same saved Android user and identity proof.
internal sealed class WirelessReconnectAttempt
{
    internal volatile string? LatestAddress;
    internal string Stage = "read";
    internal int Candidates, Dials;
    internal readonly long Started = Environment.TickCount64;
    internal string Summary => $"stage={Stage} elapsedMs={Environment.TickCount64 - Started} candidates={Candidates} dials={Dials}";
}
