"""Structure test for .github/workflows/release.yml and .github/workflows/eip-release-dry-run.yml.

The release workflow publishes immutable releases, so its shape is pinned here. The test reads the files as text (no YAML parser is needed)
and fails when:
  - a release starts from anything but a pushed v* tag or a manual run,
  - the permissions grow (the workflow grants none; the build job may sign and attest; only the upload job writes contents),
  - the build does not go through .github/scripts/build-release.sh with the version taken from the tag (the leading v stripped),
  - the steps are out of order (validate, checkout, build, notes, attest, upload; then draft with assets, then publish),
  - a tag with a suffix is not published as a pre-release, or the notes do not come from CHANGELOG.md with generated notes as the fallback,
  - an action is not pinned to a full commit SHA, or an expression is written inside a run script,
and, for the dry run, when it can publish, attest, upload or write anything, or when it does not build with the same script as the release.
"""

import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
RELEASE = ROOT / ".github" / "workflows" / "release.yml"
DRY_RUN = ROOT / ".github" / "workflows" / "eip-release-dry-run.yml"
CI = ROOT / ".github" / "workflows" / "ci.yml"
BUILD_SCRIPT = ".github/scripts/build-release.sh"


def code_lines(path):
    """The lines of the file without comment lines."""
    return [line for line in path.read_text(encoding="utf-8").splitlines() if not line.lstrip().startswith("#")]


def run_script_lines(lines):
    """The lines of every `run:` value, whether on the same line or in a block."""
    found = []
    i = 0
    while i < len(lines):
        match = re.match(r"^(\s*)(?:- )?run:\s*(.*)$", lines[i])
        if not match:
            i += 1
            continue
        indent = len(match.group(1))
        rest = match.group(2).strip()
        if rest and rest not in ("|", ">", "|-", ">-"):
            found.append(rest)
            i += 1
            continue
        i += 1
        while i < len(lines) and (not lines[i].strip() or len(lines[i]) - len(lines[i].lstrip()) > indent):
            found.append(lines[i])
            i += 1
    return found


def job_block(text, name):
    """The text of one job: from its `  name:` line to the next job or the end."""
    match = re.search(r"^  %s:\n((?:(?:    .*)?\n)+)" % re.escape(name), text, re.M)
    assert match, f"no job {name}"
    return match.group(1)


def step_names(block):
    return re.findall(r"^      - name: (.*)$", block, re.M)


def index_of(names, fragment):
    for i, name in enumerate(names):
        if fragment in name:
            return i
    raise AssertionError(f"no step named like {fragment!r} in {names}")


def permissions_of(block):
    match = re.search(r"^    permissions:\n((?:      .*\n)+)", block, re.M)
    assert match, "job has no permissions block"
    return dict(re.findall(r"^      ([a-z-]+): (\w+)", match.group(1), re.M))


