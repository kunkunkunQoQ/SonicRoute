#if !SONICROUTE_PHONE
namespace SonicRoute.AndroidAudio;

// Only the local WASAPI lease contract is needed in Lite.
internal interface IPcProcessSilenceLease : IDisposable
{
    void Release(bool restorePreviousEndpoint);
    CancellationToken Invalidated => CancellationToken.None;
}
#endif
