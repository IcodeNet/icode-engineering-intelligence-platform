#!/usr/bin/env python3
"""Read the pull request's current title and description for a rerun of the review workflow.

Runs in eip-pr-review.yml, before the Review Host, on pull request runs only. A rerun of a run (`/eip recheck`, or "Re-run all
jobs") starts with the pull request event of the first attempt, so its title and description are the old ones. On a rerun
(EIP_RUN_ATTEMPT above 1) this script reads the current ones from `GET /repos/<repo>/pulls/<n>` and writes two files,
`title.txt` and `body.txt`, to EIP_OUT_DIR, a directory under `runner.temp` outside the checkout. The workflow's Review Host step
reads them into its own EIP_PR_TITLE and EIP_PR_BODY variables.

The text is untrusted. It is never put in a command line, in `$GITHUB_ENV` or in `$GITHUB_OUTPUT` (a body that holds a line break
could set other variables there): it goes to files, and the next step reads the files into environment variables of its own
process. The title is cut to 1,024 characters and the body to its first 8,192 characters (the cut the Review Host step applies to
the event's body); NUL characters are removed.

Nothing is written, and the event's text stays in use, when the attempt is the first, when the pull request cannot be read, or when
its head commit is no longer the commit of this run (the run reviews an older commit, so the text of a newer one would not belong to
it). Standard library only. Exit codes: 0 whatever the outcome (a missing file means "use the event's text"); 1 for a wiring fault
(a missing or malformed environment value).
"""
import json
import os
import re
import subprocess
import sys
from pathlib import Path

TITLE_MAX = 1024
BODY_MAX = 8192
_REPO = r"[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}"


class ConfigError(Exception):
    pass


def _need(environ, name, pattern):
    value = environ.get(name, "")
    if not re.fullmatch(pattern, value):
        raise ConfigError(f"{name} is missing or malformed")
    return value


def clean(value, limit):
    """`value` as text of at most `limit` characters without NUL characters; anything that is not text is empty."""
    if not isinstance(value, str):
        return ""
    return value.replace("\x00", "")[:limit]


def fetch_pull_request(path):
    result = subprocess.run(["gh", "api", "-H", "Accept: application/vnd.github+json", path],
                            capture_output=True, timeout=60, check=False)
    if result.returncode != 0:
        raise RuntimeError(result.stderr.decode("utf-8", "replace").strip()[:300])
    return json.loads(result.stdout.decode("utf-8", "replace"))


def run(environ, fetch=fetch_pull_request):
    """Write the files when the text should come from the API; return a short word that says what happened."""
    repo = _need(environ, "EIP_REPOSITORY", _REPO)
    pr = _need(environ, "EIP_PR_NUMBER", r"[1-9][0-9]{0,9}")
    head_sha = _need(environ, "EIP_HEAD_SHA", r"[0-9a-f]{40}")
    attempt = _need(environ, "EIP_RUN_ATTEMPT", r"[1-9][0-9]{0,5}")
    out_dir = environ.get("EIP_OUT_DIR", "")
    if not out_dir or not os.path.isabs(out_dir):
        raise ConfigError("EIP_OUT_DIR must be an absolute path")
    out = Path(out_dir)
    for name in ("title.txt", "body.txt"):
        (out / name).unlink(missing_ok=True)
    if int(attempt) <= 1:
        return "first-attempt"
    try:
        pull = fetch(f"repos/{repo}/pulls/{pr}")
    except (RuntimeError, ValueError, OSError, subprocess.SubprocessError) as err:
        print(f"::warning title=EIP rerun::The current title and description could not be read ({re.sub(r'[\r\n]+', ' ', str(err))[:200]}); "
              "this run reviews the title and description of the original event.")
        return "unreadable"
    head = pull.get("head") if isinstance(pull, dict) and isinstance(pull.get("head"), dict) else {}
    if not isinstance(pull, dict) or pull.get("number") != int(pr) or head.get("sha") != head_sha:
        print("::notice title=EIP rerun::The pull request has a newer head commit than this run, so this run keeps the title "
              "and description of the original event.")
        return "head-moved"
    out.mkdir(parents=True, exist_ok=True)
    (out / "title.txt").write_bytes(clean(pull.get("title"), TITLE_MAX).encode("utf-8", "replace"))
    (out / "body.txt").write_bytes(clean(pull.get("body"), BODY_MAX).encode("utf-8", "replace"))
    print("EIP rerun: this run reviews the pull request's current title and description.")
    return "written"


def main(environ=None, fetch=fetch_pull_request):
    environ = os.environ if environ is None else environ
    try:
        run(environ, fetch)
    except ConfigError as err:
        print(f"::error title=EIP rerun::{err}")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
