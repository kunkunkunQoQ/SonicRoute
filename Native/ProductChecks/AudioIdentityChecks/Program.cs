using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Product;

static void Check(bool valid, string label)
{
    if (!valid) throw new Exception("FAIL: " + label);
    Console.WriteLine("PASS: " + label);
}

static int[] Writers(params (string? Endpoint, int Gain)[] sinks) =>
    Enumerable.Range(0, sinks.Length)
        .Select(i => MirrorAliasPolicy.Winner(sinks, i, static s => s.Endpoint, static s => s.Gain))
        .Where(i => i >= 0).ToArray();

Check(Writers(("A", 0), ("a", 80)).SequenceEqual([1]), "muted first alias cannot suppress an audible alias");
Check(Writers(("A", 80), ("a", 0)).SequenceEqual([0]), "audible alias wins in reverse order");
Check(Writers(("A", 80), ("B", 50), ("a", 110)).SequenceEqual([2, 1]), "loudest of overlapping outputs; separate endpoint unchanged");
Check(Writers(("A", 80), ("A", 80)).SequenceEqual([0]), "equal independent gains submit a single packet");
Check(Writers(("A", 0), ("A", 0)).SequenceEqual([0]), "all-muted aliases do not unmute or duplicate");
Check(Writers(("A", -1), (null, 100), ("A", 50), ("B", -1)).SequenceEqual([2]), "retired renderers and non-desktop sinks are excluded");
foreach (string name in new[] { "SonicRoute", "SonicRoute.EXE", "SonicRoute-v2.02-x64", "sonicroute-v2.02-Lite-x64.exe",
    "SonicRoute-v12.3.10-arm64", "SonicRoute-v2.0-Lite-arm64" })
    Check(AudioService.IsInternalApplication(0, name), "recognized host: " + name);
foreach (string name in new[] { "browser", "SonicRouteHelper", "SonicRoute-v2.02-x64-preview.exe",
    "SonicRoute-vx.2-x64", "SonicRoute-v2.02-Lite-aaa", "SonicRoute-v2.02.2.3.4-arm64", "SonicRoute-v2.1-Bench-x64" })
    Check(!AudioService.IsInternalApplication(0, name), "other process retained: " + name);

using var old = JsonDocument.Parse("""{"Language":"zh-CN","UnknownFutureField":17}""");
var migrated = ConfigService.ReadTransferConfig(old.RootElement);
Check(migrated.AudioGroups.Length == 0, "pre-group profiles remain unchanged");
var first = new AudioGroup { Name = "Group", Volume = 136, Color = "bad", Members =
    [new(@"exe:C:\Media\player.exe", "Player"), new(@"exe:c:\media\PLAYER.exe", "Duplicate"),
     new("exe:C:player.exe", "Unqualified"), new("ext:airplay-source:name:Kitchen", "Ambiguous")],
    Forwards = [new("Monitor", new(170, true, 210)), new("monitor", new(52, false))] };
var second = new AudioGroup { Name = "Other", HideMembers = true, Members =
    [new(@"EXE:C:\Media\Player.exe", "Duplicate"), new(@"exe:D:\Media\Player.exe", "Other Player") { Forwards = [] },
     new("ext:device:alpha\ncom.test", "Phone"), new("ext:device:beta\ncom.test", "Phone"),
     new("app:ExampleFamily!App", "Packaged")] };
migrated.AudioGroups = [first, first with { Name = "Duplicate" }, second];
var groupNode = new AudioAppInfo { AudioGroupId = first.Id, ProcessId = 0 };
var appNode = new AudioAppInfo { ProcessId = 1, ProcessName = first.Name };
migrated.AppIcons[groupNode.IconKey!] = new string('a', 64) + ".png";
migrated.NormalizeCollections();
Check(migrated.AudioGroups.Length == 2 && migrated.AudioGroups[0].Volume == 100 &&
    migrated.AudioGroups[0].Color == "#5485EA", "duplicate ID and malformed properties normalized");
