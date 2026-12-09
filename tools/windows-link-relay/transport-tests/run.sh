#!/bin/sh
# Isolate the .NET CurrentUser trust store, build output, and SDK telemetry.
set -eu
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
if [ "$(uname -s)" != Linux ]; then
    printf '%s\n' 'This loopback fixture requires Linux and the .NET 10 SDK.' >&2
    exit 1
fi
sandbox=$(mktemp -d)
trap 'rm -rf -- "$sandbox"' EXIT
trap 'exit 1' HUP INT TERM
mkdir "$sandbox/home"
export HOME="$sandbox/home"
export DOTNET_CLI_HOME="$HOME"
export XDG_DATA_HOME="$sandbox/data"
export XDG_CONFIG_HOME="$sandbox/config"
export NUGET_PACKAGES="$sandbox/packages"
export XDG_RUNTIME_DIR="$sandbox/run"
mkdir -m 700 "$XDG_DATA_HOME" "$XDG_CONFIG_HOME" "$XDG_RUNTIME_DIR"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
export SONICROUTE_RELAY_TEST_HOME="$HOME"
dotnet run --project "$here/TransportTests.csproj" --artifacts-path "$sandbox/artifacts"
