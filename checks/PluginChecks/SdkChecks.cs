using SonicRoute.Native.Product;

internal static class SdkChecks
{
    internal static async Task Run(string sdk, string root)
    {
        void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("FAIL " + name);
            Console.WriteLine("PASS " + name);
        }
        Environment.SetEnvironmentVariable("SONICROUTE_DATA_DIRECTORY", Path.Combine(root, "profile"));
        Environment.SetEnvironmentVariable("SONICROUTE_INSTANCE_ID", "PluginSdkChecks");
        var ui = PluginFiles.Read(Path.Combine(sdk, "quick-tools"));
        Check(ui.Ui!.Views!.Length == 2, "quick panel and custom settings manifest");
        foreach (string mode in new[] { "c", "cpp" })
        {
            using var effect = new PluginDsp(Path.Combine(root, mode + ".dll"), new());
            float[] block = [.5f, -.5f];
            effect.Apply(block, 1);
            Check(block.SequenceEqual([.375f, -.375f]), mode + " native DSP");
        }
        foreach (string mode in new[] { "node", "python", "powershell", "dotnet" })
        {
            string path = mode == "dotnet" ? Path.Combine(root, "probe") : Path.Combine(sdk, mode);
            var manifest = PluginFiles.Read(path);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var token = deadline.Token;
            using var wire = new PluginWire(PluginLaunch.For(Path.Combine(path, manifest.Entry)), Console.WriteLine);
            await wire.AuthenticateAsync(token);
            await wire.WriteAsync(new("configure", Edition:"Full", Version:"2.21", Data:root), token);
            var register = await wire.ReadAsync(token);
            Check(register.Type == "register" && register.Nodes!.SequenceEqual(manifest.Nodes.Select(n => n.Id)), mode + " authenticated");
            await wire.WriteAsync(new("host.capabilities", Ok:true, Capabilities:PluginCapabilities.For(manifest)), token);
            using var ring = new PluginRing();
            if (mode == "dotnet")
            {
                ring.Write([.3f, -.3f, .2f, -.2f]);
                await wire.WriteAsync(new("open", Stream:"demo", Node:"sink", Map:ring.Name, Signal:ring.Signal), token);
            }
            await wire.WriteAsync(new("action", Id:"test", Node:"ping"), token);
            while (true)
            {
                var reply = await wire.ReadAsync(token);
                if (reply.Type == "heartbeat") { await wire.WriteAsync(new("pong"), token); continue; }
                if (reply.Type == "host.describe")
                {
                    await wire.WriteAsync(new("host.capabilities", Id:reply.Id, Ok:true, Capabilities:PluginCapabilities.For(manifest)), token);
                    continue;
                }
                Check(reply.Type == "result" && reply.Ok && reply.Id == "test" &&
                    reply.Text == (mode == "dotnet" ? "2" : mode), mode + " action reply");
                break;
            }
            await wire.WriteAsync(new("shutdown"), token);
            Check(wire.Job.Wait(3000), mode + " clean exit");
        }
    }
}
