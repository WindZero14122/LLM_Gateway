#!/usr/bin/env bash
set -euo pipefail

repo=WindZero14122/LLM_Gateway
tag=v1.0.0
publish_ref=refs/heads/codex/publish-v1.0.0
if [[ ${GITHUB_ACTIONS:-} != true || ${GITHUB_REPOSITORY:-} != "$repo" || ${GITHUB_REF:-} != "$publish_ref" || ${GITHUB_EVENT_NAME:-} != push ]]; then
  echo 'Use the explicitly scoped release workflow.' >&2
  exit 1
fi
[[ $(git rev-parse HEAD) == "$GITHUB_SHA" ]]
grep -Fq '<ProductVersion>1.0.0</ProductVersion>' Directory.Build.props
grep -Fq '<ProductVersionFourPart>1.0.0.0</ProductVersionFourPart>' Directory.Build.props

# The separate full Windows test workflow must have finished on this exact SHA.
outcome=
for ((attempt=1; attempt<=64; attempt++)); do
  runs=$(gh api --method GET "repos/$repo/actions/workflows/windows-release.yml/runs" -f branch=codex/publish-v1.0.0 -f head_sha="$GITHUB_SHA" -f event=push)
  outcome=$(jq -r --arg sha "$GITHUB_SHA" '[.workflow_runs[] | select(.head_sha == $sha)] | .[0] // {} | if .status == "completed" then .conclusion else "" end' <<<"$runs")
  [[ -z $outcome ]] || break
  sleep 15
done
if [[ $outcome != success ]]; then
  echo 'Full Windows release tests have not passed for the publication commit.' >&2
  exit 1
fi

# Both binaries are built and executed by this run's native Windows jobs.
candidates=(LLMGateway-Setup-1.0.0-x64.exe LLMGateway-Setup-1.0.0-arm64.exe)
for file in "${candidates[@]}"; do test -s "verified/$file"; done
(cd verified && sha256sum "${candidates[@]}" > SHA256SUMS.txt)
files=("${candidates[@]}" SHA256SUMS.txt)

ref=$(mktemp)
err=$(mktemp)
trap 'rm -f -- "$ref" "$err"' EXIT
if gh api "repos/$repo/git/ref/tags/$tag" >"$ref" 2>"$err"; then
  [[ $(jq -r '.object.type' "$ref") == commit && $(jq -r '.object.sha' "$ref") == "$GITHUB_SHA" ]]
else
  if ! grep -Fq 'HTTP 404' "$err"; then cat "$err" >&2; exit 1; fi
  gh api --method POST "repos/$repo/git/refs" -f ref="refs/tags/$tag" -f sha="$GITHUB_SHA" >/dev/null
fi
[[ $(gh api "repos/$repo/git/ref/tags/$tag" --jq '.object.sha') == "$GITHUB_SHA" ]]

get_release() {
  gh api --paginate --method GET "repos/$repo/releases" -f per_page=100 |
    jq -cs --arg tag "$tag" 'flatten | map(select(.tag_name == $tag)) | first // empty'
}

release=$(get_release)
if [[ -z $release ]]; then
  gh release create "$tag" --repo "$repo" --verify-tag --target "$GITHUB_SHA" --draft --title 'LLM Gateway 1.0.0' --notes-file docs/release-notes-1.0.0.md
  release=$(get_release)
fi
if [[ -z $release || $(jq -r '.draft' <<<"$release") != true ]]; then
  echo 'An existing release is not a draft for this exact commit; refusing to modify it.' >&2
  exit 1
fi
release_id=$(jq -r '.id' <<<"$release")
for file in "${files[@]}"; do
  gh release upload "$tag" "verified/$file" --repo "$repo" --clobber
done

# The server-reported SHA and byte count must agree with the tested assets before going public.
asset_verified=false
for ((attempt=1; attempt<=8; attempt++)); do
  info=$(gh api "repos/$repo/releases/$release_id/assets")
  if [[ $(jq 'length' <<<"$info") != ${#files[@]} ]]; then sleep 3; continue; fi
  asset_verified=true
  for file in "${files[@]}"; do
    size=$(stat -c %s "verified/$file")
    digest=$(sha256sum "verified/$file" | cut -d ' ' -f 1)
    if ! jq -e --arg name "$file" --arg digest "sha256:$digest" --argjson size "$size" \
      'any(.[]; .name == $name and .state == "uploaded" and .size == $size and .digest == $digest)' <<<"$info" >/dev/null; then
      asset_verified=false
      break
    fi
  done
  [[ $asset_verified == false ]] || break
  sleep 3
done
if [[ $asset_verified != true ]]; then
  echo 'Asset verification failed; left the release as a draft.' >&2
  exit 1
fi

[[ $(gh api "repos/$repo/git/ref/tags/$tag" --jq '.object.sha') == "$GITHUB_SHA" ]]
gh release edit "$tag" --repo "$repo" --draft=false
published=$(gh api "repos/$repo/releases/$release_id")
jq -e --arg tag "$tag" '.draft == false and .tag_name == $tag' <<<"$published" >/dev/null
jq -r '.html_url' <<<"$published"
