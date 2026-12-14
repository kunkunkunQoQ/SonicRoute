/*++

Copyright (c) Microsoft Corporation All Rights Reserved
Adapted for SonicRoute Virtual Microphone (loopback ring).

Module Name:

    loopback.h

Abstract:

    Render-to-capture loopback ring shared by the two WaveRT streams of the
    SonicRoute virtual cable.  The render stream pushes the PCM the OS plays
    into the ring; the capture stream pulls it into the microphone DMA buffer
    (silence on underrun).  This is the VB-CABLE data path: SonicRoute feeds
    the microphone by rendering to the "SonicRoute Virtual Microphone" render
    endpoint, and applications capture from the same-named capture endpoint.

    A single static instance (g_Loopback) is used: the adapter is ROOT
    enumerated once (ROOT\SonicRouteVirtualMic), so exactly one render and one
    capture stream exist per system.

--*/

#ifndef _SONICROUTE_LOOPBACK_H_
#define _SONICROUTE_LOOPBACK_H_

//=============================================================================
// The ring holds ~250 ms of 48 kHz / 2 ch / 16-bit PCM.  The streams move
// ~10 ms per update, so the depth only absorbs scheduling jitter.
//=============================================================================
#define LOOPBACK_RING_BYTES         (48 * 2 * 2 * 250)
#define LOOPBACK_POOLTAG            'bLcS'      // ScLb

class CSonicRouteLoopback
{
public:
    CSonicRouteLoopback();

    // Called at PASSIVE_LEVEL from stream Init/Close.
    VOID Reset();

    // IRQL <= DISPATCH_LEVEL, called from the WaveRT stream position update.
    // PushRender copies PCM the OS rendered into the ring (dropped on overflow).
    // PullCapture fills the capture DMA buffer from the ring (silence on underrun).
    VOID PushRender(_In_reads_bytes_(ByteCount) const UCHAR* Source, _In_ ULONG ByteCount);
    VOID PullCapture(_Out_writes_bytes_(ByteCount) UCHAR* Destination, _In_ ULONG ByteCount);

private:
    // Caller holds m_Lock.  Allocates the ring on first use.
    PUCHAR EnsureRing();

    KSPIN_LOCK      m_Lock;
    PUCHAR          m_Ring;
    ULONG           m_ReadOffset;
    ULONG           m_WriteOffset;
    ULONG           m_Fill;
};

extern CSonicRouteLoopback g_Loopback;

#endif  // _SONICROUTE_LOOPBACK_H_
