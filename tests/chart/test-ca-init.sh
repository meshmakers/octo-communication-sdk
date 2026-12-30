#!/usr/bin/env bash
# AB#11762 - guard for the update-ca-certs init container of this repository's adapter chart(s).
#
# The init container merges the private root CA (secrets.rootCa) into the trust store the adapter mounts at
# /etc/ssl/certs. It used to run `apk add ca-certificates` without `set -e`: when DNS was not up yet (an edge box right
# after a reboot, 2026-12-25 on mm-octo-mesh-edge-0001) apk failed, the script still exited 0, and the adapter started
# with the stock bundle without the root CA - TLS PartialChain, no token, offline until someone deleted the pod.
# The script now follows octo-mesh-adapter (AB#5303 / AB#4498): `set -eu`, no network at all (alpine ships the stock
# bundle), and an assertion that the merged bundle holds exactly stock + mounted certificates.
#
# Part 1 renders every chart with `helm template` and checks the script and the wiring (no cluster needed).
# Part 2 runs the rendered script in alpine with `--network none` - the boot without DNS - and checks that a valid CA
# merges and exits 0, and that a missing, empty or non-PEM root CA exits non-zero with a named reason, so Kubernetes
# keeps the adapter container from starting and retries the init container with back-off.
#
# Requirements: bash, helm >= 3; part 2 also docker and openssl (SKIP_DOCKER=1 runs part 1 only).
# Exit code 0 = all assertions hold.
# Usage:        tests/chart/test-ca-init.sh            (from anywhere)
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
charts=("src/charts/octo-plug-simulation")
values="$here/ca-init-values.yaml"
image="alpine:latest"
failures=0
checks=0

pass() { checks=$((checks + 1)); }
fail() { checks=$((checks + 1)); failures=$((failures + 1)); echo "  FAIL: $*" >&2; }

expect_contains() { # $1 = label, $2 = text, $3 = fixed string
  if grep -qF -- "$3" <<<"$2"; then pass; else fail "$1: expected '$3'"; fi
}

expect_absent_re() { # $1 = label, $2 = text, $3 = extended regex
  if grep -qE -- "$3" <<<"$2"; then fail "$1: '$3' must not appear"; else pass; fi
}

# The literal block of the update-ca-certs container's `sh -c` command, de-indented.
init_script() { # $1 = render
  awk '
    /- name: update-ca-certs/ { inside = 1; next }
    inside && !grab && /^ *- \|-?$/ { match($0, /^ */); base = RLENGTH; grab = 1; next }
    grab {
      if ($0 ~ /^ *$/) { print ""; next }
      match($0, /^ */)
      if (RLENGTH <= base) exit
      if (!ci) ci = RLENGTH
      print substr($0, ci + 1)
    }
  ' <<<"$1"
}

# The init container's block (name line up to the next container or the containers: key).
init_block() { # $1 = render
  awk '
    /- name: update-ca-certs/ { inside = 1 }
    inside && /^ *containers:/ { exit }
    inside { print }
  ' <<<"$1"
}

first_script="" # the script of the first chart, for part 2
for chart_rel in "${charts[@]}"; do
  chart="$here/../../$chart_rel"
  name="$(basename "$chart_rel")"

  render="$(helm template ca-test "$chart" -f "$values" 2>&1)" || { fail "$name: helm template failed: $render"; continue; }
  script="$(init_script "$render")"
  block="$(init_block "$render")"
  if [[ -z "$script" ]]; then
    fail "$name: no update-ca-certs init script in the render"
    continue
  fi
  [[ -n "$first_script" ]] || first_script="$script"

  # The first command must be `set -eu`: every later failure stops the container non-zero.
  first_cmd="$(grep -vE '^[[:space:]]*(#|$)' <<<"$script" | head -n1)"
  if [[ "$first_cmd" == "set -eu" ]]; then pass; else fail "$name: first command is '$first_cmd', expected 'set -eu'"; fi
  # No network: neither the package manager nor anything that needs DNS (comment lines do not count).
  code="$(grep -vE '^[[:space:]]*#' <<<"$script")"
  expect_absent_re "$name" "$code" '(^|[^a-z])(apk|wget|curl|nslookup)[[:space:]]'
  expect_absent_re "$name" "$code" 'update-ca-certificates'
  # The merge is asserted by counting, and missing/empty/non-PEM root CAs are refused.
  expect_contains "$name" "$script" '[ ! -s /mounted-certs/root-ca.pem ]'
  expect_contains "$name" "$script" 'if [ "$added" -lt 1 ]; then'
  expect_contains "$name" "$script" 'expected=$((before + added))'
  expect_contains "$name" "$script" 'if [ "$after" -ne "$expected" ]; then'
  # A cached alpine image starts without a registry round trip on an edge box that boots without DNS.
  expect_contains "$name" "$block" 'imagePullPolicy: IfNotPresent'
  # The adapter reads the merged bundle: the shared volume is mounted over its trust store.
  if grep -A2 -F -- '- name: updated-ca-certs' <<<"$render" | grep -qF 'mountPath: /etc/ssl/certs'; then pass; else
    fail "$name: the adapter container does not mount updated-ca-certs at /etc/ssl/certs"
  fi

  # Without a root CA there is nothing to merge and no init container.
  plain="$(helm template ca-test "$chart" -f "$values" --set secrets.rootCa= 2>&1 || true)"
  if grep -qF 'update-ca-certs' <<<"$plain"; then fail "$name: init container rendered without secrets.rootCa"; else pass; fi
