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
