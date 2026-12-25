__declspec(dllimport) void __stdcall Sleep(unsigned long ms);
__declspec(dllimport) int __stdcall SetEvent(void *event);
__declspec(dllexport) int __cdecl sr_init_v1(const unsigned char *json, int size) { return 144; }
__declspec(dllexport) int __cdecl sr_process_v1(float *data, int frames, long long stream) {
    unsigned long long low = (unsigned long long)stream & 0xFFFFFFFFULL;
    if (low == 0) { *((unsigned int *)data) = 0x7fc00000; return 0; }
    data[0] = 99;
    if (low == 1) Sleep(20);
    if (low > 2) { SetEvent((void *)low); Sleep(1800); }
    return low == 2 ? -1 : 0;
}
