#!/usr/bin/env python3
"""Live verification checks for eip-live-verify.yml.

Each subcommand runs the checks of one job of the workflow against the repository itself, writes one record per
capability (<results dir>/<id>.json) and exits 1 when a check failed. The summary subcommand merges the records of
all jobs into a Markdown table and a JSON file.

Subcommands:
  release        download a release for linux-x64 and linux-arm64, check checksums, provenance and SBOM attestation of
                 both, and run --version of the binary of the runner's own architecture
  reports        run the trend report and delivery metrics scripts against the repository and check what they write
  code-scanning  read the Code Scanning analyses and look for an upload by EIP
  pr-artefacts   read the setup status artefact and the caller banner of the latest self-test pull request run
  summary        merge the records and write live-verify.md and live-verify.json

Every value comes from the environment (EIP_LV_*, GITHUB_*, RUNNER_TEMP, GH_TOKEN); nothing reads a secret and no
check writes to the repository. A record has a result: pass, fail, unavailable (the repository has nothing to check
yet, so the row stays "not verified"), skipped (not selected) or needs-owner-sandbox (needs write access, a secret, a
fork or a sandbox).
"""
import base64
import datetime
import hashlib
import io
import json
import os
import platform
import re
import subprocess
import sys
import tempfile
import zipfile
from pathlib import Path

SCHEMA_VERSION = "1.0"
HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent

TAG_PATTERN = re.compile(r"^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?\Z")
REPO_PATTERN = re.compile(r"^[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}\Z")
PREFIX_PATTERN = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\Z")
SHA40 = re.compile(r"^[0-9a-f]{40}\Z")
SEMVER_1X = re.compile(r"^1\.[0-9]+\Z")

# runner architecture (RUNNER_ARCH), runtime identifier of the release assets, suffix of the record ids of that architecture
ARCHES = (("X64", "linux-x64", ""), ("ARM64", "linux-arm64", "-arm64"))
MACHINE_ARCH = {"x86_64": "X64", "amd64": "X64", "aarch64": "ARM64", "arm64": "ARM64"}


def archive_of(rid):
    return "eip-review-host-{}.tar.gz".format(rid)


def sbom_of(rid):
    return "eip-review-host-{}.cdx.json".format(rid)


ARCHIVE = archive_of("linux-x64")
SBOM = sbom_of("linux-x64")
SBOM_PREDICATE_TYPE = "https://cyclonedx.org/bom"
SELF_TEST_WORKFLOW = "eip-self-test.yml"
SELF_TEST_PREFIX = "eip-self-test"
SETUP_STATUS_ROWS = {"code-scanning", "policy-file", "policy-source", "baseline", "ai-review", "org-policy", "eip-version"}
SETUP_STATUS_STATES = {"ok", "attention", "not-used"}
COMMENT_MARKER = "<!-- REVIEW_HOST_REPORT -->"
BANNER_PHRASES = ("changes the workflow that runs EIP", "changes files that run or configure EIP")
CALLER_PATH_PATTERN = re.compile(r"^(\.github/workflows/|\.github/eip/)")
SELF_TEST_POLICY = ".github/eip-self-test/policy.yml"
SARIF_TOOL = "EIP"
MAX_PAGES = 30
MAX_ZIP_MEMBER = 1_000_000
ZIP_CAP = 2 * 1024 * 1024

PASS, FAIL, UNAVAILABLE, SKIPPED, SANDBOX = "pass", "fail", "unavailable", "skipped", "needs-owner-sandbox"
RESULTS = (PASS, FAIL, UNAVAILABLE, SKIPPED, SANDBOX)

# id, group, capability, row of docs/verification-status.md
CHECKS = [
    ("release-download", "release", "Release download, checksum and build provenance (fetch-review-host.sh)",
     "Release download, checksum and attestation (`fetch-review-host.sh`)"),
    ("release-download-arm64", "release", "Release download, checksum and build provenance of the linux-arm64 archive (fetch-review-host.sh)",
     "Release download, checksum and attestation (`fetch-review-host.sh`)"),
    ("release-sbom-attestation", "release", "Release SBOM asset, checksum and attestation (predicate equals the asset)",
     "Release SBOM attestation, digest checks and assets (`attest` and `upload` jobs of `release.yml`)"),
    ("release-sbom-attestation-arm64", "release",
     "Release linux-arm64 SBOM asset, checksum and attestation (predicate equals the asset)",
     "Release SBOM attestation, digest checks and assets (`attest` and `upload` jobs of `release.yml`)"),
    ("release-binary-version", "release", "Release binary of the runner's architecture runs on a hosted runner (--version)",
     "Release download, checksum and attestation (`fetch-review-host.sh`)"),
    ("trend-report-scripts", "reports", "Trend report scripts against this repository (artefact API, schema 1.x)",
     "Trend report workflow (`eip-trend-report.yml`)"),
    ("delivery-metrics-scripts", "reports", "Delivery metrics scripts against this repository (REST reads, schema 1.x)",
     "Delivery metrics workflow (`eip-delivery-metrics.yml`)"),
    ("code-scanning-upload", "code-scanning", "Code Scanning holds an analysis uploaded by EIP",
     "Reusable workflow"),
    ("setup-status-artefact", "pr-artefacts", "Setup status artefact of the latest self-test pull request run",
     "Setup status block (`build-setup-status.py`)"),
    ("caller-banner-comment", "pr-artefacts", "Caller workflow banner in the sticky comment matches the changed files",
     "Caller workflow change notice (`caller-workflow-changed`)"),
]
GROUPS = ("release", "reports", "code-scanning", "pr-artefacts")

