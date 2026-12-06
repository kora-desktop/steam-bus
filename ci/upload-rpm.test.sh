#!/usr/bin/env bash
# Exercise upload-rpm.sh against a stand-in `aws`: sh ci/upload-rpm.test.sh
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir "$work/bin" "$work/rpms"

# The stand-in answers head-object from $HEAD_x86_64 / $HEAD_aarch64 (ok, 404, 403, net)
# and records every call in $work/calls.
cat > "$work/bin/aws" <<'AWS'
#!/usr/bin/env bash
echo "$*" >> "$CALLS"
if [ "$1 $2" = "s3api head-object" ]; then
  key=$6
  arch=$(basename "$(dirname "$key")")
  var=HEAD_$arch
  case ${!var} in
    ok) echo '{}' ;;
    404) echo "An error occurred (404) when calling the HeadObject operation: Not Found" >&2; exit 254 ;;
    403) echo "An error occurred (403) when calling the HeadObject operation: Forbidden" >&2; exit 254 ;;
    net) echo 'Could not connect to the endpoint URL: "https://playtron-dev2-global-os-public.s3.eu-west-1.amazonaws.com/x"' >&2; exit 255 ;;
  esac
fi
AWS
chmod +x "$work/bin/aws"
export CALLS="$work/calls"
export PATH="$work/bin:$PATH"

touch "$work/rpms/SteamBus-2.0.6-1.fc41.x86_64.rpm" "$work/rpms/SteamBus-2.0.6-1.fc41.aarch64.rpm"
failed=0

# run NAME EXPECT_EXIT EXPECT_PUTS X86_HEAD AARCH64_HEAD [VERSION]
run() {
  local name=$1 want_exit=$2 want_puts=$3
  export HEAD_x86_64=$4 HEAD_aarch64=$5
  : > "$CALLS"
  local code=0
  "$here/upload-rpm.sh" "${6:-2.0.6}" "$work/rpms" > "$work/out" 2>&1 || code=$?
  local puts
  puts=$(grep -c '^s3 cp' "$CALLS" || true)
  if [ "$code" -eq "$want_exit" ] && [ "$puts" = "$want_puts" ]; then echo "ok   $name"; return; fi
  echo "FAIL $name: exit $code, $puts uploads"; cat "$work/out"; failed=1
}

run "both published: skip" 0 0 ok ok
run "both missing: one upload each" 0 2 404 404
grep -q '^s3 cp .*SteamBus-2.0.6-1.fc41.x86_64.rpm s3://playtron-dev2-global-os-public/repos/playtron-app/x86_64/SteamBus-2.0.6-1.fc41.x86_64.rpm$' "$CALLS" || { echo "FAIL x86_64 key"; failed=1; }
grep -q '^s3 cp .*SteamBus-2.0.6-1.fc41.aarch64.rpm s3://playtron-dev2-global-os-public/repos/playtron-app/aarch64/SteamBus-2.0.6-1.fc41.aarch64.rpm$' "$CALLS" || { echo "FAIL aarch64 key"; failed=1; }
run "one published, one missing: one upload" 0 1 ok 404
run "403: fail, no upload" 1 0 403 403
run "403 on the second: fail, no upload at all" 1 0 404 403
run "network error: fail, no upload" 1 0 net net
run "bad version: fail" 1 0 404 404 '2.0.6/../x'

rm "$work/rpms/SteamBus-2.0.6-1.fc41.aarch64.rpm"
run "missing aarch64 RPM: fail, no upload" 1 0 404 404
touch "$work/rpms/SteamBus-2.0.6-1.fc41.aarch64.rpm"
rm "$work/rpms/SteamBus-2.0.6-1.fc41.x86_64.rpm"
run "missing x86_64 RPM: fail, no upload" 1 0 404 404

exit "$failed"
