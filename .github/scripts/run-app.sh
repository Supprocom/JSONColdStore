#!/usr/bin/env bash
# Starts one published executable, copied alone into a new empty folder, three times in that folder.
# usage: run-app.sh <exe>
set -euo pipefail

exe=$1
if command -v cygpath > /dev/null; then exe=$(cygpath -u "$exe"); fi
temp=${RUNNER_TEMP:-${TMPDIR:-/tmp}}
if command -v cygpath > /dev/null; then temp=$(cygpath -u "$temp"); fi

folder=$(mktemp -d "$temp/run-XXXXXX")
cp "$exe" "$folder/"
name=$(basename "$exe")
[ "$(ls -A "$folder")" = "$name" ] || { echo "The folder holds more than $name."; exit 1; }

cd "$folder"
for count in 1 2 3; do
  code=0
  output=$(./"$name") || code=$?
  output=$(printf '%s' "$output" | tr -d '\r')
  echo "run $count, exit code $code"
  echo "$output"
  [ "$code" -eq 0 ] || { echo "Run $count exited with $code."; exit 1; }
  printf '%s\n' "$output" | grep -qx "$count work note(s)" || { echo "Run $count did not print '$count work note(s)'."; exit 1; }
done