Check(migrated.AudioGroups[0].Members.Length == 1 && migrated.AudioGroups[1].Members.Length == 4,
    "unique membership, full paths, packaged identities, device-qualified sources");
Check(migrated.AudioGroups[0].Forwards is [{ Gain: { VolumePercent: 170, MaximumVolumePercent: 210, Muted: true } }],
    "additional output deduplication preserves boost and mute");
using var transfer = JsonDocument.Parse(ConfigService.SerializeTransferConfig(migrated));
var loaded = ConfigService.ReadTransferConfig(transfer.RootElement);
Check(groupNode.IconKey == first.Target && appNode.IconKey == first.Name &&
    AppIconFiles.GetFileName(loaded, loaded.AudioGroups[0].Target) == migrated.AppIcons[first.Target] &&
    AppIconFiles.GetFileName(loaded, appNode.IconKey!) == null, "group icon survives config transfer separately from a same-name app");
Check(!loaded.AudioGroups[0].HideMembers && loaded.AudioGroups[1].HideMembers,
    "quick panel app visibility defaults on and persists independently per group");
Check(loaded.AudioGroups[1].Members[0].Forwards is { Length: 0 } &&
    loaded.AudioGroups[1].Forwards == null, "empty app forwards and absent group forwards survive transfer");
Check(transfer.RootElement.GetProperty("UnknownFutureField").GetInt32() == 17, "preserve unknown fields");
using var oldGroups = JsonDocument.Parse("""
    {"AudioGroups":[{"Id":"e6c74cfe983e44ef878d9cad5c11d692","Name":"Studio","Output":"A","Expanded":false,
      "Forwards":[{"Id":"B"},{"Id":"group:bad"}],
      "Members":[{"Key":"app:OldDirect","Label":"Direct","Output":"Device","Forwards":[{"Id":"C"}]},
                 {"Key":"app:OldMember","Label":"Member","Forwards":[{"Id":"D"},{"Id":"GROUP:bad"}]}]},
     {"Id":"f6c74cfe983e44ef878d9cad5c11d692","Name":"Other","Output":" group:bad","Input":"group:bad",
      "Members":[{"Key":"app:OldMember","Label":"Duplicate"}]}]}
    """);
var routes = ConfigService.ReadTransferConfig(oldGroups.RootElement);
var studio = routes.AudioGroups[0];
Check(!studio.HideMembers, "legacy collapsed groups show apps by default");
Check(studio.Members is [{ Key: "APP:OLDMEMBER", LegacyOutput: null }] &&
    routes.PendingPlaybackRoutes is [{ Key: "APP:OLDDIRECT", Output: "Device", Forwards: [{ Id: "C" }] }],
    "an explicit legacy primary becomes a direct device route, not a second group connection");
Check(studio.EffectiveForwards(studio.Members[0]).Select(f => f.Id).SequenceEqual(["D", "B"]) &&
    studio.Forwards is [{ Id: "B" }], "app and group forwards combine without accepting group sinks");
Check(routes.AudioGroups[1] is { Members.Length: 0, Input: null, Output: AudioService.SystemDefaultDeviceId },
    "invalid group-to-group destinations and duplicate sources are removed");
using var migratedRoutes = JsonDocument.Parse(ConfigService.SerializeTransferConfig(routes));
Check(!migratedRoutes.RootElement.GetProperty("AudioGroups")[0].GetProperty("Members")[0].TryGetProperty("Output", out _) &&
    ConfigService.ReadTransferConfig(migratedRoutes.RootElement).PendingPlaybackRoutes is [{ Output: "Device" }],
    "pending offline device choice survives another save without a member output override");
var legacyExtras = new AppConfig { AudioGroups = [new AudioGroup { Name = "Saved", Members =
    [new("app:FromFile", "Saved") { LegacyOutput = "A" }, new("app:None", "Cleared") { LegacyOutput = "A", Forwards = [] }] }] };
legacyExtras.NormalizeCollections();
using var savedExtras = JsonDocument.Parse(ConfigService.SerializeTransferConfig(legacyExtras));
Check(ConfigService.ReadTransferConfig(savedExtras.RootElement).PendingPlaybackRoutes is [{ Forwards: null }, { Forwards: [] }],
    "migration distinguishes separately saved additional outputs from a cleared list");
