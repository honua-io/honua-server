#!/usr/bin/env bash
# AOT-publishes Honua.Server with the same flags as docker/Dockerfile.aot (linux-x64, default profile)
# into <outdir>; logs every diagnostic to artifacts/<label>-aot.log. Uses whichever dotnet is on PATH.
set -uo pipefail
label=$1; out=$2; mkdir -p artifacts; rm -rf "${out:?}"; mkdir -p "$out"
common=(-p:RuntimeIdentifier=linux-x64 -p:HonuaBuildProfile=full -p:HonuaUseSkiaNoDependencies=true
        -p:HonuaProtocolProfile=all -p:HonuaIncludeOracle=false -p:HonuaIncludeSnowflake=false)
dotnet --version
start=$(date +%s)
dotnet restore src/Honua.Server/Honua.Server.csproj --runtime linux-x64 "${common[@]}" -v q > "artifacts/$label-aot-restore.log" 2>&1 || { echo "restore failed"; tail -20 "artifacts/$label-aot-restore.log"; exit 1; }
dotnet publish src/Honua.Server/Honua.Server.csproj -c Release --runtime linux-x64 --no-restore --self-contained true \
  --output "$out" -p:PublishAot=true -p:DebugType=None -p:DebugSymbols=false -p:HonuaNobleRuntimePublish=true \
  -p:StripSymbols=true -p:OptimizationPreference=Speed -p:IlcOptimizationPreference=Speed -p:IlcSingleThreaded=true \
  -p:TreatWarningsAsErrors=false "${common[@]}" ${EXTRA_PUBLISH_ARGS:-} \
  "-flp:logfile=artifacts/$label-aot.log;verbosity=minimal" -clp:ErrorsOnly > "artifacts/$label-aot.console" 2>&1
rc=$?
echo "publish rc=$rc secs=$(( $(date +%s)-start ))"
ls -l "$out/Honua.Server" 2>/dev/null | awk '{print "exe_bytes="$5}'
du -sb "$out" | awk '{print "dir_bytes="$1}'
grep -oE '(warning|error) (IL|NETSDK|CS|CA)[0-9]+' "artifacts/$label-aot.log" | sort | uniq -c
exit $rc
