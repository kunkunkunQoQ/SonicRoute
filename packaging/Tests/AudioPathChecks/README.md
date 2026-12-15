# Audio path checks

Build and run with .NET 10 SDK on Windows:

```powershell
dotnet run --project packaging/Tests/AudioPathChecks/Checks.csproj -c Release -f net10.0-windows
```

Repeat with `net8.0-windows` and `net48` for compatibility. `-p:BaselineRevision=<commit>` compiles the corresponding Git sources and runs the common before/after cases, with the old public APIs on that side.

The preparation script compiles product service bodies with only native object construction/release replaced by managed fakes. The routing factory boundary is a fake as well. No real audio volume, mute, route, default-device or user data writes occur. This checks control flow, call counts, failure handling and reference protection; it does **not** prove native COM, physical audio, CPU savings, or installed Store behavior. Product code has no test hooks or new runtime dependency.

`--input-state` limits current-source execution to combined capture availability
and mute reads: first-session/PID selection, cache reuse and invalidation,
missing sessions, one read-failure retry, consistent state after disappearance,
reference protection during refresh, and unchanged checked-write verification.
These are fake sessions; PID-targeted calls do not prove that native capture
mute is isolated from other applications using the same recording device.

The baseline assertions document previous behavior, including the mixed-session and role-parameter defects, rather than treating those defects as the desired result.

Current-source checks also cover concurrent volume adjustments and a blocked refresh
with a waiting caller, verifying that generation sharing and Monitor wakeup finish.
The optional NET10 `--perf-session` (`concurrent` for four workers) measures the actual
ReadState method against managed fake sessions. It is a controlled local probe, not
a real COM, whole-process idle CPU or UI performance measurement. The reported
allocation count covers only the calling thread; it excludes worker allocations.

`--panel-snapshot` exercises the Core session snapshot against fake boundaries. Cases cover multiple sessions for a PID, hidden apps, recording separation, missing PIDs and retry after invalidation. The Native panel is verified separately.

`Native/Checks.csproj` references the real Core assembly. It reads actual device/application state and creates a temporary silent waveOut session. It only writes volume/mute for **its own PID**, restores those values, and closes that stream; it never writes global volume, microphones, routes or default devices. Run separately on each x64 runtime. It does not validate system-default switching or physical-device write failures.
