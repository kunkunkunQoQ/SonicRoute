using System;

namespace SonicRoute.Core.Interop
{
    // ---- WASAPI 基础枚举 ----

    public enum EDataFlow
    {
        eRender = 0,   // 播放（输出）
        eCapture = 1,  // 录音（输入）
        eAll = 2
    }

    [Flags]
    public enum ERole
    {
        eConsole = 0,
        eMultimedia = 1,
        eCommunications = 2
    }
}
