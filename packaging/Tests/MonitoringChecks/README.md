# Monitoring checks

Build `Checks.csproj` for the desired target framework. The prepare script copies
the [legacy monitoring fixtures](../LegacyAudio/README.md) and replaces only native object construction and
COM release boundaries with managed fixtures. The managed checks do not access user audio state. The separate Native project exercises real Windows audio interfaces. Current product monitoring uses [PanelPeakMeter](../../../Native/Product/Audio/PanelPeakMeter.cs) and [AudioObservation](../../../Native/Product/Audio/AudioObservation.cs).

- `--panel-performance`: stable target reuse, dirty/explicit device selection,
  filter replacement, notification arrival during an in-flight read, registration
  recovery, asynchronous meter disposal during a blocked native read, skipped
  remaining sampling, and rapid new-instance startup while old cleanup finishes.
- `--endpoint-volumes-only`: existing output and microphone notification,
  incremental read, recovery and disposal checks.
- `--meter-only`: existing meter sampling, notifications, idle waits, recovery,
  target replacement and resource cleanup checks.
- No arguments: the original combined checks.

Operation counters and blocking fixtures verify execution behavior. They do not
measure native driver latency, physical input, idle CPU or whole-app performance.
