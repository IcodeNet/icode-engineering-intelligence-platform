#!/usr/bin/env python3
"""Keep the sticky EIP comment under the GitHub comment limit (65,536 characters) with a safety margin.

The comment carries report.md, whose Findings list has no limit of its own. When a body is longer than the budget, the
"Since last review" block (between its markers) is replaced with its one-line summary first, so the earlier run, whose
artefact is untrusted, can never push a current finding out of the comment. Then the Findings list is cut, at a whole entry, and one line says how many entries are left out and where they are (the list
includes suppressed and dismissed findings, which the `Findings (N)` summary does not count). When the
body is still too long without any finding (a fallback for an unusual report), it is cut at the last line where no
`<details>` block and no code fence is open, and a note says that the full report is in the artefact. A body within the
budget is returned as it is, so a small report reaches the comment unchanged.

Used by build-pr-comment.sh (`python3 -I eip_comment_budget.py pr-comment.md`, which rewrites the file only when it is cut)
and by publish-fork-comment.py (which loads it by path and calls trim_findings before it sanitises the report). report.md
itself is never changed. Standard library only.

Lengths are counted in UTF-16 code units, the unit of a JavaScript string length, so a character outside the Basic
Multilingual Plane counts twice and the budget holds whichever way the limit is counted.
"""
import re
import sys

# GitHub allows 65,536 characters in a comment; the margin leaves room for a block a later step may add (Setup status).
COMMENT_BUDGET = 60000

_FINDINGS_SUMMARY = re.compile(r"^<summary><strong>Findings \(\d+\)</strong></summary>$")
_ENTRY_START = "- **"
_FENCE = re.compile(r"^ {0,3}(`{3,}|~{3,})")
CUT_NOTE = "_The comment is cut here. The full report is in the `report.md` artefact of the run._"
SINCE_START = "<!-- eip-since-last-review:start -->"
SINCE_END = "<!-- eip-since-last-review:end -->"
_SINCE_SUMMARY = re.compile(r"^<summary><strong>(Since last review \(commit (?:[0-9a-f]{7}|unknown) → (?:[0-9a-f]{7}|unknown)\): [0-9]+ new, [0-9]+ fixed, [0-9]+ still open)</strong></summary>$")
SINCE_NOTE = "The details are left out to keep this comment under the GitHub size limit; they are in the `report.md` artefact of the run."


def size(text):
    """The length of text in UTF-16 code units."""
    return len(text.encode("utf-16-le", "surrogatepass")) // 2


def findings_notice(count):
    """The line that stands in for the entries left out.

    The Findings list of report.md has one entry per finding, suppressed and dismissed findings included, while its summary
    `Findings (N)` counts only the active ones. The count here is of entries, so the notice says so and does not claim that
    they are all active findings.
    """
    subject = "1 more entry of the Findings list is" if count == 1 else f"{count} more entries of the Findings list are"
    return f"_{subject} in the `report.md` artefact, `results.sarif` and Code Scanning; the list includes suppressed and dismissed findings._"


def _key(line):
    return line[:-1] if line.endswith("\r") else line


def _findings_block(lines):
    """(first entry line, closing line, entries) of the Findings block that the report writer emits, or None.

    The block is a `<details>` line, the summary line `<summary><strong>Findings (N)</strong></summary>`, the entries and a
    `</details>` line. An entry starts with `- **` and runs to the next entry or the closing line, so it keeps its blank line.
    """
    for i, line in enumerate(lines):
        if not (_FINDINGS_SUMMARY.match(_key(line)) and i > 0 and _key(lines[i - 1]) == "<details>"):
            continue
        end = next((j for j in range(i + 1, len(lines)) if _key(lines[j]) == "</details>"), None)
        if end is None:
            return None
        starts = [j for j in range(i + 1, end) if lines[j].startswith(_ENTRY_START)]
        if not starts:
            return None
        entries = [(s, (starts[k + 1] if k + 1 < len(starts) else end)) for k, s in enumerate(starts)]
        return starts[0], end, entries
    return None


