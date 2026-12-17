#!/usr/bin/env bash
# Shared shell helpers for LWSMF Windows/Android/iOS release packaging scripts.

to_posix_path() {
  local input="$1"
  if [ -z "$input" ]; then
    return 0
  fi
  if command -v cygpath >/dev/null 2>&1; then
    cygpath -u "$input"
  elif [[ "$input" =~ ^([A-Za-z]):[/\\](.*)$ ]]; then
    local drive="${BASH_REMATCH[1],,}"
    local rest="${BASH_REMATCH[2]//\\//}"
    printf '/%s/%s' "$drive" "$rest"
  else
    printf '%s' "${input//\\//}"
  fi
}

to_win_path() {
  local input="$1"
  local repo_root="${ROOT:-.}"
  if [ -z "$input" ]; then
    return 0
  fi
  if [[ "$input" != /* && ! "$input" =~ ^[A-Za-z]:[/\\] ]]; then
    input="$repo_root/$input"
  fi
  if command -v cygpath >/dev/null 2>&1; then
    cygpath -m "$input"
  elif [[ "$input" =~ ^/([a-zA-Z])/(.*)$ ]]; then
    printf '%s:/%s' "${BASH_REMATCH[1]^^}" "${BASH_REMATCH[2]}"
  else
    printf '%s' "$input"
  fi
}

ensure_temp_solution() {
  local godot_dir="$ROOT/godot"
  if [ ! -f "$SLN" ]; then
    echo "== creating temporary solution for Godot .NET export =="
    "$DOTNET_BIN" new sln --format sln --name Lwsmf --output "$(to_win_path "$godot_dir")" >/dev/null 2>&1 \
      || "$DOTNET_BIN" new sln --name Lwsmf --output "$(to_win_path "$godot_dir")" >/dev/null
    SLN_CREATED=true
    "$DOTNET_BIN" sln "$(to_win_path "$SLN")" add "$(to_win_path "$godot_dir/Lwsmf.csproj")" >/dev/null
  fi
}

cleanup_temp_solution() {
  if [ "${SLN_CREATED:-false}" = true ] && [ -n "${SLN:-}" ]; then
    rm -f "$SLN" "$ROOT/godot/Lwsmf.slnx"
  fi
}

SEMVER_ERE='^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-(0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(\.(0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*)?$'

validate_semver_version() {
  local version="$1"
  if [[ ! "$version" =~ $SEMVER_ERE ]]; then
    echo "ERROR: invalid --version '$version' (expected strict SemVer X.Y.Z[-prerelease])" >&2
    return 2
  fi
  return 0
}

GODOT_EXPORT_FATAL_ERE="SCRIPT ERROR:|Parse Error:|no solution file was found|Sdk not found|Export \.NET Project: Failed|Cannot export|ERROR: Failed to export|ERROR: Project export for preset|ERROR: 导出:|BUILD FAILED"

check_godot_export_log_fatal() {
  local log_file="$1"
  local label="${2:-export}"
  if [ -f "$log_file" ] && grep -qE "$GODOT_EXPORT_FATAL_ERE" "$log_file"; then
    echo "ERROR: ${label} log reports script/build errors (see $log_file)" >&2
    return 1
  fi
  return 0
}
