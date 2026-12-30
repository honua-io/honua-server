#!/usr/bin/env bash
# Size .NET builds to the runner's CPU quota. MSBuild otherwise starts one worker per host core,
# which on a shared 128-core host means dozens of workers inside an 8-core slice.
set -euo pipefail

cgroup_root="${HONUA_CGROUP_ROOT:-/sys/fs/cgroup}"
cgroup_file="${HONUA_CGROUP_FILE:-/proc/self/cgroup}"

[[ -z "${DOTNET_PROCESSOR_COUNT:-}" && -r "${cgroup_file}" ]] || exit 0

cgroup_path="$(sed -n 's/^0:://p' "${cgroup_file}")"
smallest=0
while [[ -n "${cgroup_path}" && "${cgroup_path}" != / ]]; do
  if read -r quota period 2>/dev/null < "${cgroup_root}${cgroup_path}/cpu.max" && [[ "${quota}" != max ]]; then
    cores=$((quota / period))
    ((cores >= 1)) || cores=1
    if ((smallest == 0 || cores < smallest)); then smallest="${cores}"; fi
  fi
  cgroup_path="${cgroup_path%/*}"
done

if ((smallest > 0)); then
  echo "DOTNET_PROCESSOR_COUNT=${smallest}" >> "${GITHUB_ENV}"
  echo "Limited .NET to ${smallest} processors, the runner's CPU quota."
fi