using var oldRules = JsonDocument.Parse("""[{"Id":"old","Action":39},{"Id":"other","Actions":[{"Action":40}]},{"Id":"mixed","Actions":[{"Action":39},{"Action":4,"Volume":67},{"Action":41}]}]""");
var remaining = AutoRuleStore.ReadTransfer(oldRules.RootElement);
Check(remaining is [{ Action: AutoRuleAction.SetAppVolume, Actions: [{Volume: 67}, {Action: AutoRuleAction.CycleGroupOutput}] }],
    "retired actions removed, later device actions retain their numeric identities");
Check((loaded.AudioGroups[0] with { Name = "Renamed" }).Target == first.Target, "rule address is independent of name");
Check(AutoRuleActions.CanTargetGroup(AutoRuleAction.SetAppInput) && !AutoRuleActions.CanTargetGroup(AutoRuleAction.SetAppInputMute) &&
    !AutoRuleActions.CanTargetGroup(AutoRuleAction.ToggleAppInputMute), "group input routing does not expose recording mute");

// A logical member is not a session. Exercise the same gain and journal code
// used for real WASAPI controls without mutating any Windows endpoint here.
const string member = @"EXE:C:\MEDIA\PLAYER.EXE";
const string stable = "endpoint|application%guid";
var one = GroupSessionId.Create(member, 1010, 100, stable, "instance-a");
var two = GroupSessionId.Create(member, 2020, 101, stable, "instance-b");
var reused = GroupSessionId.Create(member, 1010, 102, stable, "instance-a");
Check(one.Legacy == two.Legacy && one.Exact != two.Exact && reused.Exact != one.Exact &&
    GroupSessionId.Create(member, 1010, 100, stable, "instance-a") == one, "instance + process lifetime; stable across host restarts, not PID reuse");
Check(GroupSessionId.Create(member, 1010, 100, stable, "instance-c").Exact != one.Exact &&
    GroupSessionId.Create("APP:OTHER", 1010, 100, stable, "instance-a").Exact != one.Exact,
    "different WASAPI sessions or different app identities cannot share recovery");

var a = GroupLevel.Plan(member, one, null, false, .95f, false, .5f, false);
var b = GroupLevel.Plan(member, two, null, false, .30f, true, .5f, false);
Check(GroupLevel.Same(a.Applied, .475f) && !a.AppliedMute && GroupLevel.Same(b.Applied, .15f) && b.AppliedMute,
    "same application, independent levels and personal mute under one group");
foreach (bool reverse in new[] { false, true })
{
    var levels = new Dictionary<string, GroupLevel> { [one.Exact] = a, [two.Exact] = b };
    var order = reverse ? new[] { two, one } : [one, two];
    foreach (var session in order)
    {
        var prior = levels[session.Exact];
        levels[session.Exact] = GroupLevel.Plan(member, session, prior, false,
            prior.Applied, prior.AppliedMute, 0, true);
    }
    var interrupted = JsonSerializer.Deserialize<Dictionary<string, GroupLevel>>(JsonSerializer.Serialize(levels))!;
    var recovering = interrupted.Keys.ToHashSet();
    GroupSessionId.BindRecovery(interrupted, recovering, order.Reverse(), _ => true);
    foreach (var session in order.Reverse())
    {
        var prior = interrupted[session.Exact];
        var restored = GroupLevel.Plan(member, session, prior, recovering.Contains(session.Exact), 0, true, 1, false);
        var expected = session == one ? a : b;
        Check(GroupLevel.Same(restored.Applied, expected.Base) && restored.AppliedMute == expected.Muted,
            $"host restart after zero and mute: independent session {(session == one ? "A" : "B")}, reverse={reverse}");
    }
    var departed = order[0];
    var survivor = order[1];
    Check(!GroupSessionId.BindRecovery(interrupted, recovering, [survivor], _ => true) && interrupted.Count == 2,
        $"late device can still restore its own state, reverse={reverse}");
    GroupSessionId.BindRecovery(interrupted, recovering, [survivor], owner => owner == survivor.Owner);
    Check(interrupted.Count == 1 && interrupted.ContainsKey(survivor.Exact) && !recovering.Contains(departed.Exact),
        $"only the matching survivor retains recovery, reverse={reverse}");
}
var peer = GroupSessionId.Create(member, 1010, 100, stable, "instance-peer");
var peerLog = new Dictionary<string, GroupLevel> { [one.Exact] = a };
var pendingPeer = peerLog.Keys.ToHashSet();
Check(!GroupSessionId.BindRecovery(peerLog, pendingPeer, [peer], owner => owner == peer.Owner) &&
    peerLog.ContainsKey(one.Exact) && !peerLog.ContainsKey(peer.Exact),
    "a second token under the same process cannot retire or inherit a missing instance");
