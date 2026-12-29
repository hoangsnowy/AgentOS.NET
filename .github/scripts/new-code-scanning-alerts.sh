#!/usr/bin/env bash
# The CodeQL alerts a pull request adds: open on its merge ref and not on the branch it goes to. Any severity counts.
# GitHub's own "CodeQL" check passes a pull request whose new alerts are notes and warnings, so they only turned up on main
# after the merge (443 and 444 did).
#
#   GH_TOKEN=… GITHUB_REPOSITORY=owner/repo new-code-scanning-alerts.sh refs/pull/<n>/merge refs/heads/main
#
# Prints them (as annotations in GitHub Actions) and exits 1 when there are any; an alert that is a false positive is dismissed
# on the pull request, with the reason, and the job run again.
set -euo pipefail

pr_ref=${1:?the pull request\'s merge ref} base_ref=${2:?the branch it goes to}
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

# A ref nobody analysed has no alerts either: that must not read as "nothing new". In Actions it has to be this very commit.
analysed=$(gh api "repos/${GITHUB_REPOSITORY:?}/code-scanning/analyses?ref=$pr_ref&tool_name=CodeQL&per_page=1" --jq '.[0].commit_sha // empty' || true)
if [ -z "$analysed" ] || [ "${analysed:0:40}" != "${GITHUB_SHA:-$analysed}" ]; then
  echo "::error title=CodeQL::No CodeQL result for $pr_ref at ${GITHUB_SHA:-this commit} (newest: ${analysed:-none}), so its alerts can't be compared."
  exit 2
fi

# number, rule, severity, file, line, message — one alert per line, sorted by number as text (what comm expects).
alerts() {
  gh api --paginate "repos/${GITHUB_REPOSITORY:?}/code-scanning/alerts?ref=$1&state=open&tool_name=CodeQL&per_page=100" --jq \
    '.[] | [.number, .rule.id, .rule.severity, .most_recent_instance.location.path, .most_recent_instance.location.start_line,
            (.most_recent_instance.message.text | gsub("\\s+"; " "))] | map(tostring) | join("\u001f")' | LC_ALL=C sort
}
alerts "$pr_ref" > "$work/pr"
alerts "$base_ref" > "$work/base"
LC_ALL=C comm -23 <(cut -d $'\x1f' -f 1 "$work/pr" | LC_ALL=C sort -u) <(cut -d $'\x1f' -f 1 "$work/base" | LC_ALL=C sort -u) > "$work/new"

if [ ! -s "$work/new" ]; then
  echo "No new CodeQL alerts ($(wc -l < "$work/pr" | tr -d ' ') open on $pr_ref, all of them on $base_ref too)."
  exit 0
fi
while IFS=$'\x1f' read -r number rule severity path line message; do
  grep -qx "$number" "$work/new" || continue
  echo "::error file=$path,line=$line,title=CodeQL $rule ($severity)::$message (alert $number)"
done < "$work/pr"
echo "This pull request adds $(wc -l < "$work/new" | tr -d ' ') CodeQL alert(s). Fix them before the merge."
exit 1