done

if [[ "${SKIP_DOCKER:-0}" == "1" ]]; then
  echo "  part 2 (alpine --network none) skipped: SKIP_DOCKER=1"
elif [[ -z "$first_script" ]]; then
  fail "part 2: no init script rendered"
else
  for tool in docker openssl; do
    command -v "$tool" >/dev/null || { echo "  $tool is required for part 2 (SKIP_DOCKER=1 runs part 1 only)" >&2; exit 1; }
  done
  work="$(mktemp -d "${TMPDIR:-/tmp}/ab11762-ca-init.XXXXXX")"
  trap 'rm -rf "$work"' EXIT
  printf '%s\n' "$first_script" >"$work/init.sh"
  # Two throw-away CAs: a root and an intermediate chain, as the mm-cloud-issuer secret carries.
  for n in 1 2; do
    openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj "/CN=ab11762-test-ca-$n" \
      -keyout "$work/key$n.pem" -out "$work/ca$n.pem" >/dev/null 2>&1
  done

  run_case() { # $1 = case name; fills $work/$1/out; echoes "exit=<code>" then the log
    local dir="$work/$1"
    mkdir -p "$dir/mounted" "$dir/out"
    chmod 777 "$dir/out"
    set +e
    docker run --rm --network none --pull missing \
      -v "$work/init.sh:/init.sh:ro" -v "$dir/mounted:/mounted-certs:ro" -v "$dir/out:/shared-certs" \
      "$image" sh /init.sh >"$dir/log" 2>&1
    echo $? >"$dir/exit"
    set -e
  }

  # a) valid chain, no network: exits 0, bundle = stock + 2, both certificates present.
  mkdir -p "$work/valid/mounted"; cat "$work/ca1.pem" "$work/ca2.pem" >"$work/valid/mounted/root-ca.pem"
  run_case valid
  if [[ "$(cat "$work/valid/exit")" == "0" ]]; then pass; else fail "valid CA: exit $(cat "$work/valid/exit"): $(cat "$work/valid/log")"; fi
  bundle="$work/valid/out/ca-certificates.crt"
  if [[ -s "$bundle" ]]; then
    stock="$(docker run --rm --network none "$image" grep -c 'BEGIN CERTIFICATE' /etc/ssl/certs/ca-certificates.crt)"
    merged="$(grep -c 'BEGIN CERTIFICATE' "$bundle")"
    if [[ "$merged" -eq $((stock + 2)) ]]; then pass; else fail "valid CA: bundle has $merged certificates, expected $stock + 2"; fi
    for n in 1 2; do
      body="$(sed -n '2p' "$work/ca$n.pem")"
      if grep -qF -- "$body" "$bundle"; then pass; else fail "valid CA: certificate $n missing from the merged bundle"; fi
    done
  else
    fail "valid CA: no merged bundle in the shared volume"
  fi

  # b) missing, empty and non-PEM root CA: exit non-zero with a named reason (never an empty log).
  mkdir -p "$work/missing/mounted"
  mkdir -p "$work/empty/mounted"; : >"$work/empty/mounted/root-ca.pem"
  mkdir -p "$work/nopem/mounted"; echo "not a certificate" >"$work/nopem/mounted/root-ca.pem"
  for c in missing empty nopem; do
    run_case "$c"
    code="$(cat "$work/$c/exit")"
    if [[ "$code" != "0" ]]; then pass; else fail "$c root CA: exited 0, expected a failure"; fi
    if grep -qF 'ERROR:' "$work/$c/log"; then pass; else fail "$c root CA: no ERROR line in the log: '$(cat "$work/$c/log")'"; fi
    if [[ ! -s "$work/$c/out/ca-certificates.crt" ]]; then pass; else fail "$c root CA: a bundle was written anyway"; fi
  done
fi

echo "  $((checks - failures))/$checks checks passed"
if ((failures > 0)); then
  exit 1
fi