Check(GroupSessionId.BindRecovery(peerLog, pendingPeer, [], _ => false) && peerLog.Count == 0,
    "an absent instance retires at the end of its process lifetime");
var priorLog = new Dictionary<string, GroupLevel> { [one.Legacy] = a with { Legacy = null, Owner = null, LegacyWritten = 101 } };
var oldRecovery = priorLog.Keys.ToHashSet();
Check(!GroupSessionId.BindRecovery(priorLog, oldRecovery, [], _ => false) && priorLog.Count == 1, "offline legacy recovery remains pending");
GroupSessionId.BindRecovery(priorLog, oldRecovery, [one], _ => false);
Check(priorLog.Count == 1 && priorLog[one.Exact] == a && oldRecovery.SetEquals([one.Exact]), "single legacy session migrates once");
GroupSessionId.BindRecovery(priorLog, oldRecovery, [reused], _ => false);
Check(priorLog.Count == 0 && oldRecovery.Count == 0, "new process generation cannot inherit stale mute or gain");
priorLog.Add(one.Legacy, a with { Legacy = null, Owner = null, LegacyWritten = 105 });
oldRecovery.Add(one.Legacy);
GroupSessionId.BindRecovery(priorLog, oldRecovery, [two, one], _ => false);
Check(priorLog.Count == 0 && oldRecovery.Count == 0, "ambiguous legacy entry never unmutes an arbitrary sibling");

foreach (long? written in new long?[] { null, 0, 99, 100 })
{
    priorLog.Add(one.Legacy, a with { Legacy = null, Owner = null, LegacyWritten = written });
    oldRecovery.Add(one.Legacy);
    GroupSessionId.BindRecovery(priorLog, oldRecovery, [one], _ => true);
    Check(priorLog.Count == 0 && oldRecovery.Count == 0,
        $"legacy recovery refuses an unverifiable or newer process, timestamp={written}");
}

var quarter = GroupLevel.Plan(member, one, a, false, .475f, false, .25f, true);
var pending = quarter with { BeforeWrite = a.Applied, BeforeMute = a.AppliedMute };
var reloaded = GroupLevel.Plan(member, one, pending, true, a.Applied, a.AppliedMute, .25f, true);
Check(reloaded == quarter && GroupLevel.Same(quarter.Applied, .2375f), "interrupted move to another group applies exactly one new gain");
var partialRelease = GroupLevel.Plan(member, one, pending, true, a.Base, true, 1, false);
Check(GroupLevel.Same(partialRelease.Applied, a.Base) && !partialRelease.AppliedMute,
    "interrupted release after restoring base and before unmute never amplifies it");
var personal = GroupLevel.Plan(member, one, quarter, false, .2375f, true, .25f, true, level: 60, mute: true);
var released = GroupLevel.Plan(member, one, personal, false, .15f, true, 1, false);
Check(GroupLevel.Same(personal.Applied, .15f) && GroupLevel.Same(released.Applied, .60f) && released.AppliedMute,
    "app's own volume and mute edit survives group unmute and leave");
