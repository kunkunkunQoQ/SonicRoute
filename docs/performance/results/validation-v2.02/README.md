# v2.02 sampler validation

These are the initial attempts on the official v2.02 binaries during development of the sampler. The comparison table and README FAQ use the release run following these checks.

- An initial launch of the script failed while constructing the report dictionary. Process sampling had yet to begin.
- [First desktop smoke run](smoke02.json) used one Full launch per view and shorter observation windows.
- [Desktop timing check](desktop.json) exposed duplicate samples near the end of a single window. The runner now rounds the remaining delay up to a full millisecond.
- [Audio smoke run](audio-smoke.json) exercised the first Full route and both mirror sinks. Endpoint check data was available. Exit verification failed because the sampler had not retained a Windows process handle. The runner now holds a handle for the lifetime of the measurement.