# Capabilities that need write access, a secret, a sandbox repository or a fork. Listed, never run.
SANDBOX_ROWS = [
    ("sandbox-composite-release-mode", "Composite action, release mode (eip-version)",
     "Composite action, release mode (`eip-version`)", "Runs as a step of a consumer pull request run."),
    ("sandbox-baseline", "Baseline publish and use", "Baseline publish and use (`publish-baseline`, `use-baseline`)",
     "Publishing writes an artefact on the default branch."),
    ("sandbox-suggestions", "Fix suggestions as review comments",
     "Fix suggestions as review comments (`post-suggestions.py`)", "Needs a throwaway pull request and pull-requests: write."),
    ("sandbox-outcome-recording", "Outcome recording workflow", "Outcome recording workflow (`eip-record-pr-outcome.yml`)",
     "Needs a closed pull request of a test repository."),
    ("sandbox-org-policy-private", "Organisation policy from a private repository and the rollout kit",
     "Organisation policy from a private repository (`org-policy-token`) and the rollout kit", "Needs a private repository and a token."),
    ("sandbox-fork-comment", "Fork pull request comment", "Fork pull request comment (`eip-publish-fork-comment.yml`, `publish-fork-comment.py`)",
     "Needs a pull request from a fork."),
    ("sandbox-merge-queue", "Merge queue (merge_group)", "Merge queue (`merge_group`)", "Needs a repository with a merge queue."),
    ("sandbox-shallow-private", "Shallow checkout on private repositories", "Shallow checkout on private repositories",
     "Needs a private repository."),
    ("sandbox-self-hosted", "Reusable workflow on self-hosted runners", "Reusable workflow on self-hosted runners (`runs-on`)",
     "Needs a self-hosted runner."),
    ("sandbox-ai-providers", "AI providers and AI review quality", "AI provider rows and AI review quality",
     "Needs provider keys (the ai-eval environment)."),
    ("sandbox-azure-devops", "Azure DevOps read and write sides", "Azure DevOps read side and write side",
     "Needs an Azure DevOps organisation and a token."),
    ("sandbox-issues-workitems", "GitHub issues from findings and the work items workflow",
     "GitHub issues from findings and the findings to issues and work items workflow", "Writes issues."),
    ("sandbox-ghes", "GitHub Enterprise Server", "GitHub Enterprise Server", "Needs a GitHub Enterprise Server instance."),
]

_CONTROL = re.compile(r"[\x00-\x1f\x7f\u200b-\u200f\u202a-\u202e\u2066-\u2069\ufeff]")


def plain(text, limit=300):
    """One line of text without control or bidirectional characters. Used for the log and the JSON, where entities would show."""
    text = _CONTROL.sub(" ", str(text))
    return re.sub(r"\s+", " ", text).strip()[:limit]


def clean(text, limit=300):
    """One line of text that is safe in a Markdown table cell. Only the Markdown rendering applies it."""
    text = plain(text, limit)
    for char, entity in (("&", "&amp;"), ("<", "&lt;"), (">", "&gt;"), ("|", "&#124;"), ("`", "&#96;"), ("[", "&#91;"),
                         ("]", "&#93;"), ("@", "&#64;"), ("\\", "&#92;")):
        text = text.replace(char, entity)
    return text


def github_url(value):
    """The value when it is an https URL on github.com, otherwise an empty string."""
    return value if isinstance(value, str) and re.match(r"^https://github\.com/[A-Za-z0-9._/#?=&%~:+-]{1,300}$", value) else ""


# ---------------------------------------------------------------- records

def results_dir(env):
    base = env.get("EIP_LV_RESULTS") or os.path.join(env.get("RUNNER_TEMP") or tempfile.gettempdir(), "eip-live-verify", "results")
    os.makedirs(base, exist_ok=True)
    return base


def write_record(env, check_id, result, detail, evidence_url=""):
    if result not in (PASS, FAIL, UNAVAILABLE):
        raise ValueError("unexpected result " + str(result))
    known = {c[0] for c in CHECKS}
    if check_id not in known:
        raise ValueError("unknown check " + str(check_id))
    record = {"id": check_id, "result": result, "detail": plain(detail, 400), "evidenceUrl": github_url(evidence_url)}
    with open(os.path.join(results_dir(env), check_id + ".json"), "w", encoding="utf-8") as handle:
        json.dump(record, handle, indent=2, sort_keys=True)
        handle.write("\n")
    print("{}: {} - {}".format(check_id, result, record["detail"]))
    return record


def workflow_command_data(text):
    """GitHub's workflow-command encoding of a message: percent, carriage return and line feed."""
    return str(text).replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")


def notice(level, text):
    print("::{} title=EIP live verify::{}".format(level, workflow_command_data(plain(text, 200))))


# ---------------------------------------------------------------- gh

class GhError(Exception):
    """A gh failure. status is the HTTP status when the message names one (for example "HTTP 404"), otherwise 0."""

    def __init__(self, message=""):
        super().__init__(message)
        found = re.search(r"\bHTTP (\d{3})\b", str(message))
        self.status = int(found.group(1)) if found else 0

    @property
    def absent(self):
        """True for 403 and 404: the thing is not there, or not readable (feature off)."""
        return self.status in (403, 404)


def run_gh(args, env=None, binary=False):
    """Run gh and return stdout (text, or bytes when binary). Raises GhError with a short reason."""
    try:
        done = subprocess.run(["gh"] + list(args), capture_output=True, check=False, timeout=180, env=env or gh_env())
    except (OSError, subprocess.SubprocessError) as error:
        raise GhError("gh could not run: " + type(error).__name__)
    if done.returncode != 0:
        message = done.stderr.decode("utf-8", "replace").strip().splitlines()
        raise GhError((message[-1] if message else "gh exited with status {}".format(done.returncode))[:200])
    return done.stdout if binary else done.stdout.decode("utf-8", "replace")


