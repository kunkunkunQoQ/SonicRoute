'use strict';
const assert = require('node:assert/strict');
const test = require('node:test');
const { anonymize, verify } = require('./anonymize.cjs');

test('public evidence rejects a raw PID mixed into anonymized samples', () => {
  const raw = {
    startedUtc: '2026-01-01T00:00:00Z',
    scenarios: [{ samples: [{ processes: [{ Pid: 7604 }, { Pid: 6720 }, { Pid: 7604 }] }] }],
  };
  const report = anonymize(raw);
  const processes = report.scenarios[0].samples[0].processes;
  assert.deepEqual(processes.map(process => process.Pid), [1, 2, 1]);
  assert.doesNotThrow(() => verify(report));
  processes[2].Pid = 7604;
  assert.throws(() => verify(report), /Unredacted or unexpected/);
});

test('process instance labels are canonical even in previously anonymized samples', () => {
  const tick = 638000000000000000;
  const original = { startedUtc: '2026-01-01', scenarios: [{ samples: [{ processes: [
    { Pid: 1200, StartUtcTicks: tick }, { Pid: 1200, StartUtcTicks: tick },
    { Pid: 3200, StartUtcTicks: tick + 1024 },
  ] }] }] };
  const report = anonymize(original);
  const processes = report.scenarios[0].samples[0].processes;
  assert.deepEqual(processes.map(p => p.ProcessInstance), [1, 1, 2]);
  assert.doesNotThrow(() => verify(report));
  processes[0].ProcessInstance = tick;
  assert.throws(() => verify(report), /Unredacted or unexpected/);
});

