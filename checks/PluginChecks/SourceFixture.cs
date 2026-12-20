using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using SonicRoute.Native.Product;

internal static class SourceFixture
{
    internal static async Task RunAsync(NamedPipeClientStream pipe)
    {
        using var input = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        using var output = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        void Send(PluginFrame frame) => output.WriteLine(JsonSerializer.Serialize(frame, PluginJson.Default.PluginFrame));
        var hover = new List<string>();
        while (await input.ReadLineAsync() is { } json)
        {
            var msg = JsonSerializer.Deserialize(json, PluginJson.Default.PluginFrame)!;
            switch (msg.Type)
            {
                case "configure":
                    Send(new("register", Nodes: ["in"]));
                    Send(new("heartbeat"));
                    for (int i = 0; i < 160; i++)
                        Send(new("peer.send", Node: "burst", Value: "offline"));
                    Send(new("log", Text: new string('L', 40000)));
                    Send(new("host.describe", Id: "query"));
                    break;
                case "host.capabilities" when msg.Ok && msg.Id == "query" && msg.Capabilities is
                    { MultiPage: true, Slots: ["main.sidebar"], Events.Length: 0 } caps && caps.Permissions.Contains("control") &&
                    caps.Permissions.Contains("control.read") && caps.Permissions.Contains("control.write"):
                    Send(new("control", Id: "allowed", Verb: "devices", Args: ["render"]));
                    break;
                case "ui.event" when msg.Id == "hover" && msg.Verb is "enter" or "leave":
                    hover.Add($"{msg.Verb}/{msg.Node}/{string.Join(',', msg.Args!)}");
                    break;
                case "ui.suspend" when msg.Id == "hover":
                    Send(new("log", Text: "hover " + string.Join('|', hover)));
                    break;
                case "open":
                    using (var memory = MemoryMappedFile.OpenExisting(msg.Map!))
                    using (var view = memory.CreateViewAccessor())
                    using (var signal = EventWaitHandle.OpenExisting(msg.Signal!))
                    {
                        view.Write(192, 0.25f);
                        view.Write(196, -0.25f);
                        Thread.MemoryBarrier();
                        view.Write(64, 1L);
                        signal.Set();
                    }
                    break;
                case "reply" when msg.Id == "allowed" && msg.Text == "ok":
                    Send(new("control", Id: "json", Verb: "default", Args: [], Format: "json"));
                    break;
                case "reply" when msg.Id == "json" && msg.Ok:
                    Send(new("log", Text: msg.Payload?.GetString()));
                    break;
                case "shutdown": return;
            }
        }
    }
}
