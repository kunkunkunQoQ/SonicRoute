# Native reliability checks

Build against the Full or Lite product assembly. Give each invocation a fresh output directory. The harness uses isolated settings, exercises corruption recovery, import and queued saves, and starts only its own diagnostic and restart helpers. It does not start the product UI or write audio settings.

```powershell
foreach ($edition in 'Full','Lite') {
    $target = Join-Path $env:TEMP ([guid]::NewGuid().ToString())
    dotnet run --project checks/ReliabilityChecks -c Release "-p:SonicRouteEdition=$edition" -- $target
    if ($LASTEXITCODE) { throw "See $target/console.log" }
}
```
