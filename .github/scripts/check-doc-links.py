#!/usr/bin/env python3
"""Check that relative Markdown links and heading anchors resolve.

Usage: check-doc-links.py [PATH ...]   (default: docs README.md)

A PATH is a Markdown file or a directory that is searched for *.md files.
External links (a scheme such as https:) are not fetched. A link into a
folder or a non-Markdown file must name an existing path; a link with an
anchor into a Markdown file must name a heading of that file (GitHub slug
rules, including the -1, -2 suffix for repeated headings). Links inside
fenced code blocks and single-backtick inline code are ignored. Inline links
`[text](target)`, images and reference definitions (`[label]: target`) are
checked. Exit code 1 when a link does not resolve. Standard library only.

Not covered:
- reference-style uses (`[text][label]`) are not resolved against their
  definition, and a definition with no use is checked all the same;
- HTML anchors and links (`<a href>`, `<a name>`, `id=`) are not read;
- percent-encoded fragments (`#a%20b`) are compared as written, not decoded;
- link titles in single quotes or parentheses are not recognised, so such a
  link is skipped;
- a `)` inside a link target ends the target early (use `<...>` or `%29`);
- inline code written with double backticks is not stripped, so a link inside
  it is checked.
"""
import re
import sys
from pathlib import Path

FENCE = re.compile(r"^\s*(```|~~~)")
HEADING = re.compile(r"^\s{0,3}(#{1,6})\s+(.*?)\s*#*\s*$")
INLINE_CODE = re.compile(r"`[^`\n]*`")
LINK = re.compile(r"(?<!!)\[(?:[^\]\\]|\\.)*\]\(\s*(<[^>]*>|[^)\s]*)(?:\s+\"[^\"]*\")?\s*\)")
REFDEF = re.compile(r"^\s{0,3}\[(?!\^)(?:[^\]\\]|\\.)+\]:\s*(<[^>]*>|\S+)")
IMAGE = re.compile(r"!\[(?:[^\]\\]|\\.)*\]\(\s*(<[^>]*>|[^)\s]*)")
SCHEME = re.compile(r"^[A-Za-z][A-Za-z0-9+.-]*:")


def slug(text: str) -> str:
    text = re.sub(r"\[([^\]]*)\]\([^)]*\)", r"\1", text)  # a link keeps its text
    text = text.replace("`", "").strip().lower()
    text = re.sub(r"<[^>]+>", "", text)
    text = re.sub(r"[^\w\- ]", "", text, flags=re.UNICODE)
    return text.replace(" ", "-")


def lines_outside_fences(path: Path):
    in_fence = False
    for number, line in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
        if FENCE.match(line):
            in_fence = not in_fence
            continue
        if not in_fence:
            yield number, line


def anchors(path: Path) -> set:
    found, seen = set(), {}
    for _, line in lines_outside_fences(path):
        match = HEADING.match(line)
        if not match:
            continue
        base = slug(match.group(2))
        count = seen.get(base, 0)
        seen[base] = count + 1
        found.add(base if count == 0 else f"{base}-{count}")
    return found


def split_target(target: str):
    target = target.strip()
    if target.startswith("<") and target.endswith(">"):
        target = target[1:-1]
    path, _, fragment = target.partition("#")
    return path, fragment


def check_file(path: Path, cache: dict) -> list:
    problems = []
    for number, line in lines_outside_fences(path):
        stripped = INLINE_CODE.sub("", line)
        matches = list(LINK.finditer(stripped)) + list(IMAGE.finditer(stripped))
        definition = REFDEF.match(stripped)
        if definition:
            matches.append(definition)
        for match in matches:
            raw = match.group(1)
            if not raw or SCHEME.match(raw.strip("<>")):
                continue
            target, fragment = split_target(raw)
            if target == "":
                resolved = path
            else:
                resolved = (path.parent / target).resolve()
                if not resolved.exists():
                    problems.append(f"{path}:{number}: missing file {target}")
                    continue
            if fragment and resolved.is_file() and resolved.suffix.lower() == ".md":
                if resolved not in cache:
                    cache[resolved] = anchors(resolved)
                if fragment.lower() not in cache[resolved]:
                    problems.append(f"{path}:{number}: no heading '#{fragment}' in {resolved.name}")
    return problems


def collect(paths) -> list:
    files = []
    for entry in paths:
        entry = Path(entry)
        if entry.is_dir():
            files.extend(sorted(entry.rglob("*.md")))
        elif entry.is_file():
            files.append(entry)
        else:
            print(f"not found: {entry}", file=sys.stderr)
            sys.exit(2)
    return files


def main(argv) -> int:
    files = collect(argv or ["docs", "README.md"])
    cache, problems = {}, []
    for file in files:
        problems.extend(check_file(file, cache))
    for problem in problems:
        print(problem)
    print(f"Checked {len(files)} Markdown file(s): {len(problems)} broken link(s).")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
