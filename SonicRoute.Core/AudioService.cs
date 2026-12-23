using System;
using System.Linq;
using SonicRoute.Core.Compat;

namespace SonicRoute.Core
{
    /// <summary>Device sentinels and host identity shared by settings and Native audio routing.</summary>
    public static class AudioService
    {
        /// <summary>虚拟"系统默认"设备 ID：代表"跟随系统默认设备"（清除该应用的按应用持久化路由）。
        /// 用于保留设备筛选 / 快速切换面板 / 概览 / 全局切换的可选目标。</summary>
        public const string SystemDefaultDeviceId = "@@SYSTEM_DEFAULT@@";
        public const string SystemDefaultInputDeviceId = "@@SYSTEM_DEFAULT_IN@@"; // 输入"系统默认"虚拟项（与输出分开，便于独立显示/命名）
        public static bool IsSystemDefault(string? id) =>
            string.Equals(id, SystemDefaultDeviceId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(id, SystemDefaultInputDeviceId, StringComparison.OrdinalIgnoreCase);

        /// <summary>本程序的音频宿主会话不作为可操作应用显示；也排除同时运行的其它实例。</summary>
        public static bool IsInternalApplication(uint processId, string? processName) =>
            (processId != 0 && processId == (uint)AppInfo.CurrentProcessId)
            || string.Equals(processName, "SonicRoute", StringComparison.OrdinalIgnoreCase)
            || string.Equals(processName, "SonicRoute.exe", StringComparison.OrdinalIgnoreCase)
            || IsPortableProductName(processName);

        // Accept shipped Full/Lite executables, not arbitrary "SonicRoute-*" apps.
        private static bool IsPortableProductName(string? name)
        {
            const string prefix = "SonicRoute-v";
            if (name == null || !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
            int suffix = name.IndexOf('-', prefix.Length);
            if (suffix <= prefix.Length) return false;
            var architecture = name.Substring(suffix + 1);
            if (architecture.StartsWith("Lite-", StringComparison.OrdinalIgnoreCase)) architecture = architecture.Substring(5);
            if (!string.Equals(architecture, "x64", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(architecture, "arm64", StringComparison.OrdinalIgnoreCase)) return false;
            var version = name.Substring(prefix.Length, suffix - prefix.Length);
            return version.All(c => c == '.' || c is >= '0' and <= '9') && Version.TryParse(version, out _);
        }
    }
}
