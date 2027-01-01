#include "sonicroute.h"

SR_INIT { (void)json; (void)bytes; return 0; }
SR_PROCESS {
    (void)stream;
    for (int i = 0; i < frames * SR_CHANNELS; ++i) stereo[i] *= 0.75f;
    return 0;
}
