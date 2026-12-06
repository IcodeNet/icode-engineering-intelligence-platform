"""The hidden marker that finds the sticky EIP comment of a pull request.

Each review keeps one sticky comment, found again by the marker on its first line. The comment key names the review, so two
reviews of one pull request (for example a review with a released EIP and a self-test of the pull request's own code) keep a
comment each instead of replacing each other's:

  - no key (the default): `<!-- REVIEW_HOST_REPORT -->`, the marker every earlier comment carries, so an existing comment
    is found and updated after an upgrade;
  - a key of letters, digits and '-', at most 40 characters: `<!-- REVIEW_HOST_REPORT:<key> -->`.

A comment belongs to a review only when github-actions[bot] wrote it and its body starts with that review's marker; with no
key, a bot comment of the oldest layout counts too, which carries LEGACY_SIGNATURE and no marker of any review (MARKER_PREFIX).
No marker is a prefix of another, so a review never finds the comment of a review with another key, and a person's comment
that quotes a marker is never edited. A keyed comment never carries LEGACY_SIGNATURE (build-pr-comment.sh and
publish-fork-comment.py reword it), and no default or other marker after its first line (build-pr-comment.sh writes
`&lt;!-- REVIEW_HOST_REPORT`; publish-fork-comment.py escapes every `<`), because EIP 1.7.0 and earlier claim any bot comment
with that text, and any comment with the default marker, as their own.
build-pr-comment.sh and upsert-sticky-comment.js build the same markers. Standard library only.
"""
import re

DEFAULT_MARKER = "<!-- REVIEW_HOST_REPORT -->"
MARKER_PREFIX = "<!-- REVIEW_HOST_REPORT"
LEGACY_SIGNATURE = "EIP Review Report"
KEY_PATTERN = re.compile(r"[A-Za-z0-9-]{1,40}")


def valid_key(key):
    """True for an empty key (the default marker) and for a key of letters, digits and '-', at most 40 characters."""
    return key == "" or (isinstance(key, str) and KEY_PATTERN.fullmatch(key) is not None)


def marker(key=""):
    """The marker of the comment key; raises ValueError for a key that valid_key refuses."""
    key = key or ""
    if not valid_key(key):
        raise ValueError("the comment key must be letters, digits and '-', at most 40 characters")
    return DEFAULT_MARKER if key == "" else f"<!-- REVIEW_HOST_REPORT:{key} -->"


def without_legacy_signature(text, key):
    """For a keyed comment: the report title line `# EIP Review Report` becomes `# EIP review (<key>)`, and any other
    LEGACY_SIGNATURE becomes `EIP review report`. With no key the text is returned as it is."""
    if not key:
        return text
    marker(key)  # validates the key
    lines = [f"# EIP review ({key})" if line.rstrip("\r") == "# " + LEGACY_SIGNATURE else line for line in text.split("\n")]
    return "\n".join(lines).replace(LEGACY_SIGNATURE, "EIP review report")
