#!/usr/bin/env bash
# Offline test for fetch-baseline.sh with a stub `gh`: the newest unexpired default-branch artefact is
# used; other branches, forks, expired artefacts, API errors, a missing or malformed baseline.json and an
# oversize file, an oversize archive, a symlink member, two baseline.json members, a different producing workflow
# and an unreadable workflow all end in a notice with exit 0 and no output path.
set -uo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
script="${here}/../fetch-baseline.sh"
root="$(mktemp -d)"
trap 'rm -rf "${root}"' EXIT
failures=0

mkdir -p "${root}/bin"
cat > "${root}/bin/gh" <<'STUB'
#!/usr/bin/env bash
# gh api [-H header] <endpoint> [--jq expr]: serves fixtures chosen by the test.
for arg in "$@"; do [[ "${arg}" == repos/* ]] && endpoint="${arg}"; done
case "${endpoint}" in
  */actions/artifacts\?*) [[ "${STUB_LIST_FAIL:-}" == "1" ]] && { echo "HTTP 403: Resource not accessible by integration" >&2; exit 1; }; cat "${STUB_LIST}" ;;
  */actions/runs/*) [[ "${STUB_RUN_FAIL:-}" == "1" ]] && { echo "HTTP 404" >&2; exit 1; }; run="${endpoint##*/}"; if [[ "${run}" == "9000" ]]; then echo 11; else echo "${STUB_PRODUCER_WF:-11}"; fi ;;
  */actions/artifacts/*/zip) [[ "${STUB_ZIP_FAIL:-}" == "1" ]] && { echo "HTTP 410" >&2; exit 1; }; id="${endpoint%/zip}"; cat "${STUB_ZIP_DIR}/${id##*/}/a.zip" ;;
  *) echo "unexpected endpoint ${endpoint}" >&2; exit 1 ;;
esac
STUB
chmod +x "${root}/bin/gh"

make_zip() { # make_zip <id> <member-content-file> <member-name>
  mkdir -p "${root}/zips/$1"; local tmp; tmp="$(mktemp -d)"
  cp "$2" "${tmp}/$3"; (cd "${tmp}" && zip -q "${root}/zips/$1/a.zip" "$3"); rm -rf "${tmp}"
}
good_baseline() { printf '{"schemaVersion":"1.0","kind":"eip-baseline","headSha":"%s","fingerprints":["aa","bb"]}\n' "$1" > "$2"; }
artefact() { # artefact <id> <created> <branch> <expired> [head_repo_id] [size_in_bytes]
  printf '{"id":%s,"created_at":"%s","expired":%s,"size_in_bytes":%s,"workflow_run":{"id":8000,"head_branch":"%s","repository_id":7,"head_repository_id":%s}}' "$1" "$2" "$4" "${6:-500}" "$3" "${5:-7}"
}

run() { # run <list-json>  -> sets rc, out in ${root}/out.log, path in ${root}/gh-output
  printf '%s' "$1" > "${root}/list.json"
  rm -rf "${root}/dest" "${root}/gh-output"; : > "${root}/gh-output"
  PATH="${root}/bin:${PATH}" STUB_LIST="${root}/list.json" STUB_ZIP_DIR="${root}/zips" \
    GITHUB_REPOSITORY=acme-co/acme-orders-web GITHUB_RUN_ID=9000 EIP_DEFAULT_BRANCH=main EIP_BASELINE_NAME=eip-baseline \
    EIP_DEST_DIR="${root}/dest" GITHUB_OUTPUT="${root}/gh-output" bash "${script}" > "${root}/out.log" 2>&1
  rc=$?
}
expect_used() { # expect_used <label> <expected headSha>
  if [[ ${rc} -eq 0 ]] && grep -q "^path=${root}/dest/baseline.json$" "${root}/gh-output" \
      && [[ "$(jq -r .headSha "${root}/dest/baseline.json")" == "$2" ]]; then echo "ok   - $1"
  else echo "FAIL - $1 (expected the baseline from $2)"; cat "${root}/out.log"; failures=$((failures + 1)); fi
}
expect_skipped() { # expect_skipped <label>
  if [[ ${rc} -eq 0 && ! -s "${root}/gh-output" && ! -e "${root}/dest/baseline.json" ]] && grep -q "::notice title=EIP baseline not used" "${root}/out.log"; then echo "ok   - $1"
  else echo "FAIL - $1 (expected a notice, exit 0 and no path)"; cat "${root}/out.log"; failures=$((failures + 1)); fi
}