class ReleaseWorkflowTests(unittest.TestCase):
    def setUp(self):
        self.lines = code_lines(RELEASE)
        self.text = "\n".join(self.lines) + "\n"
        self.build = job_block(self.text, "build")
        self.upload = job_block(self.text, "upload")

    def test_triggers_are_a_version_tag_push_and_a_manual_run(self):
        match = re.search(r"^on:\n((?:[ \t]+.*\n|\n)+)", self.text, re.M)
        self.assertIsNotNone(match, "no on: block")
        triggers = re.findall(r"^  ([a-z_]+):", match.group(1), re.M)
        self.assertEqual(triggers, ["push", "workflow_dispatch"])
        self.assertRegex(match.group(1), r'tags: \["v\*"\]')
        self.assertNotIn("branches", match.group(1))

    def test_permissions_are_minimal(self):
        self.assertRegex(self.text, r"(?m)^permissions: \{\}$")
        self.assertEqual(permissions_of(self.build), {"contents": "read", "id-token": "write", "attestations": "write"})
        self.assertEqual(permissions_of(self.upload), {"contents": "write"})

    def test_actions_are_pinned_and_run_scripts_hold_no_expression(self):
        for line in self.lines:
            match = re.search(r"\buses:\s*(\S+)", line)
            if match:
                self.assertRegex(match.group(1), r"@[0-9a-f]{40}$", line)
        for line in run_script_lines(self.lines):
            self.assertNotIn("${{", line)

    def test_the_build_job_runs_in_order(self):
        names = step_names(self.build)
        order = [
            index_of(names, "Validate release tag"),
            index_of(names, "Checkout tag"),
            index_of(names, "Check the checkout is the tag commit"),
            index_of(names, "Setup .NET"),
            index_of(names, "Publish self-contained single-file Review Host"),
            index_of(names, "Extract release notes"),
            index_of(names, "Smoke-test the built binary"),
            index_of(names, "Generate build provenance"),
            index_of(names, "Upload build output"),
        ]
        self.assertEqual(order, sorted(order), names)
        self.assertEqual(len(set(order)), len(order))

    def test_the_build_uses_the_shared_script_with_the_version_from_the_tag(self):
        scripts = "\n".join(run_script_lines(self.build.splitlines()))
        self.assertIn(f'bash {BUILD_SCRIPT} "${{TAG#v}}" dist', scripts)
        self.assertNotIn("dotnet publish", scripts)
        self.assertIn("EIP_SOURCE_COMMIT: ${{ github.sha }}", self.build)
        self.assertIn("TAG: ${{ steps.tag.outputs.tag }}", self.build)

    def test_the_binary_is_smoke_tested_before_it_is_attested(self):
        scripts = "\n".join(run_script_lines(self.build.splitlines()))
        self.assertIn('bash .github/scripts/fetch-review-host.sh', scripts)
        self.assertIn('bash .github/scripts/check-release-binary.sh "${EIP_DEST_DIR}/ReviewHost" "${TAG#v}"', scripts)
        self.assertIn('EIP_VERIFY_ATTESTATION: "false"', self.build)

    def test_the_attestation_covers_the_archive_only(self):
        self.assertRegex(self.build, r"subject-path: dist/eip-review-host-linux-x64\.tar\.gz\n")

    def test_the_tag_check_binds_the_run_to_the_tag_ref(self):
        self.assertIn('GITHUB_REF}" != "refs/tags/${tag}"', self.build)
        self.assertRegex(self.build, r"\^v\[0-9\]\+\\\.\[0-9\]\+\\\.\[0-9\]\+\(-\[0-9A-Za-z\.\]\+\)\?\$")

    def test_a_tag_with_a_suffix_is_a_prerelease(self):
        self.assertIn('[[ "${tag}" == *-* ]]', self.build)
        self.assertIn('echo "prerelease=true" >> "${GITHUB_OUTPUT}"', self.build)
        self.assertIn('echo "prerelease=false" >> "${GITHUB_OUTPUT}"', self.build)
        self.assertIn("prerelease: ${{ steps.tag.outputs.prerelease }}", self.build)
        self.assertIn("PRERELEASE: ${{ needs.build.outputs.prerelease }}", self.upload)
        self.assertIn("prerelease_args=(--prerelease)", self.upload)
        # The create call passes the flag and the publish call sets it explicitly, so a reused draft ends up right too.
        self.assertRegex(self.upload, r'gh release create .*"\$\{prerelease_args\[@\]\}"')
        self.assertIn('gh release edit "${TAG}" --draft=false --prerelease="${PRERELEASE}"', self.upload)

    def test_notes_come_from_the_changelog_with_generated_notes_as_the_fallback(self):
        build_scripts = "\n".join(run_script_lines(self.build.splitlines()))
        self.assertIn('bash .github/scripts/extract-release-notes.sh CHANGELOG.md "${TAG#v}" dist/release-notes.md "${GITHUB_SERVER_URL}/${GITHUB_REPOSITORY}/blob/${TAG}"', build_scripts)
        self.assertIn("notes_args=(--notes-file dist/release-notes.md)", self.upload)
        self.assertIn("notes_args=(--generate-notes)", self.upload)
        self.assertRegex(self.upload, r'gh release create .*"\$\{notes_args\[@\]\}"')
        # Only the two archive files are release assets; the notes file is not.
        self.assertIn("assets=(dist/eip-review-host-linux-x64.tar.gz dist/eip-review-host-linux-x64.tar.gz.sha256)", self.upload)

    def test_assets_attach_to_a_draft_before_it_is_published(self):
        script = "\n".join(run_script_lines(self.upload.splitlines()))
        create = script.index("gh release create")
        publish = script.index("--draft=false")
        self.assertLess(create, publish)
        self.assertRegex(script, r'gh release create "\$\{TAG\}" "\$\{assets\[@\]\}" --draft --verify-tag')
        self.assertIn('gh release upload "${TAG}" "${assets[@]}" --clobber', script)
        self.assertLess(script.index("gh release upload"), publish)
        # A release that is already published is refused, not changed.
        self.assertIn('if [[ "${state}" != "true" ]]; then', script)
        self.assertEqual(script.count("--draft=false"), 1)
        self.assertEqual(script.count("--draft "), 1)

    def test_the_upload_job_downloads_the_build_output_first(self):
        names = step_names(self.upload)
        self.assertLess(index_of(names, "Download build output"), index_of(names, "Create or reuse the draft release"))


