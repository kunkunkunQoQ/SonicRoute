using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using SonicRoute.Core.Compat;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;

namespace SonicRoute.Core
{
    // Historical enumeration and cache behavior exercised only by the audio checks.
    internal static class LegacyAudioCatalog
    {
        private static readonly Guid IID_IAudioSessionManager2 =
            new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

        private static IMMDeviceEnumerator CreateEnumerator() =>
            (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();

        // ------------------------------------------------------------------
        // 设备枚举
        // ------------------------------------------------------------------

        /// <summary>枚举指定方向的激活设备（播放 eRender / 录音 eCapture）。
        /// 带极短 TTL 缓存：同一短时间内（如启动→打开面板、快捷键连续切换）避免重复 WASAPI 枚举。
        /// 返回防御性副本，调用方修改（如 IsDefault 显示标记）不影响缓存。
        /// 设备通知使缓存失效，3s TTL 作为未收到通知时的回退。</summary>
        public static List<AudioDeviceInfo> GetDevices(EDataFlow flow)
        {
            // 同方向冷缓存只枚举一次；播放与录音仍可并行。
            lock (flow == EDataFlow.eRender ? _renderEnumerationLock : _captureEnumerationLock)
            {
                lock (_deviceCacheLock)
                {
                    var cache = flow == EDataFlow.eRender ? _deviceCacheRender : _deviceCaptureRender;
                    var at = flow == EDataFlow.eRender ? _deviceCacheRenderAt : _deviceCacheCaptureAt;
                    int generation = flow == EDataFlow.eRender
                        ? Volatile.Read(ref _renderDeviceGeneration) : Volatile.Read(ref _captureDeviceGeneration);
                    int cachedGeneration = flow == EDataFlow.eRender ? _renderCacheGeneration : _captureCacheGeneration;
                    if (cache != null && cachedGeneration == generation && CompatEnv.TickCount64 - at < DeviceCacheTtlMs)
                        return CloneDevices(cache);
                }

                // 锁外枚举：不同方向可并行，不持有短时缓存锁。
                int enumerationGeneration = flow == EDataFlow.eRender
                    ? Volatile.Read(ref _renderDeviceGeneration) : Volatile.Read(ref _captureDeviceGeneration);
                var list = EnumerateDevices(flow);
                lock (_deviceCacheLock)
                {
                    if (flow == EDataFlow.eRender)
                    {
                        _deviceCacheRender = list;
                        _deviceCacheRenderAt = CompatEnv.TickCount64;
                        _renderCacheGeneration = enumerationGeneration;
                    }
                    else
                    {
                        _deviceCaptureRender = list;
                        _deviceCacheCaptureAt = CompatEnv.TickCount64;
                        _captureCacheGeneration = enumerationGeneration;
                    }
                    return CloneDevices(list);
                }
            }
        }

        private static List<AudioDeviceInfo> EnumerateDevices(EDataFlow flow)
        {
            var enumerator = CreateEnumerator();
            try
            {
                return GetDevicesCore(enumerator, flow);
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }

        private static List<AudioDeviceInfo> CloneDevices(List<AudioDeviceInfo> src)
        {
            var list = new List<AudioDeviceInfo>(src.Count);
            for (int i = 0; i < src.Count; i++)
            {
                var d = src[i];
                list.Add(new AudioDeviceInfo { Id = d.Id, DisplayName = d.DisplayName, Flow = d.Flow });
            }
            return list;
        }

#if NET9_0_OR_GREATER
        private static readonly System.Threading.Lock _deviceCacheLock = new();
        private static readonly System.Threading.Lock _renderEnumerationLock = new(), _captureEnumerationLock = new();
#else
        private static readonly object _deviceCacheLock = new();
        private static readonly object _renderEnumerationLock = new(), _captureEnumerationLock = new();
#endif
        private static List<AudioDeviceInfo>? _deviceCacheRender;
        private static List<AudioDeviceInfo>? _deviceCaptureRender;
        private static long _deviceCacheRenderAt;
        private static long _deviceCacheCaptureAt;
        private static int _renderDeviceGeneration, _captureDeviceGeneration;
        private static int _renderCacheGeneration, _captureCacheGeneration;

        public static void InvalidateDeviceCache(EDataFlow? flow = null)
        {
            // Notification callbacks never wait on a lock held during a COM enumeration.
            if (flow != EDataFlow.eCapture) Interlocked.Increment(ref _renderDeviceGeneration);
            if (flow != EDataFlow.eRender) Interlocked.Increment(ref _captureDeviceGeneration);
        }
        // CompatEnv.TickCount64 的单位是毫秒；设备列表保留 3 秒。
        private const long DeviceCacheTtlMs = 3000;

        private static List<AudioDeviceInfo> GetDevicesCore(IMMDeviceEnumerator enumerator, EDataFlow flow)
        {
            var result = new List<AudioDeviceInfo>();
            int hr = enumerator.EnumAudioEndpoints(flow, DeviceState.ACTIVE, out var collection);
            if (hr < 0)
                throw new InvalidOperationException($"IMMDeviceEnumerator.EnumAudioEndpoints ({flow}): HRESULT 0x{hr:X8} ({hr})");

            try
            {
                collection.GetCount(out uint count);
                for (uint i = 0; i < count; i++)
                {
                    collection.Item(i, out var device);
                    if (device == null) continue;
                    try
                    {
                        int hrId = device.GetId(out string id);
                        if (hrId < 0) continue;
                        string? name = ReadFriendlyName(device);
                        result.Add(new AudioDeviceInfo
                        {
                            Id = id,
                            DisplayName = name,
                            Flow = flow
                        });
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(device);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(collection);
            }
            return result;
        }

        private static string? ReadFriendlyName(IMMDevice device)
        {
            int hr = device.OpenPropertyStore(ComConstants.STGM_READ, out var store);
            if (hr < 0 || store == null) return null;
            try
            {
                var key = PropertyKeys.PKEY_Device_FriendlyName;
                int hr2 = store.GetValue(ref key, out PROPVARIANT pv);
                if (hr2 < 0) return null;
                try
                {
                    if (pv.vt == ComConstants.VT_LPWSTR && pv.pwszVal != IntPtr.Zero)
                        return Marshal.PtrToStringUni(pv.pwszVal);
                    return null;
                }
                finally
                {
                    NativeMethods.PropVariantClear(ref pv);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(store);
            }
        }

        /// <summary>枚举当前有音频会话的应用（所有播放/录音设备，按 PID 去重）。带 1 秒缓存，
        /// 避免语言切换 / 快速面板 / 托盘滚轮等场景并发重复枚举导致音频子系统卡顿。
        /// 需要强制刷新时传 refresh=true。</summary>
        public static List<AudioAppInfo> GetApps(bool refresh = false)
        {
            lock (_appsLock)
            {
                if (!refresh && _appsCache != null && _appsCacheGeneration == Volatile.Read(ref _appsGeneration)
                    && CompatEnv.TickCount64 - _appsCacheAt < 1000)
                    return _appsCache;
                int generation = Volatile.Read(ref _appsGeneration);
                bool includeIconPaths = Volatile.Read(ref _appIconMetadataEnabled) != 0;
                var apps = EnumerateApps(includeIconPaths);
                _appsCache = apps;
                _appsCacheIncludesIconPaths = includeIconPaths && Volatile.Read(ref _appIconMetadataEnabled) != 0;
                _appsCacheAt = CompatEnv.TickCount64;
                _appsCacheGeneration = generation;
                return apps;
            }
        }

        private static readonly object _appsLock = new();
        private static List<AudioAppInfo>? _appsCache;
        private static bool _appsCacheIncludesIconPaths;
        private static long _appsCacheAt;
        private static int _appsGeneration, _appsCacheGeneration;
        private static int _appIconMetadataEnabled;

        public static void InvalidateAppsCache() => Interlocked.Increment(ref _appsGeneration);

        /// <summary>由现有窗口生命周期控制；后台目标解析不需要图标元数据。
        /// 开启时复用已有图标快照，仅基础快照或进行中的旧读取需要失效；不等待枚举锁。</summary>
        public static void SetAppIconMetadataEnabled(bool enabled)
        {
            int value = enabled ? 1 : 0;
            if (Interlocked.Exchange(ref _appIconMetadataEnabled, value) == value || !enabled) return;
            // An in-flight basic read must not be shared by the newly opened UI. TryEnter avoids
            // blocking the dispatcher on WASAPI; the existing generation check rejects that read.
            if (!Monitor.TryEnter(_appsLock)) { InvalidateAppsCache(); return; }
            try { if (!_appsCacheIncludesIconPaths) InvalidateAppsCache(); }
            finally { Monitor.Exit(_appsLock); }
        }

        private static List<AudioAppInfo> EnumerateApps(bool includeIconPaths)
        {
            var apps = new AudioAppCatalog();
            var enumerator = CreateEnumerator();
            try
            {
                foreach (var flow in new[] { EDataFlow.eRender, EDataFlow.eCapture })
                {
                    int hr = enumerator.EnumAudioEndpoints(flow, DeviceState.ACTIVE, out var devices);
                    if (hr < 0)
                        throw new InvalidOperationException($"IMMDeviceEnumerator.EnumAudioEndpoints ({flow}): HRESULT 0x{hr:X8} ({hr})");
                    try
                    {
                        Marshal.ThrowExceptionForHR(devices.GetCount(out uint count));
                        for (uint i = 0; i < count; i++)
                        {
                            devices.Item(i, out var device);
                            if (device == null) continue;
                            try { CollectSessions(device, apps, includeIconPaths); }
                            finally { Marshal.ReleaseComObject(device); }
                        }
                    }
                    finally { Marshal.ReleaseComObject(devices); }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }

            return apps.Sorted();
        }

        private static void CollectSessions(IMMDevice device, AudioAppCatalog apps, bool includeIconPaths)
        {
            var iidSessionManager = IID_IAudioSessionManager2;
            int hrActivate = device.Activate(ref iidSessionManager, ComConstants.CLSCTX_ALL, IntPtr.Zero, out object mgrObj);
            if (hrActivate < 0 || mgrObj == null) return;
            var mgr = (IAudioSessionManager2)mgrObj;
            try
            {
                int hrEnum = mgr.GetSessionEnumerator(out var sessionEnum);
                if (hrEnum < 0 || sessionEnum == null) return;
                try
                {
                    sessionEnum.GetCount(out int count);
                    for (int i = 0; i < count; i++)
                    {
                        int hrSess = sessionEnum.GetSession(i, out var session);
                        if (hrSess < 0 || session == null) continue;
                        try
                        {
                            int hrPid = session.GetProcessId(out uint pid);
                            if (hrPid < 0 || pid == 0 || AudioService.IsInternalApplication(pid, null)) continue;

                            int hrState = session.GetState(out var state);
                            if (hrState >= 0 && state == AudioSessionState.Expired) continue;

                            string? displayName = null;
                            int hrName = session.GetDisplayName(out displayName);
                            if (hrName < 0) displayName = null;

                            var existing = apps.Add(pid, hrState >= 0 && state == AudioSessionState.Active, displayName);
                            if (existing == null) continue;
                            // Reuse the session already being read. Elevated/service processes
                            // may deny image-path queries even though their icon file is readable.
                            if (includeIconPaths && Volatile.Read(ref _appIconMetadataEnabled) != 0 && existing.IconPath == null
                                && session.GetIconPath(out var iconPath) >= 0
                                && !string.IsNullOrWhiteSpace(iconPath))
                                existing.IconPath = iconPath;

                        }
                        finally
                        {
                            Marshal.ReleaseComObject(session);
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(sessionEnum);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(mgr);
            }
        }

    }
}
