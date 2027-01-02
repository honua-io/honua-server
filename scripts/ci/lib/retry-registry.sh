#!/usr/bin/env bash
# Source this file, then call: retry_transient <command> [args...]
# It repeats the command while a registry throttles it or is briefly unavailable. Any other error ends it at once.

# Below the time limit of the manifest jobs, so sustained throttling ends with the registry's error.
retry_budget_seconds=480
retry_transient() {
  local err_file attempt=1 max_attempts=5 delay=15 status
  err_file="$(mktemp)"
  while true; do
    status=0
    "$@" 2>"$err_file" || status=$?
    if [ "$status" -eq 0 ]; then
      rm -f "$err_file"
      return 0
    fi
    cat "$err_file" >&2
    if ! grep -Eiq '\b429 too many|status[^:]*: 429\b|toomanyrequests|too many requests|unexpected status.*: 50[0-9]|status [^ ]* 50[0-9]|HTTP/[^ ]* 50[0-9]|timeout|timed out|temporary failure|temporarily unavailable|connection reset|unexpected EOF' "$err_file" || [ "$attempt" -ge "$max_attempts" ] || [ $((SECONDS + delay)) -gt "$retry_budget_seconds" ]; then
      rm -f "$err_file"
      return "$status"
    fi
    echo "::warning::command failed (attempt ${attempt}/${max_attempts}, exit ${status}); retrying in ${delay}s" >&2
    sleep "$delay"
    delay=$((delay * 2))
    attempt=$((attempt + 1))
  done
}
