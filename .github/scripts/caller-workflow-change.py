#!/usr/bin/env python3
"""Signal that a pull request changes the workflow that runs EIP, or the files that configure it.

github.workflow_ref names the caller workflow, as <owner>/<repo>/.github/workflows/<file>@<ref>. The script parses
it, lists the files the pull request changes (git diff, no API call), and reports whether the caller workflow file,
any file under .github/workflows/, any file under .github/eip/ or the policy file changed.

This is a signal for reviewers, not a control: a pull request that rewrites its own caller workflow can also drop
the call to EIP. The control is CODEOWNERS with required code owner review, or an organisation required workflow.

Every value arrives through the environment and is treated as data. Nothing is executed from the pull request.

Environment:
  EIP_WORKFLOW_REF        github.workflow_ref
  EIP_POLICY_PATH         repository policy path (optional)
  EIP_BASE_SHA, EIP_HEAD_SHA  the range to diff; or
  EIP_CHANGED_FILES_PATH  a file with one changed path per line (or NUL separated), instead of a range
  EIP_BANNER_PATH         where to write the banner (Markdown); removed when nothing changed
  GITHUB_OUTPUT           receives caller-workflow-changed (true, false or empty when unknown) and caller-workflow-path
"""
import os
import re
import subprocess
import sys

WORKFLOWS_PREFIX = ".github/workflows/"
POLICY_DIR_PREFIX = ".github/eip/"
MAX_LISTED = 5
GIT_TIMEOUT_SECONDS = 60

_NAME = r"[A-Za-z0-9._-]+"
_WORKFLOW_REF = re.compile(
    r"^(?P<owner>" + _NAME + r")/(?P<repo>" + _NAME + r")/"
    r"(?P<path>\.github/workflows/[A-Za-z0-9._-]+\.ya?ml)@(?P<ref>refs/[A-Za-z0-9._/+-]+)$"
)
_SHA = re.compile(r"^[0-9a-f]{40}([0-9a-f]{24})?$")
_SAFE_CHAR = re.compile(r"[^A-Za-z0-9._/@+=,~ -]")
_ESCAPES = {"a": 7, "b": 8, "f": 12, "n": 10, "r": 13, "t": 9, "v": 11, "\\": 92, '"': 34}


def parse_workflow_ref(value):
    """Return (owner, repo, path, ref) for a well-formed workflow_ref, else None."""
    if not isinstance(value, str) or len(value) > 300:
        return None
    match = _WORKFLOW_REF.match(value)
    if not match:
        return None
    if any(part in ("", ".", "..") for part in match.group("ref").split("/")[1:]):
        return None
    return match.group("owner"), match.group("repo"), match.group("path"), match.group("ref")


def normalise_repo_path(value):
    """A repository-relative path without './' prefix, or '' when it is empty, absolute or climbs out."""
    if not isinstance(value, str):
        return ""
    value = value.strip().replace("\\", "/")
    while value.startswith("./"):
        value = value[2:]
    if not value or value.startswith("/") or "\x00" in value:
        return ""
    if any(part in ("", "..") for part in value.split("/")):
        return ""
    return value


def unquote_git_path(line):
    """Undo git's C-style quoting of a path that holds special characters."""
    if len(line) < 2 or not (line.startswith('"') and line.endswith('"')):
        return line
    body, out, i = line[1:-1], bytearray(), 0
    while i < len(body):
        ch = body[i]
        if ch != "\\" or i + 1 >= len(body):
            out += ch.encode("utf-8")
            i += 1
            continue
        nxt = body[i + 1]
        if nxt in "01234567":
            digits = re.match(r"[0-7]{1,3}", body[i + 1:]).group(0)
            out.append(int(digits, 8) & 0xFF)
            i += 1 + len(digits)
        elif nxt in _ESCAPES:
            out.append(_ESCAPES[nxt])
            i += 2
        else:
            out += nxt.encode("utf-8")
            i += 2
    return out.decode("utf-8", errors="replace")


def split_changed(raw):
    """Changed paths from `git diff --name-only` output, NUL separated (-z) or one per line."""
    text = raw.decode("utf-8", errors="replace") if isinstance(raw, bytes) else raw
    if "\x00" in text:
        parts = [p for p in text.split("\x00") if p]
    else:
        parts = [unquote_git_path(line) for line in text.splitlines() if line]
    return [normalise_repo_path(p) for p in parts if normalise_repo_path(p)]


def match_changed(changed, caller_path="", policy_path=""):
    """Return (path, kind) for each changed path that controls how EIP runs; kind is caller, workflow or policy."""
    caller_path = normalise_repo_path(caller_path)
    policy_path = normalise_repo_path(policy_path)
    matches = []
    for path in changed:
        if caller_path and path == caller_path:
            matches.append((path, "caller"))
        elif path.startswith(WORKFLOWS_PREFIX):
            matches.append((path, "workflow"))
        elif path.startswith(POLICY_DIR_PREFIX) or (policy_path and path == policy_path):
            matches.append((path, "policy"))
    order = {"caller": 0, "workflow": 1, "policy": 2}
    return sorted(matches, key=lambda m: (order[m[1]], m[0]))


