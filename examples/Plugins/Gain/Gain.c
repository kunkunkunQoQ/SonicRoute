// cl /LD /O2 Gain.c
__declspec(dllexport) int __cdecl sr_init_v1(const unsigned char *json, int bytes) {
    (void)json; (void)bytes;
    return 0; // intrinsic delay in 48 kHz frames
}
__declspec(dllexport) int __cdecl sr_process_v1(float *stereo, int frames, long long stream) {
    (void)stream;
    for (int i = 0; i < 2 * frames; ++i) stereo[i] *= 0.5f;
    return 0;
}