def gh_env():
    return {k: v for k, v in os.environ.items() if k in ("PATH", "HOME", "GH_TOKEN", "GITHUB_TOKEN", "GH_HOST", "RUNNER_TEMP", "LANG")}


def gh_json(args):
    text = run_gh(args)
    try:
        return json.loads(text)
    except ValueError:
        raise GhError("the API reply is not JSON")


def gh_pages(path):
    """All items of a list endpoint, page by page (per_page=100), at most MAX_PAGES pages."""
    items = []
    for page in range(1, MAX_PAGES + 1):
        sep = "&" if "?" in path else "?"
        data = gh_json(["api", "{}{}per_page=100&page={}".format(path, sep, page)])
        if not isinstance(data, list):
            raise GhError("the API reply is not a list")
        items.extend(data)
        if len(data) < 100:
            break
    return items


def guarded(ids):
    """Wrap a check so that an unexpected exception becomes a recorded failure with its reason instead of a traceback."""
    def wrap(function):
        def run(env):
            try:
                return function(env)
            except SystemExit as error:
                reason = str(error.code) if error.code not in (None, 0) else "invalid input"
            except Exception as error:  # noqa: BLE001 - every failure must end as a record
                reason = "{}: {}".format(type(error).__name__, error)
            existing = os.path.join(results_dir(env), "{}.json")
            for check_id in ids:
                if not os.path.exists(existing.format(check_id)):
                    write_record(env, check_id, FAIL, "the check stopped: " + reason)
            return 1
        run.__name__ = function.__name__
        return run
    return wrap


def repository(env):
    repo = env.get("GITHUB_REPOSITORY", "")
    if not REPO_PATTERN.match(repo):
        raise SystemExit("GITHUB_REPOSITORY must look like <owner>/<repo>")
    return repo


def run_url(env):
    server = env.get("GITHUB_SERVER_URL", "https://github.com")
    run_id = env.get("GITHUB_RUN_ID", "")
    if server != "https://github.com" or not re.match(r"^[0-9]{1,20}$", run_id):
        return ""
    return "{}/{}/actions/runs/{}".format(server, repository(env), run_id)


# ---------------------------------------------------------------- release

def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=False)


def statements_of(verify_output):
    """The in-toto statements in the JSON that `gh attestation verify --format json` prints."""
    data = json.loads(verify_output)
    if isinstance(data, dict):
        data = [data]
    statements = []
    for entry in data if isinstance(data, list) else []:
        if not isinstance(entry, dict):
            continue
        result = entry.get("verificationResult")
        statement = result.get("statement") if isinstance(result, dict) else None
        if not isinstance(statement, dict):
            bundle = entry.get("attestation", {}).get("bundle", {}) if isinstance(entry.get("attestation"), dict) else {}
            payload = (bundle.get("dsseEnvelope") or {}).get("payload") if isinstance(bundle, dict) else None
            if isinstance(payload, str):
                try:
                    statement = json.loads(base64.b64decode(payload))
                except ValueError:
                    statement = None
        if isinstance(statement, dict):
            statements.append(statement)
    return statements


def compare_sbom(verify_output, sbom_bytes, archive_sha256):
    """(ok, message): an attested statement of the SBOM predicate type names the archive digest and carries the asset as its predicate."""
    try:
        statements = statements_of(verify_output)
        sbom = json.loads(sbom_bytes)
    except ValueError:
        return False, "the attestation output or the SBOM asset is not JSON"
    typed = [s for s in statements if s.get("predicateType") == SBOM_PREDICATE_TYPE]
    if not typed:
        return False, "no attestation of predicate type {} was returned".format(SBOM_PREDICATE_TYPE)
    for statement in typed:
        digests = [str((s.get("digest") or {}).get("sha256", "")).lower() for s in (statement.get("subject") if isinstance(statement.get("subject"), list) else []) if isinstance(s, dict)]
        if archive_sha256 in digests and canonical(statement.get("predicate")) == canonical(sbom):
            components = len(sbom.get("components", [])) if isinstance(sbom, dict) else 0
            return True, "the attested predicate equals the SBOM asset ({} components) and names the archive digest".format(components)
    return False, "no attested SBOM statement matches both the archive digest and the SBOM asset"


def parse_checksum_file(text):
    first = text.split()[0].lower() if text.split() else ""
    return first if re.match(r"^[0-9a-f]{64}$", first) else ""


