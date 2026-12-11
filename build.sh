#!/usr/bin/env bash
# Builds the Native AOT release of elevate-broker for Linux into ./publish/linux-<arch>.
# Uses the local .NET 10 SDK (plus clang and zlib1g-dev, which Native AOT links with) when
# there is one, otherwise the .NET SDK container image through docker.
set -euo pipefail
cd "$(dirname "$0")"

case "$(uname -m)" in
  x86_64) rid=linux-x64 ;;
  aarch64 | arm64) rid=linux-arm64 ;;
  *) echo "unsupported architecture: $(uname -m)" >&2; exit 1 ;;
esac
out="publish/$rid"

if command -v dotnet >/dev/null && dotnet --list-sdks | grep -q '^10\.'; then
  dotnet publish src/ElevateBroker -c Release -r "$rid" -o "$out" -nologo
else
  image=mcr.microsoft.com/dotnet/sdk:10.0-noble-aot
  echo "No .NET 10 SDK here; building in $image" >&2
  # Run as the calling user so the output is not owned by root; NuGet cache in .nuget/.
  mkdir -p .nuget/home
  docker run --rm --user "$(id -u):$(id -g)" -v "$PWD:/src" -w /src \
    -e HOME=/src/.nuget/home -e NUGET_PACKAGES=/src/.nuget/packages -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    "$image" dotnet publish src/ElevateBroker -c Release -r "$rid" -o "$out" -nologo
fi
echo "Built $out/elevate-broker"
