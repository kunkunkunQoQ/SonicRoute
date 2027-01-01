#pragma once
#include <windows.h>
#include <stdint.h>
#include <string.h>

#ifdef __cplusplus
#define SR_EXPORT extern "C" __declspec(dllexport)
#else
#define SR_EXPORT __declspec(dllexport)
#endif
#define SR_INIT SR_EXPORT int __cdecl sr_init_v1(const unsigned char *json, int bytes)
#define SR_PROCESS SR_EXPORT int __cdecl sr_process_v1(float *stereo, int frames, int64_t stream)
#define SR_PROCESS_PARAMS SR_EXPORT int __cdecl sr_process_v2(float *stereo, int frames, int64_t stream, const int *params, int count)
#define SR_PARAMETERS SR_EXPORT int __cdecl sr_parameters_v1(unsigned char *out, int capacity)
#define SR_CURVE SR_EXPORT int __cdecl sr_curve_v1(const int *params, int count, float *out, int capacity)
#define SR_RESET SR_EXPORT void __cdecl sr_reset_v1(int64_t stream)
#define SR_RELEASE SR_EXPORT void __cdecl sr_release_stream_v1(int64_t stream)
#define SR_SHUTDOWN SR_EXPORT void __cdecl sr_shutdown_v1(void)
#define SR_RATE 48000
#define SR_CHANNELS 2
#define SR_CAPACITY 8192
#define SR_HEADER 192

/* For a process sink only. Never wait on I/O or take locks in SR_PROCESS. */
typedef struct sr_reader { HANDLE map, signal; unsigned char *base; } sr_reader;
static inline void sr_close(sr_reader *s) {
    if (s->base) UnmapViewOfFile(s->base);
    if (s->signal) CloseHandle(s->signal);
    if (s->map) CloseHandle(s->map);
    memset(s, 0, sizeof *s);
}
static inline int sr_open(sr_reader *s, const wchar_t *map, const wchar_t *signal) {
    memset(s, 0, sizeof *s);
    s->map = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, map);
    if (s->map) s->base = (unsigned char *)MapViewOfFile(s->map, FILE_MAP_READ | FILE_MAP_WRITE,
        0, 0, SR_HEADER + SR_CAPACITY * 8);
    if (s->base && *(uint32_t *)s->base == 0x31525253 && *(uint32_t *)(s->base + 4) == SR_CAPACITY)
        s->signal = OpenEventW(SYNCHRONIZE, FALSE, signal);
    if (!s->signal) { sr_close(s); return -1; }
    return 0;
}
static inline int sr_read(sr_reader *s, float *out, int max_frames) {
    if (!s->base || !out || max_frames <= 0) return -1;
    LONG64 w = InterlockedCompareExchange64((volatile LONG64 *)(s->base + 64), 0, 0);
    LONG64 r = InterlockedCompareExchange64((volatile LONG64 *)(s->base + 128), 0, 0);
    if (r < 0 || w < r || w - r > SR_CAPACITY) return -1;
    int n = (int)(w - r);
    if (n > max_frames) n = max_frames;
    int start = (int)(r & (SR_CAPACITY - 1));
    int first = SR_CAPACITY - start;
    if (first > n) first = n;
    memcpy(out, s->base + SR_HEADER + start * 8, first * 8);
    if (first < n) memcpy(out + 2 * first, s->base + SR_HEADER, (n - first) * 8);
    InterlockedExchange64((volatile LONG64 *)(s->base + 128), r + n);
    return n;
}
