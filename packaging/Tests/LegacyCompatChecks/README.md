# Legacy compatibility checks

Build with the .NET 10 SDK and run with .NET Framework 4.8 on Windows. This harness links the production update sources from `shared/Updates` and references Core for net48. No desktop project or historical installation is needed.

From the repository root, run this in a dedicated PowerShell session with a fresh output directory.

```powershell
$out = [IO.Path]::GetFullPath('../outputs/runs/active/legacy-compat/中文 空格')
dotnet build packaging/Tests/LegacyCompatChecks/Checks.csproj -c Release -o $out
$env:SONICROUTE_DATA_DIRECTORY = Join-Path (Split-Path -Parent $out) 'data'
& (Join-Path $out 'LegacyCompatChecks.exe') checks
```

The checks cover Unicode/space paths,
working-directory independence, concurrent reads, fallback after a failed cached
lookup, ordinary bootstrap, Store exclusion and malformed update arguments.
The fallback check temporarily changes a private field in this isolated test
process only, then restores it. Do not run this tool against production data.

Optional local performance modes:

```text
LegacyCompatChecks.exe path
LegacyCompatChecks.exe json <fixture-directory>
LegacyCompatChecks.exe json-read <fixture-directory>
```

`path` warms the existing identity cache, then reads the executable path 1,000 times.
`json` reads/writes a `config.json` and 100 single-step `rule.json` fixtures, then
measures 1,000 warm rule read/write pairs; `json-read` measures the corresponding
read-only workload. Generate fixtures in a separate process. Compare fresh test
processes against frozen before/after product assemblies with alternating order.
Managed allocations are current-thread counts, not resident memory; these are
component measurements, not whole-application startup or background CPU benchmarks.

The existing `PersistenceChecks` harness separately validates config/rule JSON
compatibility, real atomic save/export/import validation, legacy data migration,
scheduled claims and watcher shutdown behavior.
