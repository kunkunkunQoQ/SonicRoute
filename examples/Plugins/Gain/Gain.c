// cl /LD /O2 /utf-8 Gain.c

__declspec(dllexport) int __cdecl sr_init_v1(const unsigned char *json, int bytes) {
    (void)json; (void)bytes;
    return 0; // intrinsic delay in 48 kHz frames
}

// Names are for display. The array order defines the audio parameter indices.
__declspec(dllexport) int __cdecl sr_parameters_v1(unsigned char *out, int capacity) {
    static const char schema[] =
        "[{\"key\":\"gain\",\"name\":\"Gain\",\"names\":{\"zh-CN\":\"\\u589e\\u76ca\"},"
        "\"type\":\"int\",\"min\":0,\"max\":100,\"default\":50,\"scale\":100,\"unit\":\"x\"},"
        "{\"key\":\"bypass\",\"name\":\"Bypass\",\"names\":{\"zh-CN\":\"\\u65c1\\u8def\"},"
        "\"type\":\"bool\",\"default\":false}]";
    int bytes = (int)sizeof(schema) - 1;
    if (capacity < bytes) return -1;
    for (int i = 0; i < bytes; ++i) out[i] = schema[i];
    return bytes;
}

static float gain(const int *p) { return p[1] ? 1.f : p[0] / 100.f; }

__declspec(dllexport) int __cdecl sr_curve_v1(const int *p, int count, float *y, int capacity) {
    if (count != 2 || capacity < 2) return 0;
    y[0] = 0;
    y[1] = gain(p);
    return 2;
}

__declspec(dllexport) int __cdecl sr_process_v2(float *stereo, int frames, long long stream, const int *p, int count) {
    (void)stream;
    if (count != 2 || ((unsigned long long)stereo & 63)) return -1;
    float level = gain(p);
    for (int i = 0; i < 2 * frames; ++i) stereo[i] *= level;
    return 0;
}

// Older hosts use fixed half gain.
__declspec(dllexport) int __cdecl sr_process_v1(float *stereo, int frames, long long stream) {
    (void)stream;
    for (int i = 0; i < 2 * frames; ++i) stereo[i] *= 0.5f;
    return 0;
}
