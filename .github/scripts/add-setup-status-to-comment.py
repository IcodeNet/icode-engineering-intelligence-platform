#!/usr/bin/env python3
"""Append the Setup status block to pr-comment.md when this is the first EIP comment on the pull request.

Values arrive through the environment:
  EIP_SS_COMMENTS_PATH     JSON list of the pull request's comments, each {"userType": ..., "body": ...}
  EIP_SS_COMMENT_PATH      the comment body that the sticky step posts (pr-comment.md)
  EIP_SS_MD_PATH           the Setup status block (setup-status.md)
  EIP_SS_NEEDS_ATTENTION   number of rows that need attention

The block is added only when at least one row needs attention, no EIP comment exists yet (the sticky step then creates one
and later runs update it without the block), the comment is a regular file with the report marker, and the result stays
under the comment size limit. Prints the decision and never fails the run.
"""
import json
import os
import sys

MARKER = "<!-- REVIEW_HOST_REPORT -->"
LEGACY_SIGNATURE = "EIP Review Report"
MAX_BODY = 60000


def env(name):
    return os.environ.get(name, "").strip()


def has_eip_comment(comments):
    for comment in comments:
        body = comment.get("body") or ""
        if MARKER in body or (comment.get("userType") == "Bot" and LEGACY_SIGNATURE in body):
            return True
    return False


def decide(comments, needs_attention, comment_text, block):
    """Return (new comment text or None, reason)."""
    if needs_attention <= 0:
        return None, "no row needs attention"
    if has_eip_comment(comments):
        return None, "an EIP comment exists; Setup status stays in the job summary"
    if MARKER not in comment_text:
        return None, "the comment has no report marker"
    if len(comment_text) + len(block) > MAX_BODY:
        return None, "the comment is too long"
    return comment_text.rstrip() + "\n\n" + block, "added Setup status to the first EIP comment"


def main():
    try:
        needs = int(env("EIP_SS_NEEDS_ATTENTION") or "0")
    except ValueError:
        needs = 0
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
    new_text, reason = decide([c for c in comments if isinstance(c, dict)], needs, text, block)
    if new_text is not None:
        with open(comment_path, "w", encoding="utf-8") as handle:
            handle.write(new_text)
    print("Setup status comment step: " + reason + ".")
    return 0


if __name__ == "__main__":
    sys.exit(main())