def display(path):
    """A path that is safe inside a Markdown code span and a workflow command."""
    return _SAFE_CHAR.sub("?", path)[:200]


def build_banner(matches):
    if not matches:
        return ""
    caller = [p for p, kind in matches if kind == "caller"]
    shown = [display(p) for p, _ in matches[:MAX_LISTED]]
    listed = ", ".join(f"`{p}`" for p in shown)
    if len(matches) > MAX_LISTED:
        listed += f" and {len(matches) - MAX_LISTED} more"
    if caller:
        head = f"This pull request changes the workflow that runs EIP ({listed})."
        tail = ("The EIP result for this pull request comes from the pull request's own version of that workflow; "
                "review the workflow change before trusting the check.")
    else:
        head = f"This pull request changes files that run or configure EIP ({listed})."
        tail = ("The EIP result for this pull request can depend on these files; "
                "review the change before trusting the check.")
    note = ("This notice is a signal for reviewers, not a control. Protect `.github/workflows/` and `.github/eip/` with "
            "`CODEOWNERS` and required code owner review, or require the workflow from your organisation.")
    return f"> [!WARNING]\n> **{head}** {tail}\n>\n> {note}\n\n"


def unknown_banner():
    return ("> [!NOTE]\n> **EIP could not check whether this pull request changes the workflow that runs EIP.** "
            "Look at the changes under `.github/workflows/` and `.github/eip/` yourself before trusting the check. "
            "A checkout with the full history (`fetch-depth: 0`) lets EIP list the changed files.\n\n")


def list_changed(base, head):
    """Paths changed by the pull request: base...head, else base..head when no merge base is available.

    The revisions follow --end-of-options and precede --, so a file named like a commit is never read as a revision
    or an option. A git command that takes longer than the timeout counts as a failure."""
    for spec in ([f"{base}...{head}"], [base, head]):
        try:
            result = subprocess.run(
                ["git", "diff", "--name-only", "--no-renames", "-z", "--end-of-options", *spec, "--"],
                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, check=False, timeout=GIT_TIMEOUT_SECONDS,
            )
        except (subprocess.TimeoutExpired, OSError):
            continue
        if result.returncode == 0:
            return split_changed(result.stdout)
    return None


def write_outputs(path, values):
    if not path:
        return
    with open(path, "a", encoding="utf-8") as handle:
        for key, value in values.items():
            handle.write(f"{key}={value}\n")


def main(env=None):
    env = os.environ if env is None else env
    parsed = parse_workflow_ref(env.get("EIP_WORKFLOW_REF", ""))
    caller_path = parsed[2] if parsed else ""
    if not parsed:
        print("::notice title=EIP caller workflow::github.workflow_ref has an unexpected shape; the caller workflow file is not identified, "
              "and only changes under .github/workflows/ and .github/eip/ are checked.")
    banner_path = env.get("EIP_BANNER_PATH", "")
    if banner_path and os.path.lexists(banner_path):
        os.remove(banner_path)

    changed = None
    listing = env.get("EIP_CHANGED_FILES_PATH", "")
    base, head = env.get("EIP_BASE_SHA", ""), env.get("EIP_HEAD_SHA", "")
    if listing:
        with open(listing, "rb") as handle:
            changed = split_changed(handle.read())
    elif _SHA.match(base) and _SHA.match(head):
        changed = list_changed(base, head)

    if changed is None:
        print("::warning title=EIP caller workflow::The changed files could not be listed, so the caller workflow check did not run.")
        if banner_path:
            with open(banner_path, "w", encoding="utf-8") as handle:
                handle.write(unknown_banner())
        write_outputs(env.get("GITHUB_OUTPUT", ""), {"caller-workflow-changed": "", "caller-workflow-path": display(caller_path)})
        return 0

    matches = match_changed(changed, caller_path, env.get("EIP_POLICY_PATH", ""))
    banner = build_banner(matches)
    if banner and banner_path:
        with open(banner_path, "w", encoding="utf-8") as handle:
            handle.write(banner)
    if matches:
        print("::warning title=EIP caller workflow changed::This pull request changes " + ", ".join(display(p) for p, _ in matches[:MAX_LISTED])
              + ". The EIP result comes from the pull request's own workflow; review the change before trusting the check.")
    write_outputs(env.get("GITHUB_OUTPUT", ""),
                  {"caller-workflow-changed": "true" if matches else "false", "caller-workflow-path": display(caller_path)})
    return 0


if __name__ == "__main__":
    sys.exit(main())
