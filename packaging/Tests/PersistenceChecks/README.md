# Persistence checks

This harness references the real Core project. It compares the current config/rule
serializer with the previous reflection contract, then runs actual atomic config
save, export/import validation, rule reload, scheduled claims and legacy migration.
`shutdown` independently verifies that both pending watcher callbacks can acquire
the store lock while disposal waits; this reproduced the original lock order failure.
It does not execute audio actions. Set `SONICROUTE_DATA_DIRECTORY` **in the parent
process** to a new disposable directory before each invocation (`checks` and
`legacy` must use separate directories). Never point it at production user data.

Build with SDK 10 for `net10.0-windows` and `net48`. Run the matching executable with a fresh isolated data directory.

NET10 also accepts:

```text
Checks fixtures <directory>
Checks perf reflection <directory>
Checks perf generated <directory>
```

Generate fixtures in a separate process. Keep harness publish settings consistent
across samples, run each sample in a fresh process, and alternate modes.
The current Lite product uses Native AOT. These harness timings cover persistence only.
Otherwise fixture serialization prewarms the reflection path and invalidates cold
comparisons. `configColdMs` covers serializer/options initialization and the first
config read; `coldMs` additionally reads 100 single-step rules. Warm reads/writes
each perform 2,000 operations. Allocations are current-thread managed bytes, not
process private memory; these timings are not whole-app startup or idle CPU results.

The NET10 persistence context is intentionally limited to config/rule contracts.
Update/network JSON and command responses keep their existing paths. Optional
execution history has a separate compact, write-only NET10 generated contract;
`SerializationChecks` verifies its JSONL format, original reader and language files.
Unknown fields in imported config backups still pass through
the existing `JsonDocument` transfer path.

Shared-profile regressions (NET 10): run the checks with `shared-profile-busy` and
`shared-profile-export`, each in a fresh process and an empty
`SONICROUTE_DATA_DIRECTORY`. The first fixture holds the actual named writer mutex.
