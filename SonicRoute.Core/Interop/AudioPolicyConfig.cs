using System;

namespace SonicRoute.Core.Interop
{
    /// <summary>Endpoint ID conversion. Native/Audio/Policy.cs owns the Windows policy interface.</summary>
    public static class AudioPolicyConfig
    {
        private const string MMDEVAPI_TOKEN = @"\\?\SWD#MMDEVAPI#";
        private const string DEVINTERFACE_AUDIO_RENDER = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
        private const string DEVINTERFACE_AUDIO_CAPTURE = "#{2eef81be-33fa-4800-9670-1cd474972c3f}";

        /// <summary>生成完整设备接口路径（把 IMMDevice.GetId() 的短 ID 包装为策略 API 需要的完整路径）。</summary>
        public static string GenerateDeviceId(string shortDeviceId, EDataFlow flow)
        {
            var suffix = flow == EDataFlow.eRender ? DEVINTERFACE_AUDIO_RENDER : DEVINTERFACE_AUDIO_CAPTURE;
            return $"{MMDEVAPI_TOKEN}{shortDeviceId}{suffix}";
        }

        /// <summary>确保设备 ID 为完整接口路径（已是完整路径则原样返回，否则包装）。</summary>
        public static string EnsureFullDeviceId(string deviceId, EDataFlow flow)
        {
            if (deviceId.StartsWith(MMDEVAPI_TOKEN, StringComparison.OrdinalIgnoreCase))
                return deviceId;
            return GenerateDeviceId(deviceId, flow);
        }

        /// <summary>从完整接口路径还原短 ID（去掉前缀与方向后缀），用于与设备列表比对。</summary>
        public static string UnpackDeviceId(string fullDeviceId)
        {
            var id = fullDeviceId;
            if (id.StartsWith(MMDEVAPI_TOKEN, StringComparison.OrdinalIgnoreCase))
                id = id.Substring(MMDEVAPI_TOKEN.Length);
            if (id.EndsWith(DEVINTERFACE_AUDIO_RENDER, StringComparison.OrdinalIgnoreCase))
                id = id.Substring(0, id.Length - DEVINTERFACE_AUDIO_RENDER.Length);
            if (id.EndsWith(DEVINTERFACE_AUDIO_CAPTURE, StringComparison.OrdinalIgnoreCase))
                id = id.Substring(0, id.Length - DEVINTERFACE_AUDIO_CAPTURE.Length);
            return id;
        }
    }
}
