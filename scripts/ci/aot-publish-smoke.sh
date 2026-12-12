#!/usr/bin/env bash
# Publish Honua.Server natively with docker/Dockerfile.aot's default linux/amd64 profile, without
# building an image, and hold package trim and AOT warnings to the reviewed allow-list.
#   aot-publish-smoke.sh [output directory]
# AOT_ILC_SINGLE_THREADED=false lets ILC use every core on a runner with memory to spare.
set -euo pipefail

output="${1:-artifacts/aot-publish-smoke}"
mkdir -p "${output}"
log="$(cd "${output}" && pwd)/aot-publish.log"
build_log="$(cd "${output}" && pwd)/aot-build.log"
profile=(
  -p:HonuaStoreProfile=postgis
  -p:HonuaUbuntuRuntimePublish=true
  -p:HonuaBuildProfile=full
  -p:HonuaUseSkiaNoDependencies=true
  -p:HonuaProtocolProfile=all
  -p:InvariantGlobalization=true
)
lock_arg="$(sh scripts/docker/server-lock-args.sh aot)"
if [ -n "${lock_arg}" ]; then
  profile+=("${lock_arg}")
fi

scripts/ci/dotnet-restore-retry.sh src/Honua.Server/Honua.Server.csproj \
  --runtime linux-x64 -p:RuntimeIdentifier=linux-x64 -p:PublishAot=true "${profile[@]}"

# Compile and native-link run as two commands, as in the image: ILC peaks near 14 GiB, so the
# parallel managed build ends (and its worker nodes exit) before ILC runs alone.
native=(
  --configuration Release
  --runtime linux-x64
  --self-contained true
  --no-restore
  --disable-build-servers
  -p:RuntimeIdentifier=linux-x64
  -p:PublishAot=true
  -p:DebugType=None
  -p:DebugSymbols=false
  -p:StripSymbols=true
  -p:OptimizationPreference=Speed
  -p:IlcOptimizationPreference=Speed
  -p:IlcSingleThreaded="${AOT_ILC_SINGLE_THREADED:-true}"
  "${profile[@]}"
)
started="${SECONDS}"
dotnet build src/Honua.Server/Honua.Server.csproj "${native[@]}" "-flp:LogFile=${build_log};Verbosity=minimal"
dotnet publish src/Honua.Server/Honua.Server.csproj "${native[@]}" --no-build -maxcpucount:1 \
  --output "${output}/publish" "-flp:LogFile=${log};Verbosity=minimal"
echo "Native AOT publish finished in $(( (SECONDS - started) / 60 )) min $(( (SECONDS - started) % 60 )) s."

sh scripts/docker/check-aot-package-trim-warnings.sh "${log}" src/Honua.Server/aot-package-trim-warning-allowlist.txt
test -x "${output}/publish/Honua.Server"
echo "Native AOT binary: $(( $(stat --printf='%s' "${output}/publish/Honua.Server") / 1024 / 1024 )) MB"