good_baseline sha-old "${root}/b-old.json"; make_zip 101 "${root}/b-old.json" baseline.json
good_baseline sha-new "${root}/b-new.json"; make_zip 102 "${root}/b-new.json" baseline.json
good_baseline sha-feature "${root}/b-feature.json"; make_zip 103 "${root}/b-feature.json" baseline.json
good_baseline sha-fork "${root}/b-fork.json"; make_zip 104 "${root}/b-fork.json" baseline.json
good_baseline sha-expired "${root}/b-expired.json"; make_zip 105 "${root}/b-expired.json" baseline.json

list() { printf '{"total_count":%s,"artifacts":[%s]}' "$#" "$(IFS=,; echo "$*")"; }

# 1. newest default-branch artefact wins over an older one, a newer feature branch, a newer fork branch of the same name and a newer expired one
run "$(list "$(artefact 105 2026-03-05T00:00:00Z main true)" "$(artefact 104 2026-03-04T00:00:00Z main false 9)" \
  "$(artefact 103 2026-03-03T00:00:00Z feature/x false)" "$(artefact 102 2026-03-02T00:00:00Z main false)" "$(artefact 101 2026-03-01T00:00:00Z main false)")"
expect_used "newest unexpired same-repository default-branch artefact is used" sha-new

# 2. nothing from the default branch
run "$(list "$(artefact 103 2026-03-03T00:00:00Z feature/x false)")"
expect_skipped "no default-branch artefact: notice and no baseline"

# 3. empty list
run "$(list)"
expect_skipped "empty artefact list: notice and no baseline"

# 4. list call fails (for example a token without actions: read)
STUB_LIST_FAIL=1 run "$(list "$(artefact 102 2026-03-02T00:00:00Z main false)")"
expect_skipped "list failure: notice and no baseline"
grep -q "baseline-token" "${root}/out.log" || { echo "FAIL - list failure notice does not name baseline-token"; failures=$((failures + 1)); }

# 5. download fails
STUB_ZIP_FAIL=1 run "$(list "$(artefact 102 2026-03-02T00:00:00Z main false)")"
expect_skipped "download failure: notice and no baseline"

# 6. unparseable list
run 'not json'
expect_skipped "unparseable list: notice and no baseline"

# 7. archive without baseline.json
printf 'x' > "${root}/other.txt"; make_zip 106 "${root}/other.txt" findings.json
run "$(list "$(artefact 106 2026-03-06T00:00:00Z main false)")"
expect_skipped "archive without baseline.json: notice and no baseline"

# 8. baseline.json that is not an EIP baseline
printf '{"kind":"something-else","fingerprints":[]}' > "${root}/wrong.json"; make_zip 107 "${root}/wrong.json" baseline.json
run "$(list "$(artefact 107 2026-03-07T00:00:00Z main false)")"
expect_skipped "wrong kind: notice and no baseline"

# 9. baseline.json over 5 MB
python3 -c 'import sys; sys.stdout.write("{\"kind\":\"eip-baseline\",\"fingerprints\":[\"" + "a" * 5300000 + "\"]}")' > "${root}/big.json"; make_zip 108 "${root}/big.json" baseline.json
run "$(list "$(artefact 108 2026-03-08T00:00:00Z main false)")"
expect_skipped "oversize baseline.json: notice and no baseline"

# 10. archive holds a symbolic link named baseline.json
tmp="$(mktemp -d)"; good_baseline sha-link "${tmp}/real.json"; ln -s real.json "${tmp}/baseline.json"
mkdir -p "${root}/zips/109"; (cd "${tmp}" && zip -q -y "${root}/zips/109/a.zip" baseline.json real.json); rm -rf "${tmp}"
run "$(list "$(artefact 109 2026-03-09T00:00:00Z main false)")"
expect_skipped "symlink member: notice and no baseline"