def trim_findings(text, budget=COMMENT_BUDGET):
    """Return (text, dropped): text with the fewest trailing findings left out so it fits the budget, and how many.

    Text within the budget, or without a Findings block, comes back as it is with dropped 0. When even no finding is not
    enough, every finding is left out and the result may still be over the budget.
    """
    if size(text) <= budget:
        return text, 0
    lines = text.split("\n")
    block = _findings_block(lines)
    if block is None:
        return text, 0
    _first, end, entries = block
    eol = "\r" if lines[end].endswith("\r") else ""

    def build(keep):
        dropped = len(entries) - keep
        cut_from = entries[keep][0]
        out = lines[:cut_from] + [findings_notice(dropped) + eol, eol] + lines[end:]
        return "\n".join(out)

    # The size falls as fewer findings are kept, so the largest count that fits is found by bisection.
    low, high = 0, len(entries) - 1
    best = None
    while low <= high:
        mid = (low + high) // 2
        candidate = build(mid)
        if size(candidate) <= budget:
            best = (candidate, mid)
            low = mid + 1
        else:
            high = mid - 1
    if best is None:
        return build(0), len(entries)
    return best[0], len(entries) - best[1]


def _cut_at_top_level(text, budget):
    """Cut text at the last line boundary where no `<details>` block and no code fence is open, and add CUT_NOTE."""
    lines = text.split("\n")
    room = budget - size(CUT_NOTE) - 2
    depth, fence = 0, None
    used = 0
    last_safe = 0  # number of lines to keep
    for i, line in enumerate(lines):
        used += size(line) + 1
        if used > room:
            break
        key = _key(line)
        match = _FENCE.match(key)
        if fence is None and match:
            fence = match.group(1)
        elif fence is not None and match and match.group(1)[0] == fence[0] and len(match.group(1)) >= len(fence) and key.strip() == match.group(1):
            fence = None
        elif fence is None and key == "<details>":
            depth += 1
        elif fence is None and key == "</details>":
            depth = max(0, depth - 1)
        if depth == 0 and fence is None:
            last_safe = i + 1
    kept = "\n".join(lines[:last_safe]).rstrip("\r\n")
    return kept + "\n\n" + CUT_NOTE + "\n"


def collapse_since_last_review(text):
    """Text with the "Since last review" block replaced by its one-line summary, or text as it is.

    The block is the lines between a whole-line start marker and the next whole-line end marker; the markers stay. Only a
    block that holds the summary line the Review Host writes is replaced, so a one-line status is kept as it is.
    """
    lines = text.split("\n")
    start = next((i for i, line in enumerate(lines) if _key(line) == SINCE_START), None)
    if start is None:
        return text
    end = next((j for j in range(start + 1, len(lines)) if _key(lines[j]) == SINCE_END), None)
    if end is None:
        return text
    summary = next((m.group(1) for line in lines[start + 1:end] for m in [_SINCE_SUMMARY.match(_key(line))] if m), None)
    if summary is None:
        return text
    eol = "\r" if lines[start].endswith("\r") else ""
    return "\n".join(lines[:start + 1] + [f"**{summary}.** {SINCE_NOTE}{eol}"] + lines[end:])


def fit_comment(text, budget=COMMENT_BUDGET):
    """The comment body within the budget: the "Since last review" block first, then findings, then a cut at a top-level line boundary."""
    if size(text) <= budget:
        return text
    text = collapse_since_last_review(text)
    if size(text) <= budget:
        return text
    text, _dropped = trim_findings(text, budget)
    if size(text) <= budget:
        return text
    return _cut_at_top_level(text, budget)


def main(argv):
    if len(argv) != 2:
        print("usage: eip_comment_budget.py <comment file>", file=sys.stderr)
        return 2
    path = argv[1]
    with open(path, "rb") as handle:
        raw = handle.read()
    text = raw.decode("utf-8", "surrogateescape")
    fitted = fit_comment(text)
    if fitted != text:
        with open(path, "wb") as handle:
            handle.write(fitted.encode("utf-8", "surrogateescape"))
        print(f"EIP comment cut to fit the comment size budget: {size(text)} -> {size(fitted)} characters.")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
