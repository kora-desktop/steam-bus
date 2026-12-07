#!/usr/bin/env bash
# upload-rpm.sh VERSION [DIR]: upload the SteamBus RPMs of a release (x86_64 and aarch64, found
# in DIR, default the current directory) to the public package repository GameOS images read.
# As the other repositories publish: the one file per architecture. GameOS's `repo:update`
# rebuilds the index.
#
# A published version never changes: a key that exists is left as it is. The upload happens
# only when S3 answers 404; any other answer (403, no network, no credentials) fails before
# anything is sent, so the two architectures are published together or not at all.
set -euo pipefail
set +x

VERSION=${1:?usage: upload-rpm.sh VERSION [DIR]}
DIR=${2:-.}
BUCKET=playtron-dev2-global-os-public
ARCHES=(x86_64 aarch64)

# The version names a file and an S3 key: accept nothing but a semantic version.
if ! [[ $VERSION =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]]; then
  echo "'$VERSION' is not a version like 2.0.6"
  exit 1
fi

for arch in "${ARCHES[@]}"; do
  rpm="$DIR/SteamBus-$VERSION-1.fc41.$arch.rpm"
  if [ ! -f "$rpm" ]; then
    echo "Missing $rpm: nothing uploaded"
    exit 1
  fi
done

pending=()
for arch in "${ARCHES[@]}"; do
  name="SteamBus-$VERSION-1.fc41.$arch.rpm"
  key="repos/playtron-app/$arch/$name"
  if err=$(aws s3api head-object --bucket "$BUCKET" --key "$key" 2>&1 >/dev/null); then
    echo "$name is already published, leaving it"
    continue
  fi
  case $err in
    *"An error occurred (404)"*) pending+=("$arch") ;;
    *)
      echo "Could not tell whether $name is published, nothing uploaded:"
      echo "$err"
      exit 1
      ;;
  esac
done

for arch in "${pending[@]}"; do
  name="SteamBus-$VERSION-1.fc41.$arch.rpm"
  aws s3 cp "$DIR/$name" "s3://$BUCKET/repos/playtron-app/$arch/$name"
done
