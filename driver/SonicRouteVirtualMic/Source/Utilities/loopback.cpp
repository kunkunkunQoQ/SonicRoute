/*++

Copyright (c) Microsoft Corporation All Rights Reserved
Adapted for SonicRoute Virtual Microphone (loopback ring).

Module Name:

    loopback.cpp

Abstract:

    Render-to-capture loopback ring.  See loopback.h.

--*/

#include "common.h"
#include "loopback.h"

CSonicRouteLoopback g_Loopback;

#pragma code_seg("PAGE")
CSonicRouteLoopback::CSonicRouteLoopback()
    : m_Ring(NULL), m_ReadOffset(0), m_WriteOffset(0), m_Fill(0)
{
    PAGED_CODE();
    KeInitializeSpinLock(&m_Lock);
}

VOID CSonicRouteLoopback::Reset()
{
    PAGED_CODE();
    KIRQL oldIrql;
    KeAcquireSpinLock(&m_Lock, &oldIrql);
    m_ReadOffset = 0;
    m_WriteOffset = 0;
    m_Fill = 0;
    KeReleaseSpinLock(&m_Lock, oldIrql);
}
#pragma code_seg()

//=============================================================================
// Caller holds m_Lock.  The ring is allocated on first stream activity so the
// constructor stays a simple passive-level initializer.
//=============================================================================
PUCHAR CSonicRouteLoopback::EnsureRing()
{
    if (m_Ring != NULL)
    {
        return m_Ring;
    }
    m_Ring = (PUCHAR)ExAllocatePool2(POOL_FLAG_NON_PAGED, LOOPBACK_RING_BYTES, LOOPBACK_POOLTAG);
    return m_Ring;
}

VOID CSonicRouteLoopback::PushRender(_In_reads_bytes_(ByteCount) const UCHAR* Source, _In_ ULONG ByteCount)
{
    if (Source == NULL || ByteCount == 0)
    {
        return;
    }
    KIRQL oldIrql;
    KeAcquireSpinLock(&m_Lock, &oldIrql);
    PUCHAR ring = EnsureRing();
    while (ring != NULL && ByteCount > 0)
    {
        // Overflow policy: drop the oldest audio so the microphone follows the
        // phone in real time instead of building up unbounded delay.
        if (m_Fill == LOOPBACK_RING_BYTES)
        {
            ULONG drop = MIN(ByteCount, LOOPBACK_RING_BYTES);
            m_ReadOffset = (m_ReadOffset + drop) % LOOPBACK_RING_BYTES;
            m_Fill -= drop;
            continue;
        }
        ULONG run = MIN(ByteCount, LOOPBACK_RING_BYTES - m_WriteOffset);
        run = MIN(run, LOOPBACK_RING_BYTES - m_Fill);
        RtlCopyMemory(ring + m_WriteOffset, Source, run);
        m_WriteOffset = (m_WriteOffset + run) % LOOPBACK_RING_BYTES;
        m_Fill += run;
        Source += run;
        ByteCount -= run;
    }
    KeReleaseSpinLock(&m_Lock, oldIrql);
}

VOID CSonicRouteLoopback::PullCapture(_Out_writes_bytes_(ByteCount) UCHAR* Destination, _In_ ULONG ByteCount)
{
    if (Destination == NULL || ByteCount == 0)
    {
        return;
    }
    KIRQL oldIrql;
    KeAcquireSpinLock(&m_Lock, &oldIrql);
    PUCHAR ring = EnsureRing();
    ULONG served = 0;
    while (ring != NULL && ByteCount > 0 && m_Fill > 0)
    {
        ULONG run = MIN(ByteCount, LOOPBACK_RING_BYTES - m_ReadOffset);
        run = MIN(run, m_Fill);
        RtlCopyMemory(Destination + served, ring + m_ReadOffset, run);
        m_ReadOffset = (m_ReadOffset + run) % LOOPBACK_RING_BYTES;
        m_Fill -= run;
        served += run;
        ByteCount -= run;
    }
    if (ByteCount > 0)
    {
        // Underrun: silence keeps capture clients running without artifacts.
        RtlZeroMemory(Destination + served, ByteCount);
    }
    KeReleaseSpinLock(&m_Lock, oldIrql);
}
