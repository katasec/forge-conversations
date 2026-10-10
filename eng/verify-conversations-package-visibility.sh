#!/usr/bin/env bash
set -euo pipefail

# Verify the existing Contracts package metadata using an explicit read credential.
if [[ $# != 1 || -z "$1" ]]; then
  echo "Usage: $0 <version>" >&2
  exit 64
fi
: "${GH_TOKEN:?GH_TOKEN is required for package metadata reads}"
: "${GITHUB_REPOSITORY:?GITHUB_REPOSITORY is required}"
: "${GITHUB_REPOSITORY_OWNER:?GITHUB_REPOSITORY_OWNER is required}"
: "${RUNNER_TEMP:?RUNNER_TEMP is required}"

version="$1"
package=Katasec.Forge.Conversations.Contracts
package_endpoint="/orgs/${GITHUB_REPOSITORY_OWNER}/packages/nuget/${package}"
versions_endpoint="${package_endpoint}/versions?per_page=100"
api_error="${RUNNER_TEMP}/${package}-visibility.err"
for attempt in {1..60}; do
  if gh api "${package_endpoint}" > "${RUNNER_TEMP}/${package}.json" 2> "$api_error" \
    && jq -e --arg repository "${GITHUB_REPOSITORY}" '.visibility == "private" and .repository.full_name == $repository' "${RUNNER_TEMP}/${package}.json" > /dev/null \
    && gh api --paginate --slurp "${versions_endpoint}" > "${RUNNER_TEMP}/${package}-versions.json" 2>> "$api_error" \
    && jq -e --arg version "$version" '[.[].[] | select(.name == $version)] | length == 1' "${RUNNER_TEMP}/${package}-versions.json" > /dev/null; then
    echo "Verified ${package} ${version}: private, repository=${GITHUB_REPOSITORY}, exactly one version."
    exit 0
  fi
  if (( attempt == 60 )); then
    echo "${package} ${version} did not become private, repository-associated, and version-visible." >&2
    if gh api "${package_endpoint}" > "${RUNNER_TEMP}/${package}.json" 2>> "$api_error"; then
      jq -r --arg expected_repository "${GITHUB_REPOSITORY}" '"visibility=\(.visibility // "missing") repository=\(.repository.full_name // "missing") expected_repository=\($expected_repository)"' "${RUNNER_TEMP}/${package}.json" >&2
    else
      echo "Package visibility and repository association could not be fetched." >&2
    fi
    if gh api --paginate --slurp "${versions_endpoint}" > "${RUNNER_TEMP}/${package}-versions.json" 2>> "$api_error"; then
      jq -r --arg version "$version" '[.[].[] | select(.name == $version)] | "version_\($version)_count=\(length)"' "${RUNNER_TEMP}/${package}-versions.json" >&2
    else
      echo "Package version count could not be fetched." >&2
    fi
    cat "$api_error" >&2 || true
    exit 1
  fi
  sleep 5
done