# 11. archive holds two members named baseline.json
mkdir -p "${root}/zips/110"; good_baseline sha-dup "${root}/b-dup.json"
python3 - "${root}/zips/110/a.zip" "${root}/b-dup.json" <<'PY'
import sys, warnings, zipfile
warnings.simplefilter("ignore")
data = open(sys.argv[2], "rb").read()
with zipfile.ZipFile(sys.argv[1], "w") as z:
    z.writestr("baseline.json", data)
    z.writestr("baseline.json", data)
PY
run "$(list "$(artefact 110 2026-03-10T00:00:00Z main false)")"
expect_skipped "two baseline.json members: notice and no baseline"

# 12. headSha with a newline is not logged
mkdir -p "${root}/zips/111"
jq -n '{schemaVersion:"1.0",kind:"eip-baseline",headSha:"abc\n::error::injected",fingerprints:["aa"]}' > "${root}/b-nl.json"; make_zip 111 "${root}/b-nl.json" baseline.json
run "$(list "$(artefact 111 2026-03-11T00:00:00Z main false)")"
if [[ ${rc} -eq 0 ]] && grep -q "^path=" "${root}/gh-output" && ! grep -q "injected" "${root}/out.log" && ! grep -q "headSha" "${root}/out.log"; then echo "ok   - non-hex headSha is not logged"
else echo "FAIL - non-hex headSha is logged or the baseline was refused"; cat "${root}/out.log"; failures=$((failures + 1)); fi

# 13. hex headSha is logged
good_baseline abc1234def "${root}/b-hex.json"; make_zip 112 "${root}/b-hex.json" baseline.json
run "$(list "$(artefact 112 2026-03-12T00:00:00Z main false)")"
expect_used "hex headSha: baseline used" abc1234def
grep -q "headSha abc1234def" "${root}/out.log" || { echo "FAIL - hex headSha not logged"; failures=$((failures + 1)); }

# 14. archive larger than 10 MB compressed is not downloaded
run "$(list "$(artefact 102 2026-03-02T00:00:00Z main false 7 10485761)")"
expect_skipped "oversize size_in_bytes: notice and no baseline"

# 15. artefact from a different workflow
STUB_PRODUCER_WF=12 run "$(list "$(artefact 102 2026-03-02T00:00:00Z main false)")"
expect_skipped "workflow mismatch: notice and no baseline"

# 16. workflow cannot be resolved
STUB_RUN_FAIL=1 run "$(list "$(artefact 102 2026-03-02T00:00:00Z main false)")"
expect_skipped "workflow lookup failure: notice and no baseline"

# 17. artefact list without workflow_run.id
run "$(list "$(artefact 102 2026-03-02T00:00:00Z main false | jq -c 'del(.workflow_run.id)')")"
expect_skipped "missing workflow_run.id: notice and no baseline"

# 18. only major version 1 is read: 1.x is used, any other major or a missing version is not
for version in '"1.9"' '"2.0"' '"0.9"' '"1"' '1' 'null' 'missing'; do
  if [[ "${version}" == missing ]]; then jq -c 'del(.schemaVersion)' "${root}/b-new.json" > "${root}/b-ver.json"
  else jq -c --argjson v "${version}" '.schemaVersion = $v | .headSha = "sha-ver"' "${root}/b-new.json" > "${root}/b-ver.json"; fi
  make_zip 120 "${root}/b-ver.json" baseline.json
  run "$(list "$(artefact 120 2026-03-20T00:00:00Z main false)")"
  if [[ "${version}" == '"1.9"' ]]; then expect_used "schemaVersion 1.9: baseline used" sha-ver
  else expect_skipped "schemaVersion ${version}: notice and no baseline"; fi
done

if [[ ${failures} -gt 0 ]]; then echo "${failures} failure(s)"; exit 1; fi
echo "all fetch-baseline tests passed"