var zero = GroupLevel.Plan(member, one, a, false, .20f, true, 0, false);
var changed = GroupLevel.Plan(member, one, zero, false, .70f, true, .50f, false);
Check(GroupLevel.Same(zero.Base, .40f) && GroupLevel.Same(changed.Applied, .35f) && changed.Muted,
    "external edits are inverted once, and zero gain never divides");

var fineA = GroupLevel.Plan(member, one, null, false, .967f, false, 1, false, delta: 5);
var fineB = GroupLevel.Plan(member, two, null, false, .303f, false, 1, false, delta: 5);
Check(GroupLevel.Same(fineA.Base, 1) && GroupLevel.Same(fineB.Base, .353f) &&
    VolumeLink.Begin(["main", "sink"], "main", "main", 97, (int)Math.Round(fineA.Base * 100), null, null)
        .Target("sink", 40, false).Level == 43, "managed siblings keep fractional deltas and propagate first readback once");

// Linked output levels use the source readback and one snapshot per drag.
string[] devices = ["main", "sink", "third"];
var gesture = new VolumeDrag();
VolumeLink Move(int before, int actual) => VolumeLink.Begin(devices, "main", "main", before, actual, null, gesture);
int Follow(VolumeLink request, string id, int current)
{
    int value = request.Target(id, current, false).Level ?? current;
    if (request.Step != 0) request.Drag?.Applied(id, value);
    return value;
}
var down = Move(100, 90);
Check(Follow(down, "sink", 50) == 40 && Follow(down, "third", 3) == 0, "negative delta, independent clipping");
var back = Move(90, 100);
Check(Follow(back, "sink", 40) == 50 && Follow(back, "third", 0) == 3, "drag restores lower clipped peer");
var reverseLink = VolumeLink.Begin(devices, "main", "sink", 40, 45, null, null);
Check(reverseLink.Peer("main") && !reverseLink.Peer("SINK") && Follow(reverseLink, "main", 90) == 95, "reverse source and case-insensitive self exclusion");
Check(Follow(reverseLink, "third", 98) == 100 && reverseLink.Target("third", 58, false, 60).Level == 60,
    "100 percent and device-specific limits");
var same = VolumeLink.Begin(devices, "main", "main", 100, 100, null, null);
Check(!same.Changed && same.Target("sink", 12, true) == (null, null), "zero applied movement is a no-op");
var unmute = VolumeLink.Begin(devices, "main", "main", 20, 20, false, null);
Check(unmute.Changed && unmute.Target("sink", 40, false).Mute == null && unmute.Target("third", 80, true).Mute == false,
    "mute uses explicit destination across mixed states, including no-op source");
var ceiling = new VolumeDrag();
int src = 30, sinkLevel = 93;
for (int i = 0; i < 400; i++)
{
    int next = (i % 4) switch { 0 => 99, 1 => 0, 2 => 100, _ => 30 };
    var edit = VolumeLink.Begin(devices, "main", "main", src, next, null, ceiling);
    sinkLevel = Follow(edit, "sink", sinkLevel);
    if (sinkLevel != Math.Clamp(93 + next - 30, 0, 100)) throw new Exception("drag drift");
    src = next;
}
Check(sinkLevel == 93, "400 repeated reversals without drift");
var rebound = VolumeLink.Begin(devices, "new", "main", 30, 25, null, ceiling);
Check(Follow(rebound, "sink", 40) == 35, "route change discards previous drag snapshot");
var cfg = new AppConfig { AudioGroups = [new AudioGroup { Name = "Bus" }] };
string bus = cfg.AudioGroups[0].Target;
string appScope = AudioGroup.StableKey(@"exe:C:\Media\Player.exe")!;
foreach (string scope in new[] { "system", bus, appScope })
{
    cfg.SetPlaybackVolumeLink(scope, "main");
    cfg.SetPlaybackVolumeLink(scope, "sink");
}
var frozen = cfg.Snapshot();
cfg.SetPlaybackVolumeLink("system", "SINK");
Check(cfg.PlaybackVolumeLinks!["system"].SequenceEqual(["main"]) && frozen.PlaybackVolumeLinks!["system"].Length == 2,
    "Ctrl toggle is copy-on-write and independent of save snapshot");