class DryRunWorkflowTests(unittest.TestCase):
    def setUp(self):
        self.lines = code_lines(DRY_RUN)
        self.text = "\n".join(self.lines) + "\n"

    def test_triggers_are_a_path_filtered_pull_request_and_a_manual_run(self):
        match = re.search(r"^on:\n((?:[ \t]+.*\n|\n)+)", self.text, re.M)
        self.assertIsNotNone(match, "no on: block")
        triggers = re.findall(r"^  ([a-z_]+):", match.group(1), re.M)
        self.assertEqual(triggers, ["pull_request", "workflow_dispatch"])
        paths = re.findall(r'^      - "([^"]+)"$', match.group(1), re.M)
        for needed in (".github/workflows/release.yml", BUILD_SCRIPT, ".github/scripts/fetch-review-host.sh", "review-host/**"):
            self.assertIn(needed, paths)

    def test_it_can_only_read(self):
        self.assertRegex(self.text, r"(?m)^permissions:\n  contents: read\n")
        for forbidden in ("contents: write", "id-token", "attestations", "gh release", "gh api", "attest-build-provenance", "upload-artifact", "git push", "git tag", "secrets."):
            self.assertNotIn(forbidden, self.text)

    def test_actions_are_pinned_and_run_scripts_hold_no_expression(self):
        for line in self.lines:
            match = re.search(r"\buses:\s*(\S+)", line)
            if match:
                self.assertRegex(match.group(1), r"@[0-9a-f]{40}$", line)
        for line in run_script_lines(self.lines):
            self.assertNotIn("${{", line)

    def test_it_builds_with_the_release_script_then_extracts_then_runs_the_binary(self):
        script = "\n".join(run_script_lines(self.lines))
        build = script.index(f"bash {BUILD_SCRIPT}")
        extract = script.index("bash .github/scripts/fetch-review-host.sh")
        check = script.index("bash .github/scripts/check-release-binary.sh")
        self.assertLess(build, extract)
        self.assertLess(extract, check)
        self.assertNotIn("dotnet publish", script)
        self.assertIn("EIP_VERIFY_ATTESTATION: \"false\"", self.text)
        self.assertIn(f"bash {BUILD_SCRIPT}", "\n".join(run_script_lines(code_lines(RELEASE))))

    def test_the_dummy_version_is_a_valid_suffixed_version_used_throughout(self):
        self.assertEqual(set(re.findall(r"DRY_RUN_VERSION: (\S+)", self.text)), {"1.2.0-dryrun"})
        self.assertIn("EIP_VERSION: v1.2.0-dryrun", self.text)


class CiWiringTests(unittest.TestCase):
    def test_the_release_script_tests_run_in_ci(self):
        text = CI.read_text(encoding="utf-8")
        for name in ("test-build-release.sh", "test-extract-release-notes.sh", "test-check-release-binary.sh", "test_release_workflow.py"):
            self.assertIn(name, text)


if __name__ == "__main__":
    unittest.main()
