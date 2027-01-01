using SonicRoute.PluginSdk;
using System.Text.Json.Nodes;

var client = new PluginClient();
var readers = new Dictionary<string, AudioReader>();
try
{
    await client.RunAsync(["ping", "sink"], async (frame, stop) =>
    {
        string? stream = (string?)frame["stream"];
        switch ((string?)frame["type"])
        {
            case "open" when stream != null:
                readers.Add(stream, new AudioReader(frame));
                break;
            case "close" when stream != null:
                if (readers.Remove(stream, out var previous)) previous.Dispose();
                break;
            case "action":
                var status = await client.RequestAsync(new JsonObject { ["type"]="host.describe" }, stop);
                int frames = 0;
                var buffer = new float[960];
                foreach (var reader in readers.Values) frames += reader.Read(buffer);
                await client.SendAsync(new JsonObject { ["type"]="result", ["id"]=(string?)frame["id"],
                    ["ok"]=status["capabilities"] != null, ["text"]=frames.ToString() }, stop);
                break;
        }
    });
}
finally { foreach (var reader in readers.Values) reader.Dispose(); }
