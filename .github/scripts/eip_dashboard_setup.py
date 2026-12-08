"""Version currency and setup checks of the EIP dashboard issue (step 3 of docs/design/eip-dashboard-issue.md).

  read_setup   reads the caller workflow files on the default branch (contents API), the EIP releases and tags, the
               baseline artefacts and the push rulesets, and returns the "setup" part of the records document
  clean_setup  keeps only values of a fixed form from that part; build calls it, so the document is never trusted
  currency, checks, needs_you_items, section_currency, section_checks   the issue's sections 11 and 12

Workflow files are read line by line, without a YAML parser. Only lines of a fixed form count (an EIP `uses:` line and
the `eip-ref`, `eip-version`, `publish-baseline`, `use-baseline` and `permissions` lines), every value is checked against
a strict pattern, and no other text from a file, a release or the API reaches the issue. Lines are split on "\\n" only,
after CRLF becomes LF; patterns match ASCII spaces and tabs only, so a line with another separator matches nothing.
"""
import base64
import binascii
import datetime
import re
import urllib.parse

SHA = re.compile(r"[0-9a-f]{40}")
VERSION = re.compile(r"v?(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})(-[0-9A-Za-z.-]{1,40})?", re.ASCII)
FILE_NAME = re.compile(r"[A-Za-z0-9._-]{1,100}\.ya?ml", re.ASCII)
WORKFLOW_PATH = re.compile(r"\.github/workflows/[A-Za-z0-9._-]{1,100}\.ya?ml", re.ASCII)
REPO = re.compile(r"[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}", re.ASCII)
UTC_TIME = re.compile(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z", re.ASCII)
USES = re.compile(r"[ \t]*(?:-[ \t]+)?uses:[ \t]*(['\"]?)([A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100})/\.github/workflows/"
                  r"([A-Za-z0-9._-]{1,100}\.ya?ml)@([A-Za-z0-9._/-]{1,255})\1(?:[ \t]+#([ -~]*))?[ \t]*", re.ASCII)
ANY_USES = re.compile(r"[ \t]*(?:-[ \t]+)?uses:", re.ASCII)
KEY = re.compile(r"[ \t]*(eip-ref|eip-version|publish-baseline|use-baseline):[ \t]*([^#\n]*?)[ \t]*(?:#[^\n]*)?", re.ASCII)
JOB_KEY = re.compile(r"( *)[A-Za-z0-9_-]{1,100}:[ \t]*(?:#[^\n]*)?", re.ASCII)
PERMISSIONS = re.compile(r"( *)permissions:[ \t]*([^#\n]*?)[ \t]*(?:#[^\n]*)?", re.ASCII)
SCOPE_LINE = re.compile(r" *([a-z-]{1,40}):[ \t]*(read|write|none)[ \t]*(?:#[^\n]*)?", re.ASCII)
BLOCK_SCALAR = re.compile(r"( *)(?:-[ \t]+)?(?:[A-Za-z0-9_.-]{1,100}:[ \t]+)?[|>][-+0-9]{0,3}[ \t]*(?:#[^\n]*)?", re.ASCII)
SECURITY_HEADING = re.compile(r"#{2,4}[ \t]+Security[ \t]*", re.ASCII)
SCOPES = ("actions", "attestations", "checks", "contents", "deployments", "discussions", "id-token", "issues", "models",
          "packages", "pages", "pull-requests", "repository-projects", "security-events", "statuses")
LEVELS = {"none": 0, "read": 1, "write": 2}
TEMPLATE_PERMISSIONS = {"contents": "read", "pull-requests": "write", "issues": "write", "security-events": "write"}
REVIEW_WORKFLOW_FILE = "eip-pr-review.yml"
CONTROLS_WORKFLOW_FILE = "eip-dashboard-controls.yml"
TAG = re.compile(r"v(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})(-[0-9A-Za-z.]{1,40})?", re.ASCII)
TEMPLATE_STATES = ("in-sync", "drifted", "missing", "unknown", "not-used", "none")
TEMPLATE_STATUSES = ("InSync", "Drifted", "Missing", "Unknown")
TEMPLATE_PATH = re.compile(r"(\.github/pull_request_template\.md|docs/pull_request_template\.md|pull_request_template\.md"
                           r"|\.github/ISSUE_TEMPLATE/(bug|feature|chore)\.yml)", re.ASCII | re.IGNORECASE)
TEMPLATE_REASONS = ("base-unavailable", "too-large", "no-required-section")
PROTECTING_PATHS = (".github/workflows/**", ".github/workflows/*", ".github/**", "**", "**/*")
MAX_FILES = 50
MAX_FILE_BYTES = 256 * 1024
MAX_RELEASES = 30
MAX_TAGS = 2000
MAX_TAG_LOOKUPS = 50
MAX_RULESETS = 20
STATUSES = ("pass", "fail", "unknown", "not-used")
TAG_STATES = ("verified", "mismatch", "derived", "not-a-release", "unknown")


class SetupError(Exception):
    """An API answer that could not be read; the matching check shows "unknown"."""


# ---------------------------------------------------------------- versions

def parse_version(text):
    """(major, minor, patch, prerelease or None) of a version such as v1.8.0 or 1.8.0-rc.1, or None."""
    match = VERSION.fullmatch(text) if isinstance(text, str) else None
    if not match:
        return None
    return int(match.group(1)), int(match.group(2)), int(match.group(3)), (match.group(4) or None)


def plain(text):
    """The version without a leading v and without a prerelease part, for display: 1.8.0."""
    parsed = parse_version(text)
    return None if parsed is None else "%d.%d.%d" % parsed[:3]


def stable(text):
    parsed = parse_version(text)
    return parsed is not None and parsed[3] is None


def key(text):
    return parse_version(text)[:3]


# ---------------------------------------------------------------- workflow files

def split_lines(text):
    return text.replace("\r\n", "\n").split("\n")


def _indent(line):
    return len(line) - len(line.lstrip(" "))


def _content(line):
    stripped = line.strip(" \t")
    return bool(stripped) and not stripped.startswith("#")


def _unquote(value):
    if len(value) >= 2 and value[0] == value[-1] and value[0] in "'\"":
        return value[1:-1]
    return value


def _flag(value):
    """True or False for a literal boolean; None for anything else, such as an expression this run cannot evaluate."""
    if value is None:
        return False
    value = _unquote(value)
    return {"true": True, "false": False}.get(value)


def _read_permissions(lines, start, child_indent, scalar):
    """(state, granted scopes) of a permissions block whose key line is lines[start]; state is "ok" or "unreadable"."""
    scalar = _unquote(scalar)
    if scalar in ("read-all", "write-all"):
        level = scalar.split("-")[0]
        return "ok", {scope: level for scope in SCOPES}
    if scalar in ("{}", "{ }"):
        return "ok", {}
    if scalar.startswith("{") and scalar.endswith("}"):
        granted = {}
        for part in scalar[1:-1].split(","):
            match = SCOPE_LINE.fullmatch(part.strip(" \t"))
            if not match or match.group(1) not in SCOPES:
                return "unreadable", {}
            granted[match.group(1)] = match.group(2)
        return "ok", granted
    if scalar:
        return "unreadable", {}
    granted = {}
    for line in lines[start + 1:]:
        if not _content(line):
            continue
        if _indent(line) <= child_indent:
            break
        match = SCOPE_LINE.fullmatch(line)
        if not match or match.group(1) not in SCOPES:
            return "unreadable", {}
        granted[match.group(1)] = match.group(2)
    return "ok", granted


def permissions_of(lines, uses_index):
    """(state, granted) of the permissions that apply to the job on lines[uses_index]: the job's own block when it has
    one, else the top-level block. state is "ok", "unreadable" or "absent" (the repository's default token permissions,
    which the run cannot read, apply)."""
    child = _indent(lines[uses_index])
    job_start = None
    for index in range(uses_index - 1, -1, -1):
        line = lines[index]
        if _content(line) and _indent(line) < child:
            job_start = index if JOB_KEY.fullmatch(line) else None
            break
    if job_start is not None:
        job_indent = _indent(lines[job_start])
        for index in range(job_start + 1, len(lines)):
            line = lines[index]
            if _content(line) and _indent(line) <= job_indent:
                break
            match = PERMISSIONS.fullmatch(line)
            if match and len(match.group(1)) == child:
                return _read_permissions(lines, index, child, match.group(2))
    for index, line in enumerate(lines):
        match = PERMISSIONS.fullmatch(line)
        if match and match.group(1) == "":
            return _read_permissions(lines, index, 0, match.group(2))
    return "absent", {}


def compare_permissions(state, granted):
    """{"status", "missing", "extra", "reason"} against the review caller template's four scopes."""
    if state == "absent":
        return {"status": "unknown", "missing": [], "extra": [], "granted": {}, "reason": "no-permissions"}
    if state != "ok":
        return {"status": "unknown", "missing": [], "extra": [], "granted": {}, "reason": "unreadable-permissions"}
    missing = sorted(s for s, level in TEMPLATE_PERMISSIONS.items() if LEVELS[granted.get(s, "none")] < LEVELS[level])
    extra = sorted(s for s, level in granted.items()
                   if LEVELS[level] > LEVELS[TEMPLATE_PERMISSIONS.get(s, "none")])
    return {"status": "fail" if missing or extra else "pass", "missing": missing, "extra": extra,
            "granted": {s: granted[s] for s in extra}, "reason": None}


def _following_values(lines, index, skip):
    """The first eip-ref, eip-version, publish-baseline and use-baseline values after lines[index], before the next
    `uses:` line and before the end of the job or step (a line indented less than the `uses:` key)."""
    column = lines[index].index("uses:")
    values = {}
    for later_index in range(index + 1, len(lines)):
        later = lines[later_index]
        if later_index in skip or not _content(later):
            continue
        if _indent(later) < column or ANY_USES.match(later):
            break
        match = KEY.fullmatch(later)
        if match and match.group(1) not in values:
            values[match.group(1)] = _unquote(match.group(2))
    return values


def block_scalar_lines(lines):
    """The indices of the lines inside YAML block scalars (`run: |`, `key: >-` and the like), whose text is data, not
    workflow structure."""
    inside, base = set(), None
    for index, line in enumerate(lines):
        if base is not None:
            if not _content(line) and not line.strip(" \t"):
                inside.add(index)
                continue
            if _indent(line) > base:
                inside.add(index)
                continue
            base = None
        match = BLOCK_SCALAR.fullmatch(line)
        if match:
            base = len(match.group(1))
    return inside


def _value_state(value, pattern_ok):
    return "absent" if value is None else (value if pattern_ok(value) else "other")


def _comment_state(comment):
    if not comment:
        return "missing"
    return "version" if parse_version(comment) else "invalid"


def parse_callers(path, text, eip_repository):
    """Each EIP caller in one workflow file: a `uses:` line that calls a workflow of eip_repository, with the eip-ref,
    eip-version, publish-baseline and use-baseline lines that follow it in the same job. Lines inside block scalars
    are skipped. Returns (callers, unparsed): unparsed counts the `uses:` lines that name eip_repository but are not
    of the fixed form (for example with a non-ASCII character), so the checks they affect show unknown."""
    lines = split_lines(text)
    skip = block_scalar_lines(lines)
    found, unparsed = [], 0
    for index, line in enumerate(lines):
        if index in skip:
            continue
        match = USES.fullmatch(line)
        if not match:
            if "uses:" in line and eip_repository.lower() in line.lower():
                unparsed += 1
            continue
        if match.group(2).lower() != eip_repository.lower():
            continue
        ref, comment = match.group(4), (match.group(5) or "").strip(" \t")
        values = _following_values(lines, index, skip)
        state = _comment_state(comment)
        caller = {
            "file": path, "workflow": match.group(3), "sha": ref if SHA.fullmatch(ref) else None,
            "comment": comment if state == "version" else None, "commentState": state,
            "eipRef": _value_state(values.get("eip-ref"), SHA.fullmatch),
            "eipVersion": _value_state(values.get("eip-version"), parse_version),
            "publishBaseline": _flag(values.get("publish-baseline")),
            "useBaseline": _flag(values.get("use-baseline"))}
        if match.group(3) == REVIEW_WORKFLOW_FILE:
            caller["permissions"] = compare_permissions(*permissions_of(lines, index))
        found.append(caller)
    return found, unparsed


# ---------------------------------------------------------------- reading (collect)

def _file_text(gh, repo, path, ref):
    data = gh.get_json("repos/%s/contents/%s?ref=%s" % (repo, path, urllib.parse.quote(ref, safe="")))
    if not isinstance(data, dict) or data.get("encoding") != "base64" or not isinstance(data.get("content"), str):
        raise SetupError("not a file")
    try:
        raw = base64.b64decode(data["content"])
        if len(raw) > MAX_FILE_BYTES:
            raise SetupError("too large")
        return raw.decode("utf-8")
    except (binascii.Error, ValueError):
        raise SetupError("not UTF-8 text")


def read_workflows(gh, repo, branch, eip_repository):
    """The EIP callers of every workflow file on the default branch, and what could not be read."""
    out = {"callers": [], "filesRead": 0, "filesUnreadable": 0, "filesCapped": False, "workflowsError": None,
           "unparsedLines": 0}
    try:
        listing = gh.get_json("repos/%s/contents/.github/workflows?ref=%s" % (repo, urllib.parse.quote(branch, safe="")))
    except Exception:  # noqa: BLE001 - any failure of the listing is shown as "could not be read"
        out["workflowsError"] = "listing-failed"
        return out
    if not isinstance(listing, list):
        out["workflowsError"] = "listing-failed"
        return out
    names = sorted(item["name"] for item in listing if isinstance(item, dict) and item.get("type") == "file"
                   and isinstance(item.get("name"), str) and FILE_NAME.fullmatch(item["name"])
                   and isinstance(item.get("size"), int) and item["size"] <= MAX_FILE_BYTES)
    out["filesUnreadable"] = sum(1 for item in listing if isinstance(item, dict) and item.get("type") == "file"
                                 and isinstance(item.get("name"), str) and FILE_NAME.fullmatch(item["name"])
                                 and not (isinstance(item.get("size"), int) and item["size"] <= MAX_FILE_BYTES))
    if len(names) > MAX_FILES:
        out["filesCapped"], names = True, names[:MAX_FILES]
    for name in names:
        path = ".github/workflows/" + name
        try:
            text = _file_text(gh, repo, path, branch)
        except Exception:  # noqa: BLE001
            out["filesUnreadable"] += 1
            continue
        out["filesRead"] += 1
        callers, unparsed = parse_callers(path, text, eip_repository)
        out["callers"] += callers
        out["unparsedLines"] += unparsed
    return out


def read_releases(gh, eip_repository):
    """The stable releases of EIP, newest first as the API lists them, each with its tag and whether its notes have a
    Security heading. Drafts and prereleases are left out."""
    data = gh.get_json("repos/%s/releases?per_page=%d&page=1" % (eip_repository, MAX_RELEASES))
    if not isinstance(data, list):
        raise SetupError("not a list")
    out = []
    for item in data:
        if not isinstance(item, dict) or item.get("draft") is not False or item.get("prerelease") is not False:
            continue
        tag = item.get("tag_name")
        if not stable(tag):
            continue
        body = item.get("body") if isinstance(item.get("body"), str) else ""
        out.append({"tag": tag, "security": any(SECURITY_HEADING.fullmatch(line) for line in split_lines(body))})
    return out


def read_tags(gh, eip_repository):
    """{tag: commit SHA} of every EIP tag that looks like a version, from the matching-refs endpoint, which lists all
    tags (not only the newest 100). An annotated tag points at a tag object, which is resolved to its commit for at
    most MAX_TAG_LOOKUPS tags, highest versions first."""
    data = gh.get_json("repos/%s/git/matching-refs/tags" % eip_repository)
    if not isinstance(data, list):
        raise SetupError("not a list")
    out, annotated = {}, []
    for item in data[:MAX_TAGS]:
        obj = item.get("object") if isinstance(item, dict) else None
        ref = item.get("ref") if isinstance(item, dict) else None
        if not (isinstance(obj, dict) and isinstance(ref, str) and ref.startswith("refs/tags/")):
            continue
        name, sha = ref[len("refs/tags/"):], obj.get("sha")
        if not parse_version(name) or not isinstance(sha, str) or not SHA.fullmatch(sha):
            continue
        if obj.get("type") == "commit":
            out[name] = sha
        elif obj.get("type") == "tag":
            annotated.append((name, sha))
    for name, sha in sorted(annotated, key=lambda ns: parse_version(ns[0])[:3], reverse=True)[:MAX_TAG_LOOKUPS]:
        try:
            tag = gh.get_json("repos/%s/git/tags/%s" % (eip_repository, sha))
        except Exception:  # noqa: BLE001 - an unresolved tag is left out
            continue
        target = tag.get("object") if isinstance(tag, dict) else None
        if isinstance(target, dict) and target.get("type") == "commit" and isinstance(target.get("sha"), str) \
                and SHA.fullmatch(target["sha"]):
            out[name] = target["sha"]
    return out


def read_baseline(gh, repo, prefix, days, now):
    """"found" with its time when an unexpired <prefix>-baseline artefact is younger than days, "none", or "unknown"."""
    try:
        data = gh.get_json("repos/%s/actions/artifacts?name=%s-baseline&per_page=10&page=1" % (repo, prefix))
    except Exception:  # noqa: BLE001
        return {"state": "unknown", "createdAt": None}
    items = data.get("artifacts") if isinstance(data, dict) else None
    if not isinstance(items, list):
        return {"state": "unknown", "createdAt": None}
    cutoff = now - datetime.timedelta(days=days)
    times = []
    for item in items:
        if not isinstance(item, dict):
            continue
        created = item.get("created_at")
        if item.get("name") == prefix + "-baseline" and item.get("expired") is False and isinstance(created, str) \
                and UTC_TIME.fullmatch(created):
            when = datetime.datetime.strptime(created, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=datetime.timezone.utc)
            if when >= cutoff:
                times.append(created)
    return {"state": "found", "createdAt": max(times)} if times else {"state": "none", "createdAt": None}


def _protects(rules):
    for rule in rules if isinstance(rules, list) else []:
        params = rule.get("parameters") if isinstance(rule, dict) else None
        if rule.get("type") == "file_path_restriction" and isinstance(params, dict):
            paths = params.get("restricted_file_paths")
            if isinstance(paths, list) and any(p in PROTECTING_PATHS for p in paths if isinstance(p, str)):
                return True
    return False


def read_ruleset(gh, repo):
    """"pass" when an active push ruleset restricts the workflow files; "none" when no readable one does; "unknown"
    when the rulesets could not be read. Classic branch protection and code owners are not readable by the run's token."""
    try:
        listing = gh.get_json("repos/%s/rulesets?targets=push&includes_parents=true&per_page=100&page=1" % repo)
        if not isinstance(listing, list):
            return {"state": "unknown"}
        ids = [item["id"] for item in listing if isinstance(item, dict) and isinstance(item.get("id"), int)
               and not isinstance(item.get("id"), bool) and item.get("target") in (None, "push")
               and item.get("enforcement") in (None, "active")][:MAX_RULESETS]
        for ruleset_id in ids:
            detail = gh.get_json("repos/%s/rulesets/%d" % (repo, ruleset_id))
            if isinstance(detail, dict) and detail.get("target") == "push" and detail.get("enforcement") == "active" \
                    and _protects(detail.get("rules")):
                return {"state": "pass"}
    except Exception:  # noqa: BLE001
        return {"state": "unknown"}
    return {"state": "none"}


def read_setup(gh, repo, branch, eip_repository, prefix, days, now):
    """The "setup" part of the records document. Nothing here fails the run: what cannot be read is kept as unknown."""
    setup = {"branch": branch, "eipRepository": eip_repository}
    setup.update(read_workflows(gh, repo, branch, eip_repository))
    try:
        setup["releases"] = read_releases(gh, eip_repository)
    except Exception:  # noqa: BLE001 - a private mirror whose releases the token cannot read
        setup["releases"] = None
    try:
        setup["tags"] = read_tags(gh, eip_repository)
    except Exception:  # noqa: BLE001
        setup["tags"] = None
    setup["guide"] = None
    latest = latest_release(setup["releases"])
    if latest:
        major, minor = key(latest["tag"])[:2]
        try:
            data = gh.get_json("repos/%s/contents/docs/upgrade-to-%d.%d.md?ref=%s" % (
                eip_repository, major, minor, urllib.parse.quote(latest["tag"], safe="")))
            setup["guide"] = {"tag": latest["tag"], "exists": isinstance(data, dict) and data.get("type") == "file"}
        except Exception:  # noqa: BLE001
            setup["guide"] = {"tag": latest["tag"], "exists": False}
    setup["baseline"] = read_baseline(gh, repo, prefix, days, now)
    setup["ruleset"] = read_ruleset(gh, repo)
    return setup


# ---------------------------------------------------------------- validation (build)

def _permissions_ok(perms):
    if perms is None:
        return True
    return (isinstance(perms, dict) and perms.get("status") in STATUSES
            and all(isinstance(perms.get(k), list) and all(s in SCOPES for s in perms[k]) for k in ("missing", "extra"))
            and perms.get("reason") in (None, "no-permissions", "unreadable-permissions")
            and isinstance(perms.get("granted", {}), dict)
            and all(k in perms["extra"] and v in LEVELS for k, v in perms.get("granted", {}).items()))


def _pin_ok(c):
    return ((c.get("sha") is None or (isinstance(c["sha"], str) and SHA.fullmatch(c["sha"]) is not None))
            and (c.get("comment") is None or parse_version(c["comment"]) is not None)
            and c.get("commentState") in ("missing", "invalid", "version"))


def _inputs_ok(c):
    eip_ref = c.get("eipRef")
    return ((eip_ref in ("absent", "other") or (isinstance(eip_ref, str) and SHA.fullmatch(eip_ref) is not None))
            and (c.get("eipVersion") in ("absent", "other") or parse_version(c.get("eipVersion")) is not None)
            and c.get("publishBaseline") in (True, False, None) and c.get("useBaseline") in (True, False, None))


def _caller_ok(c):
    """True for a caller of the shape parse_callers writes, with every value of its fixed form."""
    return (isinstance(c, dict) and isinstance(c.get("file"), str) and WORKFLOW_PATH.fullmatch(c["file"]) is not None
            and isinstance(c.get("workflow"), str) and FILE_NAME.fullmatch(c["workflow"]) is not None
            and _pin_ok(c) and _inputs_ok(c) and _permissions_ok(c.get("permissions")))


def clean_templates(value):
    """What the newest trusted review record says about the template files: a state (in-sync, drifted, missing, unknown,
    not-used, or none when no record has a result) and at most 6 files, each of a fixed form."""
    value = value if isinstance(value, dict) else {}
    files = []
    for entry in value.get("files") if isinstance(value.get("files"), list) else []:
        entry = entry if isinstance(entry, dict) else {}
        path = entry.get("path") if isinstance(entry.get("path"), str) and TEMPLATE_PATH.fullmatch(entry["path"]) else None
        if path and len(files) < 6 and path not in [f["path"] for f in files]:
            files.append({"path": path, "source": "repo-file" if entry.get("source") == "repo-file" else "policy",
                          "status": entry.get("status") if entry.get("status") in TEMPLATE_STATUSES else "Unknown",
                          "reason": entry.get("reason") if entry.get("reason") in TEMPLATE_REASONS else None})
    return {"state": value.get("state") if value.get("state") in TEMPLATE_STATES else "none", "files": files}


def controls_version(setup):
    """The release tag that the controls caller passes as `eip-version`, or None when no caller of the controls workflow
    passes one in the tag form (an expression is not read). Without it the controls box that writes the template files is
    not offered."""
    for caller in (setup or {}).get("callers") or []:
        if caller["workflow"] == CONTROLS_WORKFLOW_FILE and isinstance(caller.get("eipVersion"), str) \
                and TAG.fullmatch(caller["eipVersion"]):
            return caller["eipVersion"]
    return None


def templates_state(record):
    """The template state of one projected review record (see eip-dashboard-issue.py project), or the none state."""
    templates = (record or {}).get("templates")
    if not isinstance(templates, dict):
        return {"state": "none", "files": []}
    status = {"InSync": "in-sync", "Drifted": "drifted", "Missing": "missing", "Unknown": "unknown",
              "NotUsed": "not-used"}.get(templates.get("status"), "none")
    return clean_templates({"state": status, "files": templates.get("files")})


def clean_setup(value):
    """The setup part with values of a fixed form only, or None when it is missing or not an object."""
    if not isinstance(value, dict):
        return None
    releases = value.get("releases")
    releases = None if not isinstance(releases, list) else [
        {"tag": r["tag"], "security": r.get("security") is True} for r in releases[:MAX_RELEASES]
        if isinstance(r, dict) and stable(r.get("tag"))]
    tags = value.get("tags")
    tags = None if not isinstance(tags, dict) else {
        k: v for k, v in list(tags.items())[:MAX_TAGS] if parse_version(k) and isinstance(v, str) and SHA.fullmatch(v)}
    guide = value.get("guide")
    guide = guide if isinstance(guide, dict) and stable(guide.get("tag")) and isinstance(guide.get("exists"), bool) else None
    baseline = value.get("baseline") if isinstance(value.get("baseline"), dict) else {}
    created = baseline.get("createdAt")
    created = created if isinstance(created, str) and UTC_TIME.fullmatch(created) else None
    state = baseline.get("state") if baseline.get("state") in ("found", "none", "unknown") else "unknown"
    if state == "found" and created is None:  # a found baseline without a valid time is not shown as found
        state = "unknown"
    baseline = {"state": state, "createdAt": created}
    ruleset = value.get("ruleset") if isinstance(value.get("ruleset"), dict) else {}

    def count(name):
        v = value.get(name)
        return v if isinstance(v, int) and not isinstance(v, bool) and 0 <= v <= 10 ** 6 else 0
    return {"templates": clean_templates(value.get("templates")),
            "callers": [c for c in (value.get("callers") or [])[:MAX_FILES * 10] if _caller_ok(c)]
            if isinstance(value.get("callers"), list) else [],
            "workflowsError": "listing-failed" if value.get("workflowsError") else None,
            "filesRead": count("filesRead"), "filesUnreadable": count("filesUnreadable"),
            "unparsedLines": count("unparsedLines"),
            "filesCapped": value.get("filesCapped") is True, "releases": releases, "tags": tags, "guide": guide,
            "baseline": baseline, "ruleset": {"state": ruleset.get("state") if ruleset.get("state") in ("pass", "none") else "unknown"}}


# ---------------------------------------------------------------- currency and checks

def latest_release(releases):
    """The highest stable release (prereleases and drafts are never in the list), or None."""
    usable = [r for r in releases or [] if stable(r.get("tag"))]
    return max(usable, key=lambda r: key(r["tag"])) if usable else None


def pinned(caller, tags):
    """(tag state, version or None) of one caller. The version is the release whose tag points at the pinned commit
    when the tags are readable, so a comment that names another release never decides it."""
    sha = caller.get("sha")
    if sha is None:
        return "not-a-release", None
    if tags is None:
        return "unknown", plain(caller["comment"]) if caller.get("comment") else None
    by_sha = sorted((t for t, s in tags.items() if s == sha and stable(t)), key=key)
    actual = plain(by_sha[-1]) if by_sha else None
    comment = caller.get("comment")
    if comment:
        named = [s for t, s in tags.items() if plain(t) == plain(comment) and parse_version(t)[3] is None]
        if named and sha in named:
            return "verified", plain(comment)
        if named:
            return "mismatch", actual
    return ("derived", actual) if actual else ("not-a-release", None)


def currency(setup):
    """The EIP version currency of the review callers (callers of eip-pr-review.yml) against the latest release."""
    reviews = [c for c in setup["callers"] if c["workflow"] == REVIEW_WORKFLOW_FILE]
    latest = latest_release(setup["releases"])
    out = {"latest": latest["tag"] if latest else None, "running": None, "file": None, "sha": None, "state": "unknown",
           "behind": 0, "security": False, "reason": None, "guide": False}
    if setup["releases"] is None:
        out["reason"] = "releases-unreadable"
    elif not setup["releases"]:
        out["reason"] = "no-releases"
    if not reviews:
        out["reason"] = out["reason"] or ("workflows-unreadable" if setup["workflowsError"] else "no-review-caller")
        return out
    versions = [(pinned(c, setup["tags"])[1], c) for c in reviews]
    known = [(v, c) for v, c in versions if v]
    if not known:
        out["reason"] = out["reason"] or "not-a-release"
        out["file"], out["sha"] = reviews[0]["file"], reviews[0].get("sha")
        return out
    running, caller = min(known, key=lambda vc: key(vc[0]))
    out.update(running=running, file=caller["file"], sha=caller.get("sha"))
    if latest is None:
        return out
    run_key, latest_key = key(running), key(latest["tag"])
    newer = [r for r in setup["releases"] if run_key < key(r["tag"]) <= latest_key]
    out["behind"] = len({key(r["tag"]) for r in newer})
    out["security"] = any(r["security"] for r in newer)
    if run_key >= latest_key:
        out["state"] = "current"
    elif run_key[:2] == latest_key[:2]:
        out["state"] = "patch"
    else:
        out["state"] = "minor"
    guide = setup.get("guide")
    out["guide"] = bool(guide and guide["exists"] and guide["tag"] == latest["tag"] and run_key[:2] != latest_key[:2])
    return out


def _pin_problems(caller, tags):
    """Plain-English problems of one caller's pin; each names only validated values."""
    problems, f = [], "`%s`" % caller["file"]
    state, actual = pinned(caller, tags)
    if caller.get("sha") is None:
        problems.append("%s pins a branch or tag name, not a full 40-character commit SHA" % f)
    if caller["commentState"] == "missing":
        problems.append("%s has no version comment (such as `# v1.8.0`) after its pin" % f)
    elif caller["commentState"] == "invalid":
        problems.append("%s has a comment after its pin that is not a version number" % f)
    elif state == "mismatch":
        problems.append("%s names release %s in its comment, but its pinned commit is %s" % (
            f, plain(caller["comment"]), ("release " + actual) if actual else "not that release's commit"))
    if caller.get("sha") is not None and state == "not-a-release":
        problems.append("%s pins a commit that is not the commit of an EIP release tag" % f)
    if caller["eipRef"] == "other":
        problems.append("%s sets `eip-ref` to something other than a full commit SHA" % f)
    elif caller["eipRef"] != "absent" and caller.get("sha") and caller["eipRef"] != caller["sha"]:
        problems.append("%s sets `eip-ref` to another commit than its `uses:` line" % f)
    if caller["eipVersion"] == "other":
        problems.append("%s sets `eip-version` to something that is not a version" % f)
    elif caller["eipVersion"] != "absent" and caller.get("comment") and plain(caller["eipVersion"]) != plain(caller["comment"]):
        problems.append("%s sets `eip-version` to release %s but its comment names release %s" % (
            f, plain(caller["eipVersion"]), plain(caller["comment"])))
    return problems


def _no_callers(setup):
    if setup["workflowsError"]:
        return "the workflow files on the default branch could not be read"
    return None


def _check_pins(setup, days):
    callers, tags = setup["callers"], setup["tags"]
    problems = [p for c in callers for p in _pin_problems(c, tags)]
    if not callers:
        return "unknown", [_no_callers(setup) or "no workflow file on the default branch calls an EIP workflow"]
    if problems:
        return "fail", problems
    if tags is None:
        return "unknown", ["every pin is a full commit SHA with a version comment, but the EIP release tags could not be "
                           "read to confirm that each comment names its commit"]
    return "pass", ["%s pinned to the commit of the release in its comment" % (
        "the EIP workflow call is" if len(callers) == 1 else "each of the %d EIP workflow calls is" % len(callers))]


def _files(files):
    return ", ".join("`%s`" % f for f in sorted(set(files)))


def _check_same_release(setup, days):
    versions = {}
    for c in setup["callers"]:
        versions.setdefault(pinned(c, setup["tags"])[1], []).append(c["file"])
    if not versions:
        return "unknown", [_no_callers(setup) or "no workflow file on the default branch calls an EIP workflow"]
    if None in versions:
        return "unknown", ["the release of %s is not known" % _files(versions[None])]
    if len(versions) > 1:
        return "fail", ["%s pin%s release %s" % (_files(files), "s" if len(set(files)) == 1 else "", v)
                        for v, files in sorted(versions.items(), key=lambda vf: key(vf[0]))]
    return "pass", ["every EIP workflow call pins release %s" % next(iter(versions))]


def _reviews(setup):
    return [c for c in setup["callers"] if c["workflow"] == REVIEW_WORKFLOW_FILE]


def _permission_details(c, p):
    details = []
    if p["reason"] == "no-permissions":
        details.append("`%s` sets no permissions, so the repository's default token permissions apply, which this run "
                       "cannot read" % c["file"])
    elif p["reason"]:
        details.append("the permissions of `%s` are not in a form this check reads" % c["file"])
    if p["missing"]:
        details.append("`%s` does not grant %s, which the review needs" % (
            c["file"], ", ".join("`%s: %s`" % (s, TEMPLATE_PERMISSIONS[s]) for s in p["missing"])))
    for scope in p["extra"]:
        granted = (p.get("granted") or {}).get(scope, "write")
        template = ("the template grants `%s: %s`" % (scope, TEMPLATE_PERMISSIONS[scope]) if scope in TEMPLATE_PERMISSIONS
                    else "the template does not grant `%s`" % scope)
        details.append("`%s` grants `%s: %s`; %s" % (c["file"], scope, granted, template))
    return details


def _check_review_permissions(setup, days):
    reviews = _reviews(setup)
    if not reviews:
        return "unknown", [_no_callers(setup) or "no workflow file calls `eip-pr-review.yml`"]
    unread = {"status": "unknown", "missing": [], "extra": [], "granted": {}, "reason": "unreadable-permissions"}
    perms = [(c, c.get("permissions") or unread) for c in reviews]
    statuses = [p["status"] for _, p in perms]
    details = [d for c, p in perms for d in _permission_details(c, p)]
    status = "fail" if "fail" in statuses else ("unknown" if "unknown" in statuses else "pass")
    return status, details or [
        "grants exactly `contents: read`, `pull-requests: write`, `issues: write` and `security-events: write`"]


def _check_baseline(setup, days):
    reviews = _reviews(setup)
    publish = [c.get("publishBaseline") for c in reviews]
    baseline = setup["baseline"]
    if not reviews:
        return "unknown", [_no_callers(setup) or "no workflow file calls `eip-pr-review.yml`"]
    if True in publish and baseline["state"] == "found":
        return "pass", ["the newest baseline was published on %s" % datetime.datetime.strptime(
            baseline["createdAt"], "%Y-%m-%dT%H:%M:%SZ").strftime("%d %b %Y")]
    if True in publish and baseline["state"] == "none":
        return "fail", ["`publish-baseline` is set, but no baseline from the last %d days was found; the review caller "
                        "needs a `push` trigger on the default branch" % days]
    if True in publish:
        return "unknown", ["the baseline artefacts could not be listed"]
    if None in publish:
        return "unknown", ["`publish-baseline` is set by an expression, which this check cannot read"]
    if True in [c.get("useBaseline") for c in reviews]:
        return "fail", ["`use-baseline` is set, but no review caller sets `publish-baseline`, so there is no baseline "
                        "to use"]
    return "not-used", ["`publish-baseline` is not set, so new findings are not told apart from existing ones"]


def _check_workflow_protection(setup, days):
    state = setup["ruleset"]["state"]
    if state == "pass":
        return "pass", ["an active push ruleset restricts changes to `.github/workflows/`"]
    if state == "none":
        return "unknown", ["no push ruleset restricts `.github/workflows/`; classic branch protection or code owners may "
                           "protect it, and the run's token cannot read those"]
    return "unknown", ["the push rulesets could not be read"]


TEMPLATE_REASON_WORDS = {
    "base-unavailable": "the base commit was not in the review's checkout, so the file could not be read",
    "too-large": "the file is over 512 KB",
    "no-required-section": "the repository's own template has no required section"}
BOX = 'Write the PR template and issue forms'
# Why the repository's own template is Drifted, by the reason code the review records.
OWN_FILE_DRIFT_WORDS = {"no-required-section": "has no required section (`no-required-section`)",
                        "too-large": "is over 512 KB (`too-large`)"}


def _template_fix(setup, policy_files, own_files):
    """What to do about differing template files, in plain words; the box is named only when it is offered."""
    parts = []
    if policy_files:
        if controls_version(setup):
            parts.append('tick "%s" in the EIP dashboard controls issue to open a pull request that writes %s' % (
                BOX, "it" if len(policy_files) == 1 else "them"))
        else:
            parts.append('add `eip-version: <the release tag of your EIP pin>` to the controls caller to get the box "%s", '
                         "or run `ReviewHost --render-templates` and open a pull request by hand" % BOX)
    if own_files:
        parts.append("EIP never writes the repository's own pull request template (`templates.pullRequest.source: "
                     "repo-file`; the box refuses it with the reason code `templates-repo-file`), so add or fix that "
                     "file by pull request")
    return "; ".join(parts)


def _check_templates(setup, days):
    templates = setup["templates"]
    state, files = templates["state"], templates["files"]
    if state == "in-sync":
        return "pass", ["the pull request template and the issue forms match the `templates` policy section, as the newest "
                        "review record says"]
    if state in ("drifted", "missing"):
        policy_files = [f for f in files if f["source"] == "policy" and f["status"] in ("Drifted", "Missing")]
        own_files = [f for f in files if f["source"] == "repo-file" and f["status"] in ("Drifted", "Missing")]
        words = ["`%s` %s" % (f["path"], "is missing" if f["status"] == "Missing" else "differs from the policy")
                 for f in policy_files]
        words += ["the repository's own template `%s` %s" % (f["path"], "is missing" if f["status"] == "Missing"
                                                              else OWN_FILE_DRIFT_WORDS.get(f["reason"], "differs"))
                  for f in own_files]
        head = "the files that the `templates` policy section manages differ from it" + (
            ": " + ", ".join(words) if words else "")
        return "fail", [head, _template_fix(setup, policy_files, own_files) or
                        "change the `templates` policy section or the files so that they agree"]
    if state == "unknown":
        reasons = sorted({TEMPLATE_REASON_WORDS[f["reason"]] for f in files if f["reason"]})
        return "unknown", ["the newest review could not compare the files with the policy" + (
            " (%s)" % "; ".join(reasons) if reasons else "")]
    if state == "not-used":
        return "not-used", ["the policy has no `templates` section, so no files are compared"]
    return "unknown", ["no review record that was read carries a template result, for example because no review ran or the "
                       "reviews run an EIP release that does not report it"]


CHECKS = (("pins", _check_pins), ("same-release", _check_same_release),
          ("review-permissions", _check_review_permissions), ("baseline", _check_baseline),
          ("workflow-protection", _check_workflow_protection), ("templates", _check_templates))


AFFECTED_BY_UNPARSED = ("pins", "same-release", "review-permissions", "baseline")


def unparsed_words(count):
    return ("%d `uses:` line%s that name%s the EIP repository could not be read (not of the fixed form, for example "
            "with a non-ASCII character)" % (count, "" if count == 1 else "s", "s" if count == 1 else ""))


def checks(setup, days):
    """The setup checks, in a fixed order: id, status (pass, fail, unknown, not-used) and plain-English details. A
    `uses:` line naming EIP that could not be read makes a passing or unused check unknown, never pass."""
    out = []
    for check_id, run in CHECKS:
        status, details = run(setup, days)
        if setup.get("unparsedLines") and check_id in AFFECTED_BY_UNPARSED:
            details = details + [unparsed_words(setup["unparsedLines"])]
            status = "unknown" if status in ("pass", "not-used") else status
        out.append({"id": check_id, "status": status, "details": details})
    return out


# ---------------------------------------------------------------- rendering

CHECK_TITLES = {
    "pins": "Pins are full commit SHAs with a matching version comment",
    "same-release": "Every EIP workflow call pins the same release",
    "review-permissions": "The review caller grants the template's permissions",
    "baseline": "A baseline is published",
    "workflow-protection": "Workflow files are protected by a push ruleset",
    "templates": "PR template and issue forms match the policy"}
STATUS_WORDS = {"pass": "pass", "fail": "**fail**", "unknown": "unknown (could not be checked)", "not-used": "not used"}
REASON_WORDS = {
    "releases-unreadable": "the EIP releases could not be read (for example from a private mirror)",
    "workflows-unreadable": "the workflow files on the default branch could not be read",
    "no-releases": "the EIP repository has no releases",
    "no-review-caller": "no workflow file on the default branch calls `eip-pr-review.yml`",
    "not-a-release": "the review caller's pinned commit is not the commit of an EIP release tag"}


class Links:
    def __init__(self, server, eip_repository, eip_ref, repository=None):
        self.base = "%s/%s" % (server, eip_repository)
        # The controls issue is found by its label, so the link works before the issue exists or is renumbered.
        self.controls_issue = ("%s/%s/issues?q=is%%3Aissue+is%%3Aopen+label%%3Aeip-dashboard-controls" % (server, repository)
                               if repository else None)
        self.docs = "%s/blob/%s/docs/dashboard-issue.md" % (self.base, eip_ref)

    def release(self, version):
        return "[%s](%s/releases/tag/v%s)" % (version, self.base, version)

    def commit(self, sha):
        return "[commit %s](%s/commit/%s)" % (sha[:7], self.base, sha)

    def guide(self, tag):
        major, minor = key(tag)[:2]
        return "%s/blob/%s/docs/upgrade-to-%d.%d.md" % (self.base, tag, major, minor)


def currency_line(cur, links):
    """One plain-English line about the EIP version, or None when nothing is known."""
    if cur["running"] is None:
        return None
    where = "in `%s`%s" % (cur["file"], ", " + links.commit(cur["sha"]) if cur["sha"] else "")
    latest = plain(cur["latest"]) if cur["latest"] else None
    if latest is None:
        why = "the EIP repository has no releases" if cur["reason"] == "no-releases" else \
            "the latest EIP release could not be read"
        return "You run EIP %s (%s); %s." % (links.release(cur["running"]), where, why)
    if cur["state"] == "current":
        return "You run EIP %s (%s), the latest release." % (links.release(cur["running"]), where)
    upgrade = " ([upgrade guide](%s))" % links.guide(cur["latest"]) if cur["guide"] else ""
    security = " At least one release since yours fixes a security problem." if cur["security"] else ""
    return "You run EIP %s (%s); %s is out, %d release%s newer%s.%s" % (
        links.release(cur["running"]), where, links.release(latest), cur["behind"], "" if cur["behind"] == 1 else "s",
        upgrade, security)


def needs_you_items(setup, days, links):
    """The "Needs you now" lines of step 3: an outdated EIP version and each failed setup check."""
    items, cur = [], currency(setup)
    if cur["state"] == "minor" or (cur["state"] == "patch" and cur["security"]):
        items.append(currency_line(cur, links))
    for check in checks(setup, days):
        if check["status"] == "fail" and check["id"] == "templates":
            items.append("Setup check failed: %s. %s; %s. [What this check means](%s#setup-checks)%s" % (
                CHECK_TITLES[check["id"]], check["details"][0][0].upper() + check["details"][0][1:], check["details"][1],
                links.docs, " Open the [controls issue](%s)." % links.controls_issue if links.controls_issue
                and controls_version(setup) else ""))
        elif check["status"] == "fail":
            items.append("Setup check failed: %s. %s. [What this check means](%s#setup-checks)" % (
                CHECK_TITLES[check["id"]], check["details"][0][0].upper() + check["details"][0][1:], links.docs))
    return items


def _folded(summary, body):
    return ["<details>", "<summary><b>%s</b></summary>" % summary, ""] + body + ["</details>", ""]


def section_currency(setup, links):
    cur = currency(setup)
    if cur["running"] is None:
        summary = "EIP version: unknown"
    elif cur["latest"] is None:
        summary = "EIP version: %s, %s" % (cur["running"], "the EIP repository has no releases"
                                             if cur["reason"] == "no-releases" else "latest release unknown")
    elif cur["state"] == "current":
        summary = "EIP version: %s, the latest release" % cur["running"]
    else:
        summary = "EIP version: you run %s; %s is out" % (cur["running"], plain(cur["latest"]))
    body = ["Compares the EIP release that your review workflow pins with the newest EIP release. A pin is the commit "
            "SHA (the 40-character id of a commit) after `@` on a `uses:` line, with the release named in a comment such "
            "as `# v1.8.0`. Prereleases (versions with a suffix such as `-rc.1`) are not counted as the newest release. "
            "[How this is read](%s#version-currency)." % links.docs, ""]
    line = currency_line(cur, links)
    body += [line if line else "The EIP version is unknown: %s." % REASON_WORDS.get(cur["reason"], "it could not be read"), ""]
    if setup["callers"]:
        body += ["| Workflow file | Calls | Pinned commit | Release |", "| --- | --- | --- | --- |"]
        for c in setup["callers"]:
            state, version = pinned(c, setup["tags"])
            release = links.release(version) if version else "not a release"
            if state == "unknown" and version:
                release += " (from the comment; the tags could not be read)"
            body.append("| `%s` | `%s` | %s | %s |" % (c["file"], c["workflow"],
                                                      links.commit(c["sha"]) if c.get("sha") else "not a commit SHA", release))
        body.append("")
    if setup["filesCapped"] or setup["filesUnreadable"]:
        body += ["%d workflow file%s could not be read%s." % (
            setup["filesUnreadable"], "" if setup["filesUnreadable"] == 1 else "s",
            "; only the first %d files were read" % MAX_FILES if setup["filesCapped"] else ""), ""]
    if setup.get("unparsedLines"):
        body += ["%s, so the table may be incomplete." % (unparsed_words(setup["unparsedLines"])[0].upper()
                                                          + unparsed_words(setup["unparsedLines"])[1:]), ""]
    return _folded(summary, body)


def section_checks(setup, days, links):
    results = checks(setup, days)
    totals = {s: sum(1 for r in results if r["status"] == s) for s in STATUSES}
    summary = "Setup checks: %s" % ", ".join("%d %s" % (totals[s], w) for s, w in (
        ("pass", "pass"), ("fail", "fail"), ("unknown", "unknown"), ("not-used", "not used")) if totals[s])
    body = ["Checks of how EIP is set up in this repository, read from the workflow files on the default branch and the "
            "GitHub API. Unknown means the run's token cannot read what the check needs; it is not a failure. [What each "
            "check means](%s#setup-checks)." % links.docs, "", "| Check | Result | Detail |", "| --- | --- | --- |"]
    for r in results:
        body.append("| %s | %s | %s |" % (CHECK_TITLES[r["id"]], STATUS_WORDS[r["status"]],
                                         "; ".join(d.replace("|", "\\|") for d in r["details"])))
    return _folded(summary, body + [""])