test('schema 2 latency anonymizes endpoints, converts raw QPC to relative ms, drops QpcFrequencyHz and preserves chirp evidence', () => {
  const raw = {
    schema: 2,
    release: 'v2.02',
    edition: 'Full',
    startedUtc: '2026-12-11T10:00:00Z',
    finishedUtc: '2026-12-11T10:05:00Z',
    runner: 'BenchmarkLab 2.2.0',
    protocol: { Revision: 'benchmarklab-2.2-calibrated-v4', Profile: 'Custom' },
    host: {
      OperatingSystem: 'Microsoft Windows 11 Pro',
      OsVersion: '10.0.26300.1234',
      OsArchitecture: 'X64',
      LogicalProcessorCount: 16,
      TotalPhysicalMemoryMb: 32560,
      DotNetRuntime: '.NET 10.0.5',
      CpuModel: 'Example CPU 9000X',
      AudioDeviceSha256: 'deadbeef'
    },
    trials: [{
      Round: 1,
      EditionOrder: ['Full', 'Lite'],
      StartedUtc: '2026-12-11T10:00:05Z',
      CompletedUtc: '2026-12-11T10:01:05Z',
      ScenarioId: 'audio_forwarding_latency',
      ExecutionState: 'Completed',
      Latency: {
        PrimaryMetricName: 'Source to forwarded sink WASAPI onset',
        Series: [{
          Name: 'Source to forwarded sink WASAPI onset',
          Stage: 'PairedDigitalOnsets',
          Unit: 'ms',
          Method: 'OsProxy',
          ClockDomain: 'LocalQpc',
          ValidSampleCount: 100,
          DroppedSampleCount: 0,
          AttemptedCount: 100,
          TimeoutCensoredCount: 0,
          ObservationWindowMs: 500,
          CensoredP95Exceeded: false,
          CensoredP99Exceeded: false,
          P50: 42.1,
          P95: 48.2,
          MeanCi95Lower: 41.5,
          MeanCi95Upper: 42.7,
          MeasurementUncertaintyMs: 0.0105,
          JitterAvailable: true,
          JitterMs: 1.2,
          CaptureFormat: 'Example Virtual Mix A: 48000Hz 2ch 32f',
          SamplesMs: [42.1]
        }]
      },
      Observations: {
        SourceMix: 'Example Virtual Mix A',
        PrimarySink: 'Speakers (Example Audio B)',
        SecondarySink: 'None',
        QpcFrequencyHz: 10000000,
        SingleMirrorStatus: {
          Active: true,
          CapturePath: 'EndpointLoopback',
          FallbackReason: 'None',
          SourceSampleRate: 48000,
          NativeRatePassthrough: false,
          EndpointSwitches: 1,
          AlignedHandoffs: 1,
          SilentHandoffs: 0,
          UnalignedFallbacks: 0,
          PacedOverflowEvents: 0,
          Sinks: [{ Endpoint: '{0.0.0.00000000}.{11111111-2222-3333-4444-555555555555}', SubmittedFrames: 48000 }]
        },
        PulseAttempts: [{
          Phase: 'Single',
          Index: 1,
          Direction: 1,
          ArmQpc: 50000000000,
          SubmitQpc: 50000010000,
          PredictedSourceQpc: 50000110000,
          SourceQpc: 50000120000,
          Target1Qpc: 50000541000,
          Target2Qpc: null,
          Delay1Ms: 42.1,
          Outcome: 'Matched'
        }],
        NegativeControls: [{
          Phase: 'Pre-Single',
          Endpoint: 'Speakers (Example Audio B)',
          WindowMs: 1000,
          AmbientMarkerCount: 0,
          AmbientMarkerQpc: null,
          CapturedPackets: 100
        }]
      }
    }]
  };

  const pub = anonymize(raw, 2);
  assert.equal(pub.privacyVersion, 2);
  assert.equal(pub.runOrder, 2);
  assert.equal(pub.host.CpuModel, undefined);
  assert.equal(pub.host.AudioDeviceSha256, undefined);
  const obs = pub.trials[0].Observations;
  assert.equal(obs.QpcFrequencyHz, undefined);
  assert.equal(obs.SecondarySink, 'None');
  assert.match(obs.PrimarySink, /^Endpoint-\d+$/);
  assert.match(obs.SourceMix, /^Endpoint-\d+$/);
  assert.equal(obs.PulseAttempts[0].ArmQpc, undefined);
  assert.equal(obs.PulseAttempts[0].ArmOffsetMs, 0);
  assert.equal(obs.PulseAttempts[0].SubmitOffsetMs, 1);
  assert.equal(obs.PulseAttempts[0].SourceOffsetMs, 12);
  assert.equal(obs.PulseAttempts[0].Target1OffsetMs, 54.1);
  assert.equal(obs.NegativeControls[0].CapturedPackets, 100);
  assert.equal(obs.SingleMirrorStatus.CapturePath, 'EndpointLoopback');
  assert.equal(obs.SingleMirrorStatus.FallbackReason, 'None');
  assert.equal(obs.SingleMirrorStatus.SourceSampleRate, 48000);
  assert.equal(obs.SingleMirrorStatus.AlignedHandoffs, 1);
  assert.match(pub.trials[0].Latency.Series[0].CaptureFormat, /^Endpoint-\d+: 48000Hz 2ch 32f$/);
  assert.doesNotThrow(() => verify(pub));
});

test('schema 2 resource run strips boot-cumulative sharedAudioEngine Cpu100ns into zero-based window delta', () => {
  const raw = {
    schema: 2,
    startedUtc: '2026-12-11T10:00:00Z',
    environment: { os: 'Windows 11', osVersion: '10.0.26300.1', architecture: 'x64', logicalProcessors: 16, memoryBytes: 34359738368, powerScheme: 'High performance (8c5e7fda)' },
    scenarios: [{
      id: 'tray',
      edition: 'Full',
      round: 1,
      samples: [
        { elapsedSeconds: 0, sharedAudioEngine: [{ Pid: 4000, Name: 'audiodg', StartUtcTicks: 638000000000000000, Cpu100ns: 48838750000 }] },
        { elapsedSeconds: 2, sharedAudioEngine: [{ Pid: 4000, Name: 'audiodg', StartUtcTicks: 638000000000000000, Cpu100ns: 48838900000 }] }
      ]
    }]
  };
  const pub = anonymize(raw, 0);
  assert.equal(pub.environment.powerScheme, 'High Performance');
  assert.equal(pub.scenarios[0].samples[0].sharedAudioEngine[0].Cpu100ns, 0);
  assert.equal(pub.scenarios[0].samples[1].sharedAudioEngine[0].Cpu100ns, 150000);
  assert.doesNotThrow(() => verify(pub));
});