using var linkJson = JsonDocument.Parse(ConfigService.SerializeTransferConfig(cfg));
var linked = ConfigService.ReadTransferConfig(linkJson.RootElement);
Check(linked.PlaybackVolumeLinks is { Count: 3 } map && map[appScope].Length == 2 &&
    map[bus].Length == 2 && map["system"].Length == 1 && !map.ContainsKey("capture"),
    "portable config round-trip isolates app, group and playback endpoints");
Check(ConfigService.ReadTransferConfig(old.RootElement).PlaybackVolumeLinks == null,
    "pre-link configuration keeps the original path");

var malformed = new AppConfig
{
    PlaybackVolumeLinks = new()
    {
        ["system"] = ["Out", "OUT", AudioService.SystemDefaultInputDeviceId, "{0.0.1.00000000}.{in}", ""],
        ["windows:42"] = ["stale PID"], ["group:missing"] = ["deleted"]
    }
};
malformed.NormalizeCollections();
Check(malformed.PlaybackVolumeLinks is { Count: 1 } scopes && scopes["system"].SequenceEqual(["Out"]),
    "ignore input devices, duplicate outputs, stale PID and removed group on load");

// Verify SIMD float passthrough and >100% soft-knee limiter math
float[] unityInput = [-1f, -0.95f, -0.5f, -0.0001234f, 0f, 0.0001234f, 0.5f, 0.95f, 1f];
float[] unityOutput = new float[unityInput.Length];
SonicRoute.Native.Audio.ProcessLoopbackSupport.ApplyGainFloat(unityInput, unityOutput, 1f);
Check(unityInput.SequenceEqual(unityOutput), "100% gain keeps 32-bit float samples bit-exact without limiting");

float[] boostInput = [-0.9f, -0.5f, -0.2f, 0f, 0.2f, 0.35f, 0.5f, 0.7f, 0.9f, 1.0f, float.NaN, float.PositiveInfinity, float.NegativeInfinity];
float[] boostOutput = new float[boostInput.Length];
SonicRoute.Native.Audio.ProcessLoopbackSupport.ApplyGainFloat(boostInput, boostOutput, 3f);
for (int i = 0; i < boostInput.Length; i++)
{
    float expected = SonicRoute.Native.Audio.ProcessLoopbackSupport.SoftLimitSample(boostInput[i] * 3f);
    Check(MathF.Abs(boostOutput[i] - expected) <= 1e-5f, $"SIMD soft-limiter matches scalar at index {i}");
}
Check(MathF.Abs(boostOutput[4] - 0.6f) <= 1e-6f, "signals below knee stay strictly linear even at 300% gain");
Check(boostOutput[5] > 0.75f && boostOutput[5] < boostOutput[6] && boostOutput[6] < boostOutput[7] &&
    boostOutput[7] < boostOutput[8] && boostOutput[8] < boostOutput[9] && boostOutput[9] < 1f,
    "300% gain compresses peaks strictly monotonically below 1.0 without flat-top hard clipping");
Check(boostOutput[10] == 0f && boostOutput[11] == 1f && boostOutput[12] == -1f,
    "soft-limiter sanitizes NaN and +/-Infinity safely");

float[] rawFloats = [0.12345678f, -0.00000123f, float.NaN, float.PositiveInfinity, float.NegativeInfinity, 1.25f, -1.25f, 0f, 0.5f];
float[] sanitized = new float[rawFloats.Length];
SonicRoute.Native.Audio.ProcessLoopbackSupport.SanitizeFloat(rawFloats, sanitized);
Check(sanitized[0] == 0.12345678f && sanitized[1] == -0.00000123f && sanitized[2] == 0f &&
    sanitized[3] == 0f && sanitized[4] == 0f && sanitized[5] == 1.25f && sanitized[6] == -1.25f,
    "SanitizeFloat preserves full 32-bit float precision and headroom while zeroing non-finite values");
