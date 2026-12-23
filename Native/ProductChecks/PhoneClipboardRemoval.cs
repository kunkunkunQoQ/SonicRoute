#:property PublishAot=false
#:property RuntimeFrameworkVersion=10.0.0
// Run with .NET 10: dotnet run --file PhoneClipboardRemoval.cs -- <managed Full SonicRoute.dll> <new fixture directory>
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

string assemblyPath = Path.GetFullPath(args[0]), directory = Path.GetFullPath(args[1]);
if (Directory.Exists(directory)) throw new IOException("Supply a new fixture directory.");
Directory.CreateDirectory(directory);
AssemblyLoadContext.Default.Resolving += (_, name) =>
{
    var path = Path.Combine(Path.GetDirectoryName(assemblyPath)!, name.Name + ".dll");
    return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
};
var product = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
var audio = Assembly.Load("SonicRoute.AndroidAudio");
var deviceType = audio.GetType("SonicRoute.AndroidAudio.AndroidDevice", true)!;
var clipboard = product.GetType("SonicRoute.Native.Product.PhoneClipboard", true)!;
var ownerType = product.GetType("SonicRoute.Native.Product.IMainThread", true)!;
var owner = DispatchProxy.Create(ownerType, typeof(ClipboardOwner));
const BindingFlags methods = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
string path = Path.Combine(directory, "phone-clipboard.json");
object Device(string id) => Activator.CreateInstance(deviceType, id, id, "offline", false, id, null)!;
var one = Device("phone-A");
var two = Device("phone-B");
var archived = Device("old-removal");
var settings = new { Version = 1, EnabledDevices = new[] { one, two }, ArchivedDevices = new[] { archived }, UnknownField = 42 };
File.WriteAllText(path, JsonSerializer.Serialize(settings));
bool removed = true;
Func<object, bool> isRemoved = d => removed && Equals(deviceType.GetProperty("Serial")!.GetValue(d), "phone-A");
var saved = Expression.Parameter(deviceType);
var findSaved = Expression.Lambda(typeof(Func<,>).MakeGenericType(deviceType, deviceType), saved, saved).Compile();
object CreateBridge() => clipboard.GetConstructors(methods).Single().Invoke([null, null, owner, path, isRemoved, null, findSaved]);
object? Call(object target, string method, params object?[] arguments) => clipboard.GetMethod(method, methods)!.Invoke(target, arguments);
bool Enabled(object target, object device) => (bool)Call(target, "IsEnabled", device)!;
static void Check(bool result, string message)
{
    if (!result) throw new InvalidDataException(message);
    Console.WriteLine("PASS " + message);
}
using (var bridge = (IDisposable)CreateBridge())
{
    Call(bridge, "Reconcile");
    Check(!Enabled(bridge, one) && Enabled(bridge, two) && !Enabled(bridge, archived), "removed and legacy archived devices have no clipboard consent");
    var aliases = Array.CreateInstance(deviceType, 1);
    aliases.SetValue(one, 0);
    await (Task)Call(bridge, "ForgetDevicesAsync", (object)aliases)!;
    removed = false;
    Call(bridge, "Reconcile");
    Check(!Enabled(bridge, one) && Enabled(bridge, two), "same-hardware re-add preserves the other phone only");
}
using (var restarted = (IDisposable)CreateBridge())
{
    Call(restarted, "Reconcile");
    Check(!Enabled(restarted, one) && Enabled(restarted, two) && !Enabled(restarted, archived), "restart retains only explicit active consent");
    var aliases = Array.CreateInstance(deviceType, 1);
    aliases.SetValue(two, 0);
    await (Task)Call(restarted, "ForgetDevicesAsync", (object)aliases)!;
}
using var file = JsonDocument.Parse(File.ReadAllText(path));
Check(file.RootElement.GetProperty("EnabledDevices").GetArrayLength() == 0 && !file.RootElement.TryGetProperty("ArchivedDevices", out _)
    && file.RootElement.GetProperty("UnknownField").GetInt32() == 42, "durable removal clears enabled and archived records while retaining extension data");

// Exercise the real removal callback with two blocked receive operations and a window-owner dispatcher.
// No preview constructor, phone services or OS window are needed for this callback.
var previewType = product.GetType("SonicRoute.Native.Product.PhonePreview", true)!;
var preview = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(previewType);
var transfersType = audio.GetType("SonicRoute.AndroidAudio.AndroidFileTransfers", true)!;
var transfers = Activator.CreateInstance(transfersType, true)!;
previewType.GetField("owner", methods)!.SetValue(preview, owner);
previewType.GetField("transfers", methods)!.SetValue(preview, transfers);
System.Collections.IDictionary Map(string field)
{
    var info = previewType.GetField(field, methods)!;
    var map = (System.Collections.IDictionary)Activator.CreateInstance(info.FieldType)!;
    info.SetValue(preview, map);
    return map;
}
var active = Map("activeTransferDevices");
var queued = Map("pendingTransfers");
var filePort = audio.GetType("SonicRoute.AndroidAudio.IPhoneFileOperations", true)!;
(BlockedReceive Port, Task Transfer) Start(string id, object device)
{
    var port = (BlockedReceive)DispatchProxy.Create(filePort, typeof(BlockedReceive));
    object?[] arguments = [id, port, new[] { "example.txt" }, directory, "/sdcard/Download",
        (Func<bool>)(() => true), CancellationToken.None, null];
    var start = transfersType.GetMethods(methods).Single(m => m.Name == "TryStart" && m.GetParameters().Length == arguments.Length);
    if (!(bool)start.Invoke(transfers, arguments)!) throw new Exception("Transfer rejected");
    var pending = (Task)arguments[^1]!;
    active.Add(id, Activator.CreateInstance(active.GetType().GetGenericArguments()[1], device, pending));
    queued.Add(id, Activator.CreateInstance(queued.GetType().GetGenericArguments()[1]));
    return (port, pending);
}
var first = Start("phone-A", one);
var second = Start("phone-B", two);
await Task.WhenAll(first.Port.Started.Task, second.Port.Started.Task).WaitAsync(TimeSpan.FromSeconds(5));
var cleanup = (Task)previewType.GetMethod("ForgetDeviceToolsAsync", methods)!.Invoke(preview, ["phone-A", Array.CreateInstance(deviceType, 0)])!;
await first.Port.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
Check(!cleanup.IsCompleted && !queued.Contains("phone-A") && queued.Contains("phone-B") && !second.Port.Cancelled.Task.IsCompleted,
    "removal clears and cancels only the selected phone's work and waits for the running transfer");
first.Port.Release.SetResult();
await cleanup.WaitAsync(TimeSpan.FromSeconds(5));
Check(first.Transfer.IsCompleted && !second.Transfer.IsCompleted, "removal returns after the selected transfer retires while the other phone keeps working");
second.Port.Release.SetResult();
await second.Transfer;

public class ClipboardOwner : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name is "TryPost" or "PostContinuation") { ((Action)args![0]!)(); return true; }
        throw new InvalidOperationException("Unexpected clipboard listener activity.");
    }
}

public class BlockedReceive : DispatchProxy
{
    public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method?.Name == "ReceiveAsync" ? Receive((CancellationToken)args![^1]!) : throw new NotSupportedException();
    private async Task<string> Receive(CancellationToken token)
    {
        using var pending = token.Register(() => Cancelled.TrySetResult());
        Started.TrySetResult();
        await Release.Task;
        token.ThrowIfCancellationRequested();
        return "example.txt";
    }
}