def sha256_of(path):
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        for block in iter(lambda: handle.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def resolve_tag(repo, requested):
    """(tag, explicit). An empty request takes the newest published release, a pre-release included."""
    if requested:
        return requested, True
    releases = gh_json(["api", "repos/{}/releases?per_page=10".format(repo)])
    for release in releases if isinstance(releases, list) else []:
        if isinstance(release, dict) and not release.get("draft") and release.get("tag_name"):
            return str(release["tag_name"]), False
    return "", False


def runner_arch(env):
    """RUNNER_ARCH of the environment; when it is unset, the architecture of the machine. Empty when neither is known."""
    value = (env.get("RUNNER_ARCH") or "").strip()
    return value or MACHINE_ARCH.get(platform.machine().lower(), "")


def fetch_script(env_values):
    """Run fetch-review-host.sh; returns (returncode, last output line)."""
    done = subprocess.run(["bash", str(HERE / "fetch-review-host.sh")], capture_output=True, check=False, timeout=300,
                          env={**gh_env(), **env_values})
    lines = (done.stdout + done.stderr).decode("utf-8", "replace").strip().splitlines()
    errors = [line for line in lines if line.startswith("::error")]
    return done.returncode, (errors or lines or [""])[-1]


def version_of(binary):
    done = subprocess.run([binary, "--version"], capture_output=True, check=False, timeout=60,
                          env={"PATH": os.environ.get("PATH", "")})
    return done.returncode, done.stdout.decode("utf-8", "replace").strip()


def release_mark_all(env, ids, result, detail, url=""):
    for check_id in ids:
        write_record(env, check_id, result, detail, url)


@guarded(["release-download", "release-download-arm64", "release-sbom-attestation", "release-sbom-attestation-arm64",
          "release-binary-version"])
def release_check(env):
    repo = repository(env)
    ids = [c[0] for c in CHECKS if c[1] == "release"]
    requested = (env.get("EIP_LV_TAG") or "").strip()
    if requested and not TAG_PATTERN.match(requested):
        release_mark_all(env, ids, FAIL, "the tag input must look like v1.2.3 or v1.2.3-rc.1")
        return 1
    try:
        tag, explicit = resolve_tag(repo, requested)
    except GhError as error:
        release_mark_all(env, ids, FAIL, "the release list could not be read: " + str(error))
        return 1
    if not tag:
        release_mark_all(env, ids, UNAVAILABLE, "the repository has no published release yet")
        return 0
    if not TAG_PATTERN.match(tag):
        release_mark_all(env, ids, FAIL, "the newest release tag does not look like a version tag")
        return 1
    try:
        release = gh_json(["api", "repos/{}/releases/tags/{}".format(repo, tag)])
    except GhError as error:
        missing = error.status == 404 and not explicit
        release_mark_all(env, ids, UNAVAILABLE if missing else FAIL, "release {} could not be read: {}".format(tag, error))
        return 0 if missing else 1
    if not isinstance(release, dict):
        release_mark_all(env, ids, FAIL, "the release reply for {} is not an object".format(tag))
        return 1
    url = github_url(release.get("html_url", ""))
    assets = {a.get("name") for a in release.get("assets", []) if isinstance(a, dict)}
    if ARCHIVE not in assets or ARCHIVE + ".sha256" not in assets:
        release_mark_all(env, ids, UNAVAILABLE, "release {} has no binary assets ({} and its checksum)".format(tag, ARCHIVE), url)
        return 0
    try:
        commit_doc = gh_json(["api", "repos/{}/commits/{}".format(repo, tag)])
        commit = str(commit_doc.get("sha", "")).lower() if isinstance(commit_doc, dict) else ""
    except GhError as error:
        release_mark_all(env, ids, FAIL, "the commit of {} could not be read: {}".format(tag, error), url)
        return 1
    if not SHA40.match(commit):
        release_mark_all(env, ids, FAIL, "the commit of {} is not a full SHA".format(tag), url)
        return 1

    present = [a for a in ARCHES if archive_of(a[1]) in assets and archive_of(a[1]) + ".sha256" in assets]
    for _, rid, suffix in ARCHES:
        if not any(a[1] == rid for a in present):
            write_record(env, "release-download" + suffix, UNAVAILABLE,
                         "release {} has no {} binary assets ({} and its checksum)".format(tag, rid, archive_of(rid)), url)
            write_record(env, "release-sbom-attestation" + suffix, UNAVAILABLE, "release {} has no {} assets".format(tag, rid), url)

    failed = False
    with tempfile.TemporaryDirectory() as work:
        download = os.path.join(work, "assets")
        args = ["release", "download", tag, "--repo", repo, "--dir", download]
        for _, rid, _ in present:
            names = [archive_of(rid), archive_of(rid) + ".sha256"]
            if sbom_of(rid) in assets and sbom_of(rid) + ".sha256" in assets:
                names += [sbom_of(rid), sbom_of(rid) + ".sha256"]
            for pattern in names:
                args += ["--pattern", pattern]
        try:
            run_gh(args)
        except GhError as error:
            release_mark_all(env, ids, FAIL, "the assets of {} could not be downloaded: {}".format(tag, error), url)
            return 1
        if not os.path.isfile(os.path.join(download, ARCHIVE)):
            release_mark_all(env, ids, FAIL, "the download of {} did not produce {}".format(tag, ARCHIVE), url)
            return 1

        extracted = {}
        for arch, rid, suffix in present:
            archive_path = os.path.join(download, archive_of(rid))
            if not os.path.isfile(archive_path):
                failed = True
                write_record(env, "release-download" + suffix, FAIL, "the download of {} did not produce {}".format(tag, archive_of(rid)), url)
                write_record(env, "release-sbom-attestation" + suffix, FAIL, "the download of {} did not produce {}".format(tag, archive_of(rid)), url)
                continue
            archive_sha = sha256_of(archive_path)
            binary_dir = os.path.join(work, "bin-" + rid)

            # 1. fetch-review-host.sh: the script adopters run (download, checksum, provenance, archive shape, extraction).
            # It chooses the asset by RUNNER_ARCH, so each pass sets the architecture of the asset it checks.
            try:
                code, last = fetch_script({"EIP_VERSION": tag, "EIP_REPOSITORY": repo, "EIP_SIGNER_REPOSITORY": repo,
                                           "EIP_EXPECTED_COMMIT": commit, "EIP_DEST_DIR": binary_dir, "RUNNER_ARCH": arch})
            except (OSError, subprocess.SubprocessError) as error:
                code, last = 1, "the script could not run: " + type(error).__name__
            if code == 0:
                write_record(env, "release-download" + suffix, PASS,
                             "{}: fetch-review-host.sh downloaded {}, matched sha256 {}, verified the build provenance "
                             "for commit {} and extracted ReviewHost".format(tag, archive_of(rid), archive_sha[:12], commit[:12]), url)
            else:
                failed = True
                write_record(env, "release-download" + suffix, FAIL, "{}: fetch-review-host.sh failed for {}: {}".format(tag, rid, last), url)
            extracted[arch] = (code, binary_dir)

            # 2. SBOM: asset, checksum, attestation, predicate equals the asset.
            if sbom_of(rid) not in assets or sbom_of(rid) + ".sha256" not in assets:
                write_record(env, "release-sbom-attestation" + suffix, UNAVAILABLE, "release {} has no {} SBOM asset".format(tag, rid), url)
            else:
                failed |= not sbom_check(env, repo, tag, commit, download, archive_path, archive_sha, url, rid,
                                         "release-sbom-attestation" + suffix)

        # 3. The binary of the runner's own architecture runs and reports the tag and the commit. The other
        # architecture's binary cannot execute here, so its archive is checked by the records above only.
        native = runner_arch(env)
        code, binary_dir = extracted.get(native, (1, ""))
        binary = os.path.join(binary_dir, "ReviewHost")
        if code != 0 or not os.path.isfile(binary):
            write_record(env, "release-binary-version", UNAVAILABLE,
                         "the binary of the runner architecture ({}) was not extracted, so it did not run".format(native or "unknown"), url)
        else:
            expected = "EIP Review Host {}+{}".format(tag[1:], commit[:12])
            try:
                rc, printed = version_of(binary)
            except (OSError, subprocess.SubprocessError) as error:
                rc, printed = 1, "the binary could not run: " + type(error).__name__
            if rc == 0 and printed == expected:
                write_record(env, "release-binary-version", PASS, "{}: --version printed '{}'".format(native, printed), url)
            else:
                failed = True
                write_record(env, "release-binary-version", FAIL, "{}: --version printed '{}', expected '{}'".format(native, printed, expected), url)
    return 1 if failed else 0


def sbom_check(env, repo, tag, commit, download, archive_path, archive_sha, url, rid="linux-x64", record_id="release-sbom-attestation"):
    sbom_path = os.path.join(download, sbom_of(rid))
    try:
        expected = parse_checksum_file(Path(sbom_path + ".sha256").read_text(encoding="utf-8", errors="replace"))
    except OSError:
        expected = ""
    actual = sha256_of(sbom_path)
    if not expected or expected != actual:
        write_record(env, record_id, FAIL, "{}: the SBOM checksum file does not match the SBOM asset".format(tag), url)
        return False
    try:
        output = run_gh(["attestation", "verify", archive_path, "--repo", repo,
                         "--predicate-type", SBOM_PREDICATE_TYPE,
                         "--signer-workflow", "{}/.github/workflows/release.yml".format(repo),
                         "--source-ref", "refs/tags/{}".format(tag), "--source-digest", commit,
                         "--deny-self-hosted-runners", "--format", "json"])
    except GhError as error:
        write_record(env, record_id, FAIL, "{}: the SBOM attestation did not verify: {}".format(tag, error), url)
        return False
    with open(sbom_path, "rb") as handle:
        ok, message = compare_sbom(output, handle.read(), archive_sha)
    write_record(env, record_id, PASS if ok else FAIL,
                 "{}: SBOM sha256 {} matches its checksum file; {}".format(tag, actual[:12], message), url)
    return ok


# ---------------------------------------------------------------- reports

def run_script(args, env_values=None):
    done = subprocess.run([sys.executable, "-I"] + [str(a) for a in args], capture_output=True, check=False, timeout=600,
                          env={**gh_env(), **(env_values or {})})
    lines = (done.stdout + done.stderr).decode("utf-8", "replace").strip().splitlines()
    return done.returncode, (lines or [""])[-1]


def read_json(path):
    with open(path, "r", encoding="utf-8") as handle:
        return json.load(handle)


def window(env):
    prefix = (env.get("EIP_LV_PREFIX") or SELF_TEST_PREFIX).strip()
    days_text = (env.get("EIP_LV_DAYS") or "28").strip()
    if not PREFIX_PATTERN.match(prefix):
        raise SystemExit("artifact-prefix may hold letters, digits, '.', '_' and '-' (at most 64 characters)")
    if not re.match(r"^[0-9]{1,2}$", days_text) or not 1 <= int(days_text) <= 90:
        raise SystemExit("days must be a whole number from 1 to 90")
    return prefix, int(days_text)


@guarded(["trend-report-scripts", "delivery-metrics-scripts"])
def reports_check(env):
    repo = repository(env)
    prefix, days = window(env)
    trend = ROOT / "reporting" / "trend" / "trend_report.py"
    delivery = ROOT / "reporting" / "trend" / "delivery.py"
    failed = False
    evidence = run_url(env)
    with tempfile.TemporaryDirectory() as work:
        runs, out, out2, prs = (os.path.join(work, n) for n in ("runs", "trend", "delivery", "pull-requests.json"))
        env_values = {"GITHUB_WORKSPACE": env.get("GITHUB_WORKSPACE", "")}

        code, last = run_script([trend, "fetch", "--repo", repo, "--prefix", prefix, "--days", days, "--dest", runs], env_values)
        if code != 0:
            write_record(env, "trend-report-scripts", FAIL, "the artefact fetch failed: " + last, evidence)
            failed = True
        else:
            code, last = run_script([trend, "build", "--runs", runs, "--out", out, "--days", days, "--repository", repo])
            if code != 0:
                write_record(env, "trend-report-scripts", FAIL, "the trend report build failed: " + last, evidence)
                failed = True
            else:
                failed |= not trend_record(env, out, prefix, days, evidence)

        code, last = run_script([delivery, "fetch-prs", "--repo", repo, "--days", days, "--dest", prs], env_values)
        if code != 0:
            write_record(env, "delivery-metrics-scripts", FAIL, "the pull request fetch failed: " + last, evidence)
            failed = True
        elif not os.path.isdir(runs):
            write_record(env, "delivery-metrics-scripts", FAIL, "the run artefacts were not fetched, so the metrics were not built", evidence)
            failed = True
        else:
            code, last = run_script([delivery, "build", "--runs", runs, "--prs", prs, "--out", out2, "--days", days, "--repository", repo])
            if code != 0:
                write_record(env, "delivery-metrics-scripts", FAIL, "the delivery metrics build failed: " + last, evidence)
                failed = True
            else:
                failed |= not delivery_record(env, out2, days, evidence)
    return 1 if failed else 0


def trend_record(env, out, prefix, days, evidence):
    try:
        report = read_json(os.path.join(out, "trend-report.json"))
        outcomes = read_json(os.path.join(out, "outcomes.json"))
        version = str(report["schemaVersion"])
        analysed = report["runs"]["analysed"]
        outcome_version = str(outcomes["schemaVersion"])
    except (OSError, ValueError, KeyError, TypeError):
        write_record(env, "trend-report-scripts", FAIL, "trend-report.json or outcomes.json is missing or does not parse", evidence)
        return False
    if not SEMVER_1X.match(version) or not SEMVER_1X.match(outcome_version) or not isinstance(analysed, int) or isinstance(analysed, bool):
        write_record(env, "trend-report-scripts", FAIL,
                     "unexpected schema: trend-report.json {}, outcomes.json {}".format(version, outcome_version), evidence)
        return False
    detail = "trend-report.json schema {} and outcomes.json schema {} parse; {} runs with prefix {} in {} days".format(
        version, outcome_version, analysed, prefix, days)
    if analysed == 0:
        write_record(env, "trend-report-scripts", UNAVAILABLE,
                     detail + "; no run kept its artefacts, so the artefact download was not exercised", evidence)
    else:
        write_record(env, "trend-report-scripts", PASS, detail, evidence)
    return True


def delivery_record(env, out, days, evidence):
    try:
        report = read_json(os.path.join(out, "delivery.json"))
        version = str(report["schemaVersion"])
        analysed = report["pullRequests"]["analysed"]
    except (OSError, ValueError, KeyError, TypeError):
        write_record(env, "delivery-metrics-scripts", FAIL, "delivery.json is missing or does not parse", evidence)
        return False
    if not SEMVER_1X.match(version) or not isinstance(analysed, int) or isinstance(analysed, bool):
        write_record(env, "delivery-metrics-scripts", FAIL, "unexpected delivery.json schema " + version, evidence)
        return False
    detail = "delivery.json schema {} parses; {} pull requests in {} days".format(version, analysed, days)
    if analysed == 0:
        write_record(env, "delivery-metrics-scripts", UNAVAILABLE, detail + "; no pull request closed in the window", evidence)
    else:
        write_record(env, "delivery-metrics-scripts", PASS, detail, evidence)
    return True


# ---------------------------------------------------------------- Code Scanning

@guarded(["code-scanning-upload"])
def code_scanning_check(env):
    repo = repository(env)
    try:
        repo_doc = gh_json(["api", "repos/" + repo])
        default = str(repo_doc.get("default_branch", "")) if isinstance(repo_doc, dict) else ""
        analyses = gh_json(["api", "repos/{}/code-scanning/analyses?tool_name={}&per_page=100&sort=created&direction=desc".format(
            repo, SARIF_TOOL)])
    except GhError as error:
        if error.absent:
            write_record(env, "code-scanning-upload", UNAVAILABLE,
                         "the analyses could not be read ({}); Code Scanning may be off or the token lacks security-events: read".format(error))
            return 0
        write_record(env, "code-scanning-upload", FAIL, "the analyses could not be read: {}".format(error))
        return 1
    if not isinstance(analyses, list):
        write_record(env, "code-scanning-upload", FAIL, "the analyses reply is not a list")
        return 1
    mine = [a for a in analyses if isinstance(a, dict) and isinstance(a.get("tool"), dict) and a["tool"].get("name") == SARIF_TOOL]
    if not mine:
        write_record(env, "code-scanning-upload", FAIL,
                     "Code Scanning is readable but holds no analysis by the tool {}".format(SARIF_TOOL))
        return 1
    on_default = [a for a in mine if a.get("ref") == "refs/heads/" + default]
    latest = (on_default or mine)[0]
    where = "on the default branch" if on_default else "on {} (EIP uploads on pull requests; none on the default branch)".format(
        plain(latest.get("ref", ""), 80))
    write_record(env, "code-scanning-upload", PASS,
                 "latest EIP analysis {} created {}, category {}, {} results".format(
                     where, plain(latest.get("created_at", ""), 30), plain(latest.get("category", ""), 60), latest.get("results_count", "?")),
                 "https://github.com/{}/security/code-scanning".format(repo))
    return 0


# ---------------------------------------------------------------- pull request artefacts

def read_zip_member(data, name):
    if len(data) > ZIP_CAP:
        raise ValueError("the artefact is over the size cap")
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        names = [i.filename for i in archive.infolist()]
        if len(names) != len(set(names)):
            raise ValueError("the artefact has duplicate entry names")
        info = next((i for i in archive.infolist() if i.filename == name), None)
        if info is None or info.file_size > MAX_ZIP_MEMBER:
            raise ValueError("the artefact has no usable " + name)
        with archive.open(info) as handle:
            return handle.read(MAX_ZIP_MEMBER + 1)


def banner_expected(files):
    return any(CALLER_PATH_PATTERN.match(f) or f == SELF_TEST_POLICY for f in files)


@guarded(["setup-status-artefact", "caller-banner-comment"])
def pr_artefacts_check(env):
    repo = repository(env)
    ids = ("setup-status-artefact", "caller-banner-comment")
    try:
        data = gh_json(["api", "repos/{}/actions/workflows/{}/runs?event=pull_request&status=completed&per_page=30".format(repo, SELF_TEST_WORKFLOW)])
    except GhError as error:
        for check_id in ids:
            write_record(env, check_id, FAIL, "the self-test runs could not be listed: " + str(error))
        return 1
    runs = [r for r in data.get("workflow_runs", []) if isinstance(r, dict) and r.get("conclusion") == "success"
            and (r.get("head_repository") or {}).get("full_name") == repo] if isinstance(data, dict) else []
    failed = False
    status_done = False
    banner_done = False
    for run in runs[:5]:
        run_id = run.get("id")
        if not isinstance(run_id, int):
            continue
        evidence = github_url(run.get("html_url", ""))
        if not status_done:
            try:
                status_done, ok = setup_status_for(env, repo, run_id, evidence)
            except (GhError, ValueError, KeyError, TypeError, AttributeError) as error:
                write_record(env, "setup-status-artefact", FAIL, "run {}: {}".format(run_id, error), evidence)
                status_done, ok = True, False
            failed |= status_done and not ok
        if not banner_done:
            try:
                banner_done, ok = banner_for(env, repo, run, evidence)
            except (GhError, ValueError, KeyError, TypeError, AttributeError) as error:
                write_record(env, "caller-banner-comment", FAIL, "run {}: {}".format(run_id, error), evidence)
                banner_done, ok = True, False
            failed |= banner_done and not ok
        if status_done and banner_done:
            break
    if not status_done:
        write_record(env, "setup-status-artefact", UNAVAILABLE,
                     "none of the latest successful self-test pull request runs kept a {}-setup-status artefact (artefacts expire after the retention days)".format(SELF_TEST_PREFIX))
    if not banner_done:
        write_record(env, "caller-banner-comment", UNAVAILABLE,
                     "no recent self-test pull request has a sticky EIP comment from github-actions[bot]")
    return 1 if failed else 0


def setup_status_for(env, repo, run_id, evidence):
    """(checked, ok). checked is False when the run has no unexpired setup status artefact."""
    listing = gh_json(["api", "repos/{}/actions/runs/{}/artifacts?per_page=100".format(repo, run_id)])
    wanted = SELF_TEST_PREFIX + "-setup-status"
    found = next((a for a in listing.get("artifacts", []) if isinstance(a, dict) and a.get("name") == wanted and not a.get("expired")), None) \
        if isinstance(listing, dict) else None
    if not found or not isinstance(found.get("id"), int):
        return False, True
    size = found.get("size_in_bytes")
    if isinstance(size, int) and size > ZIP_CAP:
        write_record(env, "setup-status-artefact", FAIL, "run {}: the artefact is {} bytes, over the {} byte cap".format(run_id, size, ZIP_CAP), evidence)
        return True, False
    try:
        body = run_gh(["api", "repos/{}/actions/artifacts/{}/zip".format(repo, found["id"])], binary=True)
        if len(body) > ZIP_CAP:
            raise ValueError("the downloaded artefact is over the {} byte cap".format(ZIP_CAP))
        doc = json.loads(read_zip_member(body, "setup-status.json"))
        rows = {r["id"]: r["status"] for r in doc["rows"]}
        version = str(doc["schemaVersion"])
    except (GhError, ValueError, KeyError, TypeError, AttributeError, zipfile.BadZipFile) as error:
        write_record(env, "setup-status-artefact", FAIL, "the artefact of run {} could not be read: {}".format(run_id, error), evidence)
        return True, False
    if not SEMVER_1X.match(version) or set(rows) != SETUP_STATUS_ROWS or not set(rows.values()) <= SETUP_STATUS_STATES:
        write_record(env, "setup-status-artefact", FAIL,
                     "run {}: unexpected setup-status.json (schema {}, rows {})".format(run_id, version, sorted(str(k) for k in rows)), evidence)
        return True, False
    write_record(env, "setup-status-artefact", PASS,
                 "run {}: setup-status.json schema {} has the seven rows ({})".format(
                     run_id, version, ", ".join("{}={}".format(k, rows[k]) for k in sorted(rows))), evidence)
    return True, True


def banner_for(env, repo, run, evidence):
    """(checked, ok). checked is False when the run's pull request has no sticky comment."""
    pulls = run.get("pull_requests") if isinstance(run.get("pull_requests"), list) else []
    number = next((p.get("number") for p in pulls if isinstance(p, dict) and isinstance(p.get("number"), int)), None)
    if number is None:
        return False, True
    # The sticky comment and the file list describe the pull request as it is now, so the run must be the one that produced the
    # comment: its head commit is the pull request head and the comment names its run.
    pull = gh_json(["api", "repos/{}/pulls/{}".format(repo, number)])
    head = str(((pull.get("head") or {}).get("sha", ""))).lower() if isinstance(pull, dict) else ""
    if not SHA40.match(head) or str(run.get("head_sha", "")).lower() != head:
        return False, True
    comments = gh_pages("repos/{}/issues/{}/comments".format(repo, number))
    sticky = next((c for c in comments if isinstance(c, dict) and COMMENT_MARKER in str(c.get("body", ""))
                   and (c.get("user") or {}).get("login") == "github-actions[bot]"), None)
    if sticky is None or "/actions/runs/{}".format(run.get("id")) not in str(sticky.get("body", "")):
        return False, True
    files = []
    for item in gh_pages("repos/{}/pulls/{}/files".format(repo, number)):
        if isinstance(item, dict):
            files.extend(str(item[k]) for k in ("filename", "previous_filename") if item.get(k))
    expected = banner_expected(files)
    present = any(phrase in str(sticky.get("body", "")) for phrase in BANNER_PHRASES)
    ok = expected == present
    write_record(env, "caller-banner-comment", PASS if ok else FAIL,
                 "pull request {}: the changed files {} a caller workflow change and the sticky comment {} the banner".format(
                     number, "contain" if expected else "do not contain", "has" if present else "does not have"),
                 evidence)
    return True, ok


# ---------------------------------------------------------------- summary

def collect(env):
    records = {}
    base = results_dir(env)
    for name in sorted(os.listdir(base)):
        if not name.endswith(".json"):
            continue
        try:
            record = read_json(os.path.join(base, name))
        except (OSError, ValueError):
            continue
        if isinstance(record, dict) and record.get("id") == name[:-5] and record.get("result") in (PASS, FAIL, UNAVAILABLE):
            records[record["id"]] = record
    return records


def build_summary(env, records=None):
    records = collect(env) if records is None else records
    selected = (env.get("EIP_LV_CHECKS") or "all").strip()
    if selected != "all" and selected not in GROUPS:
        raise SystemExit("checks must be all or one of " + ", ".join(GROUPS))
    url = run_url(env)
    results = []
    for check_id, group, capability, ledger in CHECKS:
        if selected not in ("all", group):
            record = {"result": SKIPPED, "detail": "not selected for this run", "evidenceUrl": ""}
        else:
            record = records.get(check_id) or {"result": FAIL, "detail": "no result was recorded; the job failed before it wrote one", "evidenceUrl": ""}
        results.append({"id": check_id, "group": group, "capability": capability, "ledgerRow": ledger, "result": record["result"],
                        "detail": plain(record.get("detail", ""), 400), "evidenceUrl": github_url(record.get("evidenceUrl", "")), "runUrl": url})
    for check_id, capability, ledger, reason in SANDBOX_ROWS:
        results.append({"id": check_id, "group": "sandbox", "capability": capability, "ledgerRow": ledger, "result": SANDBOX,
                        "detail": reason, "evidenceUrl": "", "runUrl": ""})
    counts = {r: sum(1 for item in results if item["result"] == r) for r in RESULTS}
    return {"schemaVersion": SCHEMA_VERSION, "repository": env.get("GITHUB_REPOSITORY", ""), "commit": env.get("GITHUB_SHA", ""),
            "runUrl": url, "generatedAt": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
            "checks": selected, "counts": counts, "results": results}


def render_markdown(doc):
    lines = ["## EIP live verification", "",
             "Commit `{}`. Run: {}".format(clean(doc["commit"][:12], 12), doc["runUrl"] or "not available"), "",
             "| Capability | Result | Run URL | Detail |", "|---|---|---|---|"]
    for item in doc["results"]:
        link = item["runUrl"]
        cell = "[run]({})".format(link) if link and item["result"] in (PASS, FAIL, UNAVAILABLE) else "-"
        detail = clean(item["detail"], 800)
        if item["evidenceUrl"]:
            detail += " ([evidence]({}))".format(item["evidenceUrl"])
        lines.append("| {} | {} | {} | {} |".format(item["capability"], item["result"], cell, detail))
    c = doc["counts"]
    lines += ["", "{} passed, {} failed, {} unavailable (nothing to check yet), {} not selected, {} need an owner sandbox.".format(
        c[PASS], c[FAIL], c[UNAVAILABLE], c[SKIPPED], c[SANDBOX]), "",
        "Record a passing result in `docs/verification-status.md` with the run URL; an unavailable or failed check stays \"not verified\".", ""]
    return "\n".join(lines)


def summary_command(env):
    doc = build_summary(env)
    out = env.get("EIP_LV_OUT") or os.path.join(env.get("RUNNER_TEMP") or tempfile.gettempdir(), "eip-live-verify", "out")
    os.makedirs(out, exist_ok=True)
    markdown = render_markdown(doc)
    with open(os.path.join(out, "live-verify.json"), "w", encoding="utf-8") as handle:
        json.dump(doc, handle, indent=2)
        handle.write("\n")
    with open(os.path.join(out, "live-verify.md"), "w", encoding="utf-8") as handle:
        handle.write(markdown)
    target = env.get("GITHUB_STEP_SUMMARY")
    if target:
        with open(target, "a", encoding="utf-8") as handle:
            handle.write(markdown + "\n")
    else:
        print(markdown)
    if doc["counts"][FAIL]:
        notice("error", "{} check(s) failed".format(doc["counts"][FAIL]))
        return 1
    return 0


COMMANDS = {"release": release_check, "reports": reports_check, "code-scanning": code_scanning_check,
            "pr-artefacts": pr_artefacts_check, "summary": summary_command}


def main(argv=None):
    argv = sys.argv[1:] if argv is None else argv
    if len(argv) != 1 or argv[0] not in COMMANDS:
        print("usage: live-verify.py {}".format("|".join(COMMANDS)), file=sys.stderr)
        return 2
    return COMMANDS[argv[0]](dict(os.environ))


if __name__ == "__main__":
    sys.exit(main())
