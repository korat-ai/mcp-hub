#!/usr/bin/env bash
# Regenerate the synthetic LDAP export outside the .NET implementation.
set -euo pipefail
fixture=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d "${TMPDIR:-/tmp}/directory-fixture.XXXXXXXX")
trap 'rm -f "$work/sdk.jar" "$work/approved-ad.ldif"; rmdir "$work"' EXIT
curl --fail --silent --show-error --location --retry 3 \
  https://repo.maven.apache.org/maven2/com/unboundid/unboundid-ldapsdk/7.0.7/unboundid-ldapsdk-7.0.7.jar \
  --output "$work/sdk.jar"
printf 'b74d715785e2264549637b1a4edd20160e9ff8e4a96fc2811d58bfe98bb94997  %s\n' "$work/sdk.jar" \
  | shasum -a 256 -c
java -Dfile.encoding=UTF-8 --class-path "$work/sdk.jar" \
  "$fixture/AdExport.java" "$work/approved-ad.ldif"
cmp "$fixture/approved-ad.ldif" "$work/approved-ad.ldif"
shasum -a 256 "$fixture/approved-ad.ldif"
