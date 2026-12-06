#!/usr/bin/env python3
"""Append the Setup status block to pr-comment.md when this is the first EIP comment on the pull request.

Values arrive through the environment:
  EIP_SS_COMMENTS_PATH     JSON list of the pull request's comments, each {"userType": ..., "login": ..., "body": ...}
  EIP_SS_COMMENT_PATH      the comment body that the sticky step posts (pr-comment.md)
  EIP_SS_MD_PATH           the Setup status block (setup-status.md)
  EIP_SS_NEEDS_ATTENTION   number of rows that need attention
  EIP_SS_COMMENT_KEY       the comment-key input: empty for the default marker, or the key of this review's marker
                           (eip_comment_marker.py); only comments with this review's marker count as its EIP comment

The block is added only when at least one row needs attention, no EIP comment exists yet (the sticky step then creates one
and later runs update it without the block), the comment is a regular file with the report marker, and the result stays
under the comment size limit. Prints the decision and never fails the run.
"""
import importlib.util
import json
import os
import sys
from pathlib import Path

# The marker rule, shared with publish-fork-comment.py. Loaded by path, because python -I does not put this directory on sys.path.
_MARKER_SPEC = importlib.util.spec_from_file_location("eip_comment_marker", Path(__file__).resolve().parent / "eip_comment_marker.py")
marker_module = importlib.util.module_from_spec(_MARKER_SPEC)
_MARKER_SPEC.loader.exec_module(marker_module)

MARKER = marker_module.DEFAULT_MARKER
LEGACY_SIGNATURE = "EIP Review Report"
BOT_LOGIN = "github-actions[bot]"
MAX_BODY = 60000


def env(name):
    return os.environ.get(name, "").strip()


def has_eip_comment(comments, marker=MARKER):
    """True when github-actions[bot] wrote a comment that starts with this review's marker; with the default marker, also an
    oldest-layout bot comment, which carries the legacy title and no marker of any review (the rule of upsert-sticky-comment.js)."""
    for comment in comments:
        body = comment.get("body") or ""
        if comment.get("userType") != "Bot" or comment.get("login") != BOT_LOGIN:
            continue
        if body.startswith(marker):
            return True
        if marker == MARKER and marker_module.MARKER_PREFIX not in body and LEGACY_SIGNATURE in body:
            return True
    return False


def decide(comments, needs_attention, comment_text, block, marker=MARKER):
    """Return (new comment text or None, reason)."""
    if needs_attention <= 0:
        return None, "no row needs attention"
    if has_eip_comment(comments, marker):
        return None, "an EIP comment exists; Setup status stays in the job summary"
    if not comment_text.startswith(marker):
        return None, "the comment has no report marker"
    if len(comment_text) + len(block) > MAX_BODY:
        return None, "the comment is too long"
    return comment_text.rstrip() + "\n\n" + block, "added Setup status to the first EIP comment"


def main():
    try:
        needs = int(env("EIP_SS_NEEDS_ATTENTION") or "0")
    except ValueError:
        needs = 0
    try:
        marker = marker_module.marker(env("EIP_SS_COMMENT_KEY"))
    except ValueError:
        print("Setup status comment step skipped: the comment key is not valid.")
        return 0
    comment_path, md_path = env("EIP_SS_COMMENT_PATH"), env("EIP_SS_MD_PATH")
    for path in (comment_path, md_path):
        if not path or os.path.islink(path) or not os.path.isfile(path):
            print("Setup status comment step skipped: %s is not a regular file." % (path or "a path"))
            return 0
    try:
        with open(env("EIP_SS_COMMENTS_PATH"), "r", encoding="utf-8") as handle:
            comments = json.load(handle)
        if not isinstance(comments, list):
            raise ValueError("not a list")
    except (OSError, ValueError):
        print("Setup status comment step skipped: the comment list is unreadable.")
        return 0
    with open(comment_path, "r", encoding="utf-8") as handle:
        text = handle.read()
    with open(md_path, "r", encoding="utf-8") as handle:
        block = handle.read()
    new_text, reason = decide([c for c in comments if isinstance(c, dict)], needs, text, block, marker)
    if new_text is not None:
        with open(comment_path, "w", encoding="utf-8") as handle:
            handle.write(new_text)
    print("Setup status comment step: " + reason + ".")
    return 0


if __name__ == "__main__":
    sys.exit(main())
