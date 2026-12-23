__declspec(dllimport) void __stdcall Sleep(unsigned long ms);
__declspec(dllimport) int __stdcall SetEvent(void *event);
__declspec(dllexport) int __cdecl sr_init_v1(const unsigned char *json, int size) { return 144; }
__declspec(dllexport) int __cdecl sr_process_v1(float *data, int frames, long long stream) {
    if (stream == 0) { *((unsigned int *)data) = 0x7fc00000; return 0; }
    data[0] = 99;
    if (stream == 1) Sleep(20);
    if (stream > 2) { SetEvent((void *)stream); Sleep(1800); }
    return stream == 2 ? -1 : 0;
}
