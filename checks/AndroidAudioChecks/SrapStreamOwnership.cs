using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SonicRoute.AndroidAudio;

internal static partial class Program
{
    private static async Task SrapScreenOwnershipAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        using var identity = new SrapIdentity(directory);
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert = SrapFixtureCertificate(signer);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        string parent = Guid.NewGuid().ToString("N"), pin = Convert.ToHexString(SHA256.HashData(signer.ExportSubjectPublicKeyInfo()));
        var accept = AcceptSrapFixtureAsync(listener, cert, identity.Fingerprint, parent, [
            new JsonObject { ["id"] = "display.mirror", ["state"] = "available", ["scope"] = "one_projection",
                ["limits"] = new JsonObject { ["codec"] = "h264", ["grant"] = "9", ["maxUnit"] = "1048576" } },
            new JsonObject { ["id"] = "volume.device", ["state"] = "available" }], ct);
        using var session = await new SrapClient(identity).ConnectAsync((IPEndPoint)listener.LocalEndpoint, pin, ct);
        using var remote = await accept;
        async Task<JsonElement> Read(string op)
        {
            var message = await SrapClient.ReadAsync(remote, ct);
            if (SrapClient.Text(message, "type") != "request" || SrapClient.Text(SrapClient.Body(message), "op") != op)
                throw new InvalidDataException("Expected " + op + ", got " + (SrapClient.Text(SrapClient.Body(message), "op") ?? SrapClient.Text(message, "type")));
            return message;
        }
        Task Reply(JsonElement message, JsonObject result) => SrapClient.WriteAsync(remote, "response",
            new() { ["status"] = "done", ["result"] = result }, ct, SrapClient.Text(message, "id"), parent);
        async Task AssertControlConnection()
        {
            var query = session.ReadVolumeAsync(ct);
            await Reply(await Read("volume.get"), new() { ["percent"] = 27 });
            Check((await query).GetProperty("percent").GetInt32() == 27 && !session.Token.IsCancellationRequested,
                "independent operations still work on the same authenticated connection");
        }
            var delivered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var existing = session.ExpectData(2, p => delivered.TrySetResult(p.Length));
            var view = session.ViewScreenAsync("Unopened fixture window", ct);
            var start = await Read("display.start");
            var activating = session.ActivateOpenScreenAsync(ct);
            Check(activating is { IsCompleted: false } && session.ScreenPresentation.Frames == 0,
                "reopening waits for the existing viewer without advertising frames or issuing another display.start");
            await Reply(start, new() { ["streamId"] = 2, ["width"] = 16, ["height"] = 16, ["codec"] = "h264" });
            bool busy = false;
            try { await view; } catch (SrapException e) when (e.Code == "busy") { busy = true; }
            try { await activating!; } catch (SrapException e) when (e.Code == "busy") { }
            await session.CloseScreenAsync(ct);
            Check(session.ActivateOpenScreenAsync(ct) == null, "a retired App viewer cannot be activated");
            Check(busy, "a colliding screen ID cannot take an already registered stream");
            await remote.WriteAsync(SrapProtocol.Encode(new(SrapFrameType.Data, 2, [7])), ct);
            await AssertControlConnection();
            Check(await delivered.Task.WaitAsync(ct) == 1, "the pre-existing stream still receives its own data");
            var bad = session.ViewScreenAsync("Unopened fixture window", ct);
            var second = await Read("display.start");
            await Reply(second, new() { ["streamId"] = 4, ["width"] = 1, ["height"] = 16, ["codec"] = "h264" });
            try { await bad; } catch (SrapException e) when (e.Code == "invalid_argument") { }
            var stop = await Read("stream.stop");
            var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Changed() => updated.TrySetResult();
            session.CapabilitiesChanged += Changed;
            await SrapClient.WriteAsync(remote, "capabilities", new() { ["capabilityRevision"] = 2, ["entries"] = new JsonArray(
                new JsonObject { ["id"] = "display.mirror", ["state"] = "available", ["scope"] = "one_projection",
                    ["limits"] = new JsonObject { ["grant"] = "10", ["codec"] = "h264" } },
                new JsonObject { ["id"] = "volume.device", ["state"] = "available" }) }, ct, session: parent);
            await updated.Task.WaitAsync(ct);
            session.CapabilitiesChanged -= Changed;
            Check(session.ActivateOpenScreenAsync(ct) == null, "a new projection grant cannot activate a viewer owned by the previous grant");
            var replacement = session.ViewScreenAsync("Replacement grant", ct);
            var closing = session.CloseScreenAsync(ct);
            await Reply(stop, new() { ["streamId"] = 6, ["stopped"] = true });
            bool refused = false;
            try { await closing; } catch (SrapException e) when (e.Code == "io_failure") { refused = true; }
            bool replacementRefused = false;
            try { await replacement; } catch (SrapException e) when (e.Code == "io_failure") { replacementRefused = true; }
            Check(replacementRefused, "a new grant waits for the retiring viewer and does not restart after an uncertain stop");
            var fallback = await SrapClient.ReadAsync(remote, ct);
            Check(refused && SrapClient.Text(fallback, "type") == "cancel" && SrapClient.Body(fallback).GetProperty("streamId").GetUInt32() == 4,
                "a different stream's stop receipt fails the close and cancels only the viewer's own ID");
            await AssertControlConnection();
            await SrapClient.WriteAsync(remote, "capabilities", new() { ["capabilityRevision"] = 3, ["entries"] = new JsonArray(
                new JsonObject { ["id"] = "display.mirror", ["state"] = "available", ["scope"] = "one_projection",
                    ["limits"] = new JsonObject { ["grant"] = "11", ["codec"] = "h264", ["recover"] = "1",
                        ["flow"] = "credit_v1", ["flows"] = "media_v2,credit_v1", ["maxSide"] = "1024", ["fpsMax"] = "30" } },
                new JsonObject { ["id"] = "display.input", ["state"] = "available", ["scope"] = "mirror_display",
                    ["limits"] = new JsonObject { ["grant"] = "11", ["proto"] = "input_v1", ["engine"] = "a11y" } },
                new JsonObject { ["id"] = "volume.device", ["state"] = "available" }) }, ct, session: parent);
            await AssertControlConnection();
            var interrupted = session.ViewScreenAsync("Media fallback fixture", ct, streaming:
                AndroidStreamSettings.AppDefault with { VideoBitRate = 16_000_000, MaxFps = 120 });
            var opening = await Read("display.start");
            Check(SrapClient.Body(opening).GetProperty("params").GetProperty("recover").GetBoolean(),
                "recoverable media is explicitly negotiated");
            var options = SrapClient.Body(opening).GetProperty("params");
            Check(options.GetProperty("bitRate").GetInt32() == 16_000_000 && options.GetProperty("maxFps").GetInt32() == 30,
                "the App mirror keeps the selected bitrate when the phone limits framerate");
            Check(options.GetProperty("maxSide").GetInt32() == 1024,
                "display.start never raises a small advertised display limit to 1280");
            await Reply(opening, new() { ["streamId"] = 6, ["flow"] = "media_v2", ["mediaToken"] = "fixture",
                ["width"] = 1, ["height"] = 16, ["codec"] = "h264" });
            // Close only the second socket. Reject invalid video dimensions after recovery
            // so this transport test never opens a real window.
            using (var failedAttach = await listener.AcceptTcpClientAsync(ct)) { }
            var recovery = await Read("display.recover");
            Check(SrapClient.Body(recovery).GetProperty("params").GetProperty("streamId").GetInt32() == 6,
                "failed media attach recovers on the same display stream without a second start");
            await Reply(recovery, new() { ["streamId"] = 6, ["flow"] = "credit_v1" });
            try { await interrupted; } catch (SrapException error) when (error.Code == "invalid_argument") { }
            var release = await Read("stream.stop");
            await Reply(release, new() { ["streamId"] = 6, ["stopped"] = true });
            await session.CloseScreenAsync(ct);
            await AssertControlConnection();
            uint inputId = session.AllocateStreamId();
            var input = session.OpenRemoteInputAsync(6, inputId, ct);
            var openInput = await Read("display.input.open");
            Check(SrapClient.Body(openInput).GetProperty("params").GetProperty("inputStreamId").GetUInt32() == inputId,
                "input stream ID is reserved before the open request");
            await Reply(openInput, new() { ["inputStreamId"] = inputId + 2, ["engine"] = "a11y" });
            bool rejectedInput = false;
            try { await input; } catch (SrapException error) when (error.Code == "invalid_argument") { rejectedInput = true; }
            Check(rejectedInput, "a stale input receipt does not activate another input stream");
            await AssertControlConnection();
        Console.WriteLine($"PASS {_checks} SRAP screen ownership checks");
    }
}
