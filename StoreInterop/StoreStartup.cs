using System.Runtime.Versioning;

namespace SonicRoute.StoreInterop;

[SupportedOSPlatform("windows10.0.15063")]
public static class StoreStartup
{
    public static async Task<StoreStartupTask> GetHandleAsync()
        => new StoreStartupTask(await Windows.ApplicationModel.StartupTask.GetAsync("SonicRouteStartup"));
    public static async Task<int> ReadStateAsync()
    {
        var task = await Windows.ApplicationModel.StartupTask.GetAsync("SonicRouteStartup");
        return (int)task.State;
    }
}

[SupportedOSPlatform("windows10.0.15063")]
public sealed class StoreStartupTask
{
    private readonly Windows.ApplicationModel.StartupTask _task;
    internal StoreStartupTask(Windows.ApplicationModel.StartupTask task) => _task=task;
    public int State => (int)_task.State;
    public async Task<int> RequestEnableAsync() => (int)await _task.RequestEnableAsync();
    public void Disable() => _task.Disable();
}
