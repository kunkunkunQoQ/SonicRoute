// Zero-header C fixture (same minimal toolchain style as Fault.c and Gain.c).
__declspec(dllimport) void __stdcall Sleep(unsigned long ms);
__declspec(dllimport) int __stdcall QueryPerformanceCounter(long long *count);
__declspec(dllimport) int __stdcall QueryPerformanceFrequency(long long *freq);
__declspec(dllimport) void * __stdcall CreateFileA(const char *name, unsigned long access, unsigned long share,
    void *sa, unsigned long disp, unsigned long flags, void *tmpl);
__declspec(dllimport) int __stdcall WriteFile(void *handle, const void *buf, unsigned long len,
    unsigned long *written, void *ov);
__declspec(dllimport) int __stdcall CloseHandle(void *handle);

static char g_pkg[512];
static char g_data[512];
static int g_pkg_len = 0;
static int g_data_len = 0;
static int g_paths_seen = 0;
static int g_init_saw_paths = 0;
static int g_telemetry_calls = 0;

static void busy_wait_ms(double ms) {
    long long freq = 1, start = 0, now = 0;
    QueryPerformanceFrequency(&freq);
    QueryPerformanceCounter(&start);
    long long target = start + (long long)(freq * ms / 1000.0);
    do {
        QueryPerformanceCounter(&now);
    } while (now < target);
}

static void write_marker(const char *name, const char *content, int content_len) {
    if (g_data_len <= 0) return;
    char path[600];
    int pos = 0;
    for (int i = 0; i < g_data_len && pos < 540; ++i) path[pos++] = g_data[i];
    path[pos++] = '\\';
    for (int i = 0; name[i] && pos < 599; ++i) path[pos++] = name[i];
    path[pos] = '\0';
    void *h = CreateFileA(path, 0x40000000u /*GENERIC_WRITE*/, 0, 0, 2 /*CREATE_ALWAYS*/, 0x80 /*NORMAL*/, 0);
    if (h != (void *)-1 && h != 0) {
        unsigned long written = 0;
        WriteFile(h, content, (unsigned long)content_len, &written, 0);
        CloseHandle(h);
    }
}

__declspec(dllexport) void __cdecl sr_set_paths_v1(const unsigned char *pkg, int pkg_bytes,
                                                   const unsigned char *data, int data_bytes) {
    int plen = pkg_bytes < (int)sizeof(g_pkg) - 1 ? pkg_bytes : (int)sizeof(g_pkg) - 1;
    int dlen = data_bytes < (int)sizeof(g_data) - 1 ? data_bytes : (int)sizeof(g_data) - 1;
    for (int i = 0; i < plen; ++i) g_pkg[i] = (char)pkg[i];
    g_pkg[plen > 0 ? plen : 0] = '\0';
    g_pkg_len = plen > 0 ? plen : 0;
    for (int i = 0; i < dlen; ++i) g_data[i] = (char)data[i];
    g_data[dlen > 0 ? dlen : 0] = '\0';
    g_data_len = dlen > 0 ? dlen : 0;
    g_paths_seen = (g_pkg_len > 0 && g_data_len > 0) ? 1 : 0;
}

__declspec(dllexport) int __cdecl sr_init_v1(const unsigned char *json, int bytes) {
    (void)json; (void)bytes;
    g_init_saw_paths = g_paths_seen;
    if (g_init_saw_paths) write_marker("init_paths.txt", g_pkg, g_pkg_len);
    return 0;
}

__declspec(dllexport) int __cdecl sr_process_v1(float *stereo, int frames, long long stream) {
    if (stream == 10) {
        // Soft overrun (~3 ms > 1 ms soft deadline, < 15 ms hard deadline)
        busy_wait_ms(3.0);
        stereo[0] = 0.99f;
        return 0;
    }
    if (stream == 11) {
        // Hard overrun (>= 20 ms > 15 ms hard deadline)
        Sleep(20);
        stereo[0] = 0.99f;
        return 0;
    }
    for (int i = 0; i < frames * 2; ++i) stereo[i] *= 0.5f;
    return 0;
}

static int append_str(unsigned char *out, int pos, int cap, const char *s) {
    for (int i = 0; s[i] && pos < cap; ++i) out[pos++] = (unsigned char)s[i];
    return pos;
}

static int append_int(unsigned char *out, int pos, int cap, int v) {
    char tmp[16];
    int n = 0;
    if (v == 0) tmp[n++] = '0';
    else {
        while (v > 0 && n < 15) { tmp[n++] = (char)('0' + (v % 10)); v /= 10; }
    }
    while (n > 0 && pos < cap) out[pos++] = (unsigned char)tmp[--n];
    return pos;
}

__declspec(dllexport) int __cdecl sr_telemetry_v1(long long instance, unsigned char *utf8, int capacity) {
    (void)instance;
    g_telemetry_calls++;
    int pos = 0;
    pos = append_str(utf8, pos, capacity, "{\"paths\":");
    pos = append_int(utf8, pos, capacity, g_init_saw_paths);
    pos = append_str(utf8, pos, capacity, ",\"calls\":");
    pos = append_int(utf8, pos, capacity, g_telemetry_calls);
    pos = append_str(utf8, pos, capacity, "}");
    return pos < capacity ? pos : -1;
}

__declspec(dllexport) void __cdecl sr_shutdown_v1(void) {
    write_marker("shutdown_ok.txt", "clean", 5);
}
