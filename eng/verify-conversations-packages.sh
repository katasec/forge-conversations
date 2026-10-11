#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 2 ]]; then
  echo "usage: $0 <package-directory> <repository-commit>" >&2
  exit 64
fi

package_directory=$1
repository_commit=$2
repository_url="https://github.com/katasec/forge-conversations"

verify_package() {
  local package_id=$1
  local version=$2
  local assembly_name=$3
  local expected_dependency=${4:-}
  local nupkg="$package_directory/$package_id.$version.nupkg"
  local snupkg="$package_directory/$package_id.$version.snupkg"
  local contents nuspec_path nuspec dependencies

  [[ -f "$nupkg" ]] || { echo "Missing package: $nupkg" >&2; exit 1; }
  [[ -f "$snupkg" ]] || { echo "Missing symbols package: $snupkg" >&2; exit 1; }

  contents=$(unzip -Z1 "$nupkg")
  grep -Fx "README.md" <<<"$contents" >/dev/null
  grep -Fx "LICENSE.md" <<<"$contents" >/dev/null
  grep -Fx "lib/net10.0/$assembly_name.dll" <<<"$contents" >/dev/null
  if grep -E '(^|/)(src|tests)/|ClientRuntime' <<<"$contents" >/dev/null; then
    echo "$package_id contains source/test paths or a ClientRuntime artifact." >&2
    exit 1
  fi
  grep -F "$assembly_name.pdb" < <(unzip -Z1 "$snupkg") >/dev/null

  nuspec_path=$(grep -E '^[^/]+\.nuspec$' <<<"$contents")
  [[ -n "$nuspec_path" ]] || { echo "Missing nuspec in $nupkg" >&2; exit 1; }
  nuspec=$(unzip -p "$nupkg" "$nuspec_path")
  grep -F "<id>$package_id</id>" <<<"$nuspec" >/dev/null
  grep -F "<version>$version</version>" <<<"$nuspec" >/dev/null
  grep -F '<repository ' <<<"$nuspec" | grep -F 'type="git"' | grep -F "url=\"$repository_url\"" | grep -F "commit=\"$repository_commit\"" >/dev/null

  dependencies=$(grep '<dependency ' <<<"$nuspec" || true)
  if [[ -z "$expected_dependency" ]]; then
    [[ -z "$dependencies" ]] || { echo "$package_id unexpectedly has package dependencies." >&2; exit 1; }
  else
    [[ $(wc -l <<<"$dependencies") -eq 1 ]] || { echo "$package_id has unexpected package dependencies." >&2; exit 1; }
    grep -F "id=\"$expected_dependency\"" <<<"$dependencies" >/dev/null
    grep -F '10.0.0' <<<"$dependencies" >/dev/null
  fi
}

verify_package "Katasec.Forge.Conversations.Contracts" "0.13.0" "ForgeMission.Conversations.Contracts"
verify_package "Katasec.Forge.ConversationPresentation" "0.8.0" "ForgeMission.ConversationPresentation" "Microsoft.AspNetCore.Components.Web"
