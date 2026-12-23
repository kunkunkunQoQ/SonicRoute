using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

/// <summary>
/// Fast native CLI client for `sr` and `--control` invocations.
/// Sends commands to an existing host without creating UI or audio services.
/// Program dispatches `--sr` before COM initialization and `--control` after it.
/// </summary>
internal static class NativeCliClient
{
    private static readonly HashSet<string> PublicSafeVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "status",
        "devices",
        "apps",
        "current",
        "default",
        "default-set",
        "volume",
        "mute",
        "route",
        "outputs-get",
        "outputs-set",
        "cycle-output",
        "run-rule"
    };

    internal static bool IsPublicSafeVerb(string? verb) =>
        !string.IsNullOrEmpty(verb) && PublicSafeVerbs.Contains(verb);

    internal static int RunShortCommand(string[] rawArgs) => RunShortCommand(rawArgs, overrideEditions: null, writeOutput: null);

    internal static int RunShortCommand(string[] rawArgs, string[]? overrideEditions, Action<string>? writeOutput = null)
    {
        Action<string> emit = writeOutput ?? CommandOutput.Write;
        bool asJson = false;
        string? editionFlag = null;
        var positional = new List<string>(rawArgs.Length);

        foreach (string arg in rawArgs)
        {
            if (arg.Equals("--json", StringComparison.OrdinalIgnoreCase))
            {
                asJson = true;
            }
            else if (arg.Equals("--full", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("--lite", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("--legacy", StringComparison.OrdinalIgnoreCase))
            {
                editionFlag = arg.ToLowerInvariant();
            }
            else if (positional.Count == 0 && (arg.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("-h", StringComparison.OrdinalIgnoreCase)))
            {
                WriteHelp(emit);
                return 0;
            }
            else
            {
                positional.Add(arg);
            }
        }

        if (positional.Count == 0)
        {
            WriteClientError(emit, asJson, "", "invalid_arguments", 2);
            return 2;
        }

        string[] editions = overrideEditions ?? ResolveCandidateEditions(editionFlag);

        // Known safe verb -> direct native control pipe.
        if (IsPublicSafeVerb(positional[0]))
        {
            var (verb, verbArgs) = NormalizeControlCommand(positional);
            if (verb == null)
            {
                WriteClientError(emit, asJson, positional[0], "invalid_arguments", 2);
                return 2;
            }

            string payload = JsonSerializer.Serialize(new ControlRequest(verb, verbArgs), HostJson.Default.ControlRequest);
            if (!TrySendToEditions("SonicRoute.NativeControl.", editions, payload, out string? response))
            {
                WriteClientError(emit, asJson, verb, "server_unavailable", 6);
                return 6;
            }

            if (verb.Equals("run-rule", StringComparison.OrdinalIgnoreCase))
            {
                emit(response!);
                return RuleCommandLine.ReadResult(response!)?.ExitCode ?? 6;
            }

            bool isError = response!.StartsWith("error:", StringComparison.Ordinal);
            emit(asJson ? FormatJsonReply(verb, response) : FormatHumanReply(verb, response));
            return isError ? 1 : 0;
        }

        // Legacy rule invocation: `sr "Rule Name or ID"` -> RuleCommand pipe.
        if (positional.Count == 1 && !string.IsNullOrWhiteSpace(positional[0]))
        {
            string selector = positional[0].Trim();
            if (Encoding.UTF8.GetByteCount(selector) > RuleCommandFrame.MaxFrameBytes)
            {
                WriteRuleError(emit, 2, "invalid_arguments");
                return 2;
            }
            if (!TrySendToEditions("SonicRoute.RuleCommand.", editions, selector, out string? reply))
            {
                WriteRuleError(emit, 6, "server_unavailable");
                return 6;
            }
            emit(reply!);
            return RuleCommandLine.ReadResult(reply!)?.ExitCode ?? 6;
        }

        WriteClientError(emit, asJson, positional[0], "invalid_arguments", 2);
        return 2;
    }

    internal static int RunControlCommand(CandidateEnvironment env, string[] rawArgs)
    {
        bool asJson = false;
        var filtered = new List<string>(rawArgs.Length);
        foreach (string arg in rawArgs)
        {
            if (arg.Equals("--json", StringComparison.OrdinalIgnoreCase)) asJson = true;
            else filtered.Add(arg);
        }

        if (filtered.Count == 0)
        {
            WriteClientError(asJson, "", "invalid_arguments", 2);
            return 2;
        }

        string verb = filtered[0];
        string[] parameters = filtered.Count > 1 ? filtered.GetRange(1, filtered.Count - 1).ToArray() : [];

        if (!env.IsIsolated && !IsPublicSafeVerb(verb))
        {
            if (asJson) WriteClientError(true, verb, "isolated_only", 2);
            else CommandOutput.Write("error: isolated_only");
            return 2;
        }

        var (normVerb, normArgs) = IsPublicSafeVerb(verb)
            ? NormalizeControlCommand(filtered)
            : (verb, parameters);
        if (normVerb == null)
        {
            WriteClientError(asJson, verb, "invalid_arguments", 2);
            return 2;
        }

        string request = JsonSerializer.Serialize(new ControlRequest(normVerb, normArgs), HostJson.Default.ControlRequest);
        string? response;
        try
        {
            if (!WaitNamedPipe(@"\\.\pipe\" + env.ControlPipeName, 50))
            {
                if (asJson) WriteClientError(true, normVerb, "host_unavailable", 6);
                else CommandOutput.Write("host_unavailable");
                return 6;
            }
            response = SendPipeFrameAsync(env.ControlPipeName, request, connectTimeoutMs: 2000).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        {
            if (asJson) WriteClientError(true, normVerb, "host_unavailable", 6);
            else CommandOutput.Write("host_unavailable");
            return 6;
        }

        if (normVerb.Equals("run-rule", StringComparison.OrdinalIgnoreCase))
        {
            CommandOutput.Write(response);
            return RuleCommandLine.ReadResult(response)?.ExitCode ?? 6;
        }

        bool isError = response.StartsWith("error:", StringComparison.Ordinal);
        CommandOutput.Write(asJson ? FormatJsonReply(normVerb, response) : response);
        return isError ? 1 : 0;
    }

    private static (string? Verb, string[] Args) NormalizeControlCommand(List<string> tokens)
    {
        string verb = tokens[0].ToLowerInvariant();
        string[] rest = tokens.Count > 1 ? tokens.GetRange(1, tokens.Count - 1).ToArray() : [];

        switch (verb)
        {
            case "devices":
                if (rest.Length == 0) return ("devices", ["render"]);
                return ("devices", rest);

            case "default":
                if (rest.Length == 0) return ("default", ["render", "multimedia"]);
                if (rest.Length == 1 && IsFlow(rest[0])) return ("default", [rest[0].ToLowerInvariant(), "multimedia"]);
                if (rest.Length == 3 && rest[0].Equals("set", StringComparison.OrdinalIgnoreCase))
                    return ("default-set", [rest[1].ToLowerInvariant(), rest[2]]);
                if (rest.Length == 2 && rest[0].Equals("set", StringComparison.OrdinalIgnoreCase))
                    return ("default-set", ["render", rest[1]]);
                return ("default", rest);

            case "default-set":
                if (rest.Length == 1) return ("default-set", ["render", rest[0]]);
                return ("default-set", rest);

            case "mute":
                if (rest.Length == 0) return ("mute", ["render", "default", "toggle"]);
                if (rest.Length == 1)
                {
                    return IsFlow(rest[0])
                        ? ("mute", [rest[0].ToLowerInvariant(), "default", "toggle"])
                        : ("mute", ["render", rest[0], "toggle"]);
                }
                if (rest.Length == 2)
                {
                    return IsFlow(rest[0])
                        ? ("mute", [rest[0].ToLowerInvariant(), rest[1], "toggle"])
                        : ("mute", ["render", rest[0], rest[1]]);
                }
                return ("mute", rest);

            case "volume":
                if (rest.Length == 0) return ("volume", ["render", "default"]);
                if (rest.Length == 1)
                {
                    return IsFlow(rest[0])
                        ? ("volume", [rest[0].ToLowerInvariant(), "default"])
                        : ("volume", ["render", rest[0]]);
                }
                if (rest.Length == 2 && !IsFlow(rest[0]) && int.TryParse(rest[1], NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    return ("volume", ["render", rest[0], "level", rest[1]]);
                if (rest.Length == 3 && IsFlow(rest[0]) && int.TryParse(rest[2], NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    return ("volume", [rest[0].ToLowerInvariant(), rest[1], "level", rest[2]]);
                return ("volume", rest);

            case "run-rule":
                if (rest.Length != 1 || string.IsNullOrWhiteSpace(rest[0])) return (null, []);
                return ("run-rule", [rest[0].Trim()]);

            default:
                return (verb, rest);
        }

        static bool IsFlow(string value) =>
            value.Equals("render", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("capture", StringComparison.OrdinalIgnoreCase);
    }

    private static string[] ResolveCandidateEditions(string? editionFlag)
    {
        // Support isolated candidate instances directly when test env vars are set.
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SONICROUTE_INSTANCE_ID")) ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SONICROUTE_CANDIDATE_ROOT")) ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SONICROUTE_CANDIDATE_ID")))
        {
            var env = CandidateEnvironment.Open();
            // Extract exact edition token from ControlPipeName ("SonicRoute.NativeControl.<edition>.<sid>...").
            const string prefix = "SonicRoute.NativeControl.";
            string tail = env.ControlPipeName[prefix.Length..];
            int dot = tail.IndexOf('.');
            if (dot > 0) return [tail[..dot]];
        }

        return editionFlag switch
        {
            "--full" => ["Full", "Store"],
            "--lite" => ["Lite", "StoreLite"],
            "--legacy" => ["Legacy"],
            _ => ["Full", "Lite", "Legacy", "Store", "StoreLite"]
        };
    }

    private static bool TrySendToEditions(string pipePrefix, string[] editions, string payload, out string? response)
    {
        response = null;
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User!.Value;
        int sessionId = Environment.ProcessId > 0 ? System.Diagnostics.Process.GetCurrentProcess().SessionId : 0;

        foreach (string edition in editions)
        {
            string pipeName = $"{pipePrefix}{edition}.{sessionId}.{sid}";
            if (!WaitNamedPipe(@"\\.\pipe\" + pipeName, 1)) continue;
            try
            {
                response = SendPipeFrameAsync(pipeName, payload, connectTimeoutMs: 500).GetAwaiter().GetResult();
                return true;
            }
            catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
            {
                // Try next edition pipe.
            }
        }
        return false;
    }

    [DllImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WaitNamedPipe(string pipeName, uint timeoutMs);

    private static async Task<string> SendPipeFrameAsync(string pipeName, string payload, int connectTimeoutMs)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(connectTimeoutMs).ConfigureAwait(false);
        using (var writing = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await RuleCommandFrame.WriteFrameAsync(pipe, payload, writing.Token).ConfigureAwait(false);
        return await RuleCommandFrame.ReadFrameAsync(pipe, CancellationToken.None).ConfigureAwait(false);
    }

    internal static string FormatJsonReply(string verb, string rawResponse)
    {
        if (rawResponse.StartsWith("error:", StringComparison.Ordinal))
        {
            string message = rawResponse[6..].Trim();
            return WriteJsonEnvelope(ok: false, verb, result: null, error: message);
        }

        string trimmed = rawResponse.Trim();
        if (trimmed.Length > 0 && (trimmed[0] is '{' or '[' || trimmed is "null" or "true" or "false"))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                return trimmed;
            }
            catch (JsonException) { }
        }

        return WriteJsonEnvelope(ok: true, verb, result: rawResponse, error: null);
    }

    private static string FormatHumanReply(string verb, string rawResponse)
    {
        if (rawResponse.StartsWith("error:", StringComparison.Ordinal)) return rawResponse;
        try
        {
            switch (verb)
            {
                case "devices":
                    if (JsonSerializer.Deserialize(rawResponse, AudioJson.Default.EndpointArray) is { } devices)
                    {
                        var sb = new StringBuilder();
                        foreach (var ep in devices)
                            sb.Append(ep.Id).Append('\t').AppendLine(ep.Name);
                        return sb.ToString().TrimEnd();
                    }
                    break;
                case "apps":
                    if (JsonSerializer.Deserialize(rawResponse, AudioJson.Default.AppSessionArray) is { } apps)
                    {
                        var sb = new StringBuilder();
                        foreach (var app in apps)
                            sb.Append(app.Pid).Append('\t').Append(app.Label).Append('\t')
                                .Append(app.Process ?? "").Append('\t').AppendLine(app.Active ? "active" : "inactive");
                        return sb.ToString().TrimEnd();
                    }
                    break;
                case "volume":
                case "mute":
                    if (JsonSerializer.Deserialize(rawResponse, AudioJson.Default.VolumeState) is { } vol)
                        return $"level={vol.Percent}% muted={(vol.Muted ? "true" : "false")}";
                    break;
                case "status":
                    if (JsonSerializer.Deserialize(rawResponse, HostJson.Default.HostStatus) is { } st)
                        return $"pid={st.Pid} edition={st.Edition} packaged={st.Packaged} language={st.Language}";
                    break;
                case "outputs-get":
                    if (JsonSerializer.Deserialize(rawResponse, RoutingJson.Default.StringArray) is { } outs)
                        return string.Join(Environment.NewLine, outs);
                    break;
                case "current":
                    if (rawResponse != "null" && JsonSerializer.Deserialize(rawResponse, HostJson.Default.AppSession) is { } cur)
                        return $"{cur.Pid}\t{cur.Label}\t{cur.Process ?? ""}";
                    break;
            }
        }
        catch (JsonException) { }
        return rawResponse;
    }

    private static void WriteClientError(bool asJson, string verb, string code, int exitCode) =>
        WriteClientError(CommandOutput.Write, asJson, verb, code, exitCode);

    private static void WriteClientError(Action<string> emit, bool asJson, string verb, string code, int exitCode)
    {
        if (asJson)
        {
            emit(WriteJsonEnvelope(ok: false, verb, result: null, error: code, exitCode: exitCode));
        }
        else
        {
            emit("error: " + code);
        }
    }

    private static void WriteRuleError(Action<string> emit, int exitCode, string code) =>
        emit(RuleCommandLine.EncodeResult(new() { ExitCode = exitCode, Code = code }));

    private static string WriteJsonEnvelope(bool ok, string verb, string? result, string? error, int? exitCode = null)
    {
        using var stream = new MemoryStream(128);
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("ok", ok);
            if (!string.IsNullOrEmpty(verb)) writer.WriteString("verb", verb);
            if (result != null) writer.WriteString("result", result);
            if (error != null) writer.WriteString("error", error);
            if (exitCode.HasValue) writer.WriteNumber("exitCode", exitCode.Value);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteHelp(Action<string> emit)
    {
        string helpFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SonicRoute", "Command", "sr-help.txt");
        if (File.Exists(helpFile))
        {
            try { emit(File.ReadAllText(helpFile, Encoding.UTF8)); return; }
            catch (IOException) { }
        }
        emit(
            "SonicRoute CLI (sr)\n" +
            "  sr \"<rule name or id>\" [--full|--lite|--legacy]\n" +
            "  sr run-rule \"<rule name or id>\" [--json]\n" +
            "  sr status [--json]\n" +
            "  sr devices [render|capture] [--json]\n" +
            "  sr apps [offset] [--json]\n" +
            "  sr current [foregroundPid] [--json]\n" +
            "  sr default [render|capture] [console|multimedia|communications] [--json]\n" +
            "  sr default set <render|capture> <deviceId> [--json]\n" +
            "  sr volume [render|capture] <default|pid|deviceId> [level <0..100>|mute <true|false>] [--json]\n" +
            "  sr mute [render|capture] <default|pid|deviceId> [true|false|toggle] [--json]\n" +
            "  sr route <pid> <render|capture> [deviceId|default] [--json]\n" +
            "  sr outputs-get <pid> [--json]\n" +
            "  sr outputs-set <pid> <preferred> <out1> [out2...] [--json]\n" +
            "  sr cycle-output [pid] [--json]");
    }
}
