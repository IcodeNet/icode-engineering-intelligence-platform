#!/usr/bin/env python3
"""Copy the wiki pages from docs/wiki into a checkout of the GitHub Wiki repository.

docs/wiki in this repository is the source of the wiki. The Wiki tab is a published copy: every run makes the wiki checkout
match docs/wiki, so a page that someone edits in the Wiki tab is overwritten, and a page that exists only in the Wiki tab is
deleted. The workflow .github/workflows/eip-wiki-publish.yml runs this script and then commits and pushes the checkout.

What the script does:
  - copies every docs/wiki/*.md page to the top folder of the wiki checkout with the same file name. Home.md is the wiki's
    home page, because GitHub Wiki shows the page named Home first. A page that is a symbolic link (a file that only points
    at another file) is refused, so nothing outside docs/wiki is published;
  - rewrites links so they work in the wiki, in inline links [text](target), images ![text](target) and reference
    definitions ([label]: target):
      - a link to another page of docs/wiki becomes the page name without .md, for example [FAQ](FAQ), which is how a wiki
        links its own pages. Page names match whatever their letter case, with a warning when the case differs;
      - a link to any other file or folder of the repository, relative (../quickstart.md) or from the repository root
        (/docs/quickstart.md), becomes an absolute link to that path on the default branch on github.com: blob for a file,
        tree for a folder, raw for an image;
      - the ?query and #anchor parts of a link are kept;
      - links with a scheme (https:, mailto:), links that are only an #anchor or a ?query, links that climb out of the
        repository, and links in fenced code blocks, indented code blocks and inline code are not changed;
  - writes _Sidebar.md (the menu that GitHub Wiki shows beside every page) from the page list when docs/wiki has no
    _Sidebar.md of its own;
  - deletes every file of the wiki checkout that the copy does not write, and so removes pages deleted from docs/wiki.
    Every symbolic link in the checkout is removed first, so a write never goes through one to a file outside the
    checkout. The .git folder of the checkout is never touched.

Limits: the script reads Markdown more simply than GitHub does, so in these cases a link keeps its repository form and
may not work in the wiki, or a link shown as code changes:
  - links in HTML (<a href>, <img src>), links that span more than one line, and link targets with a space or a ")" that
    are not written inside <...>: they are not rewritten;
  - inside a list item, including an item of a nested list, a link inside a fenced code block (``` or ~~~) whose fence is
    indented by 4 or more spaces: the script does not see the block as code, so the link is rewritten and the code shown in
    the wiki changes. Outside a list, a block indented by 4 or more spaces is an indented code block and is kept;
  - a link in inline code that continues onto the next line: code spans are found one line at a time, so the link is
    rewritten;
  - a backtick escaped with a backslash is read as the start of inline code, so a real link between it and a later
    backtick on the same line is not rewritten;
  - after either of the two cases above, the later backticks on the line pair one along (a closing backtick is read as
    an opening one), so a real link between two later pieces of inline code on that line is not rewritten either;
  - a reference-style image (![text][label] with its target on a [label]: line): the [label]: line becomes a blob link (the
    GitHub page of the file) instead of a raw link (the file itself), so the image does not show.

It does not commit or push: the workflow does, only when something changed. Standard library only.

Usage: wiki-publish.py --source docs/wiki --wiki <wiki checkout> --repo <owner>/<repo>
                       [--repo-root .] [--branch master] [--server-url https://github.com]
"""
import argparse
import os
import posixpath
import re
import sys
from pathlib import Path

FENCE = re.compile(r"^ {0,3}(`{3,}|~{3,})(.*)$")
# A code span: a run of backticks, then text up to a run of exactly as many backticks (``a `b` c`` is one span).
INLINE_CODE = re.compile(r"(?<!`)(`+)(?!`)(.+?)(?<!`)\1(?!`)")
LINK = re.compile(r"(!?)(\[(?:[^\]\\]|\\.)*\])\(\s*(<[^>]*>|[^)\s]*)((?:\s+\"[^\"]*\")?)\s*\)")
REFDEF = re.compile(r"^( {0,3}\[(?!\^)(?:[^\]\\]|\\.)+\]:[ \t]*)(<[^>]*>|\S+)(.*)$")
LIST_ITEM = re.compile(r"^ {0,3}(?:[-+*]|\d{1,9}[.)])(?:[ \t]|$)")
SCHEME = re.compile(r"^[A-Za-z][A-Za-z0-9+.-]*:")
TITLE = re.compile(r"^#\s+(.+?)\s*#*\s*$")
SIDEBAR = "_Sidebar.md"
HOME = "Home"


def indent_width(line):
    """The width of the leading white space, a tab counting up to the next multiple of 4."""
    width = 0
    for char in line:
        if char == " ":
            width += 1
        elif char == "\t":
            width += 4 - width % 4
        else:
            break
    return width


def warn_to_stderr(message):
    print(f"::warning::{message}", file=sys.stderr)


class WikiLinks:
    """Rewrites the links of one docs/wiki page for the wiki."""

    def __init__(self, source_dir, repo_root, pages, blob_base, branch="master", warn=None):
        self.branch = branch          # the branch the absolute links point at
        self.source_dir = source_dir  # docs/wiki, relative to the repository root, with / separators
        self.repo_root = repo_root
        self.pages = {name.lower(): name for name in pages}  # page names (file names without .md), by lower case
        self.blob_base = blob_base    # https://github.com/<owner>/<repo>, with no trailing /
        self.warn = warn or warn_to_stderr

    def target(self, raw, image=False):
        """The wiki form of one link target, or None to keep it as written."""
        wrapped = raw.startswith("<") and raw.endswith(">")
        value = raw[1:-1] if wrapped else raw
        if not value or value[0] in "#?" or value.startswith("//") or SCHEME.match(value):
            return None
        cut = min([i for i in (value.find("?"), value.find("#")) if i >= 0] or [len(value)])
        path, suffix = value[:cut], value[cut:]  # suffix: the ?query and #anchor, kept as written
        if path.startswith("/"):
            joined = posixpath.normpath(path.lstrip("/") or ".")  # from the repository root, as GitHub reads it
        else:
            joined = posixpath.normpath(posixpath.join(self.source_dir, path))
        if joined == ".." or joined.startswith("../"):
            return None  # outside the repository: leave it, the doc link check reports it
        folder, name = posixpath.split(joined)
        if not image and folder == self.source_dir and name.lower().endswith(".md"):
            page = self.pages.get(name[:-3].lower())
            if page is not None:
                if page != name[:-3]:
                    self.warn(f"the link {value} names the page {page} in another letter case; it is published as {page}")
                return f"<{page}{suffix}>" if wrapped else page + suffix
        if joined == ".":
            kind, joined = "tree", ""
        elif image:
            kind = "raw"
        elif (self.repo_root / joined).is_dir():
            kind = "tree"
        else:
            kind = "blob"
        url = f"{self.blob_base}/{kind}/{self.branch}" + (f"/{joined}" if joined else "") + suffix
        return f"<{url}>" if wrapped else url

    def rewrite_line(self, line):
        # Inline code is masked with the same number of placeholder characters, so a link inside code is not matched while a
        # link whose text holds code, such as [`policy.yml`](policy.yml), still is. Replacements are made on the real line.
        masked = INLINE_CODE.sub(lambda m: "\0" * len(m.group(0)), line)
        definition = REFDEF.match(masked)
        if definition:
            new = self.target(line[definition.start(2):definition.end(2)])
            return line if new is None else line[:definition.end(1)] + new + line[definition.end(2):]
        out, last = [], 0
        for match in LINK.finditer(masked):
            image = match.group(1)
            label, raw, title = (line[match.start(g):match.end(g)] for g in (2, 3, 4))
            new = self.target(raw, image=bool(image))
            if new is None:
                continue
            out.append(line[last:match.start()])
            out.append(f"{image}{label}({new}{title})")
            last = match.end()
        out.append(line[last:])
        return "".join(out)

    def rewrite(self, markdown):
        out = []
        fence = None          # (character, length) of the open fenced code block
        prev_blank = True     # the line before was blank, or the page starts
        in_list = False       # the current paragraph belongs to a list, so an indented line continues it
        in_indented = False   # inside an indented code block
        for line in markdown.split("\n"):
            if fence:
                out.append(line)
                close = FENCE.match(line)
                # A fence closes only on the same character, at least as many of them, and nothing else on the line.
                if close and close.group(1)[0] == fence[0] and len(close.group(1)) >= fence[1] and not close.group(2).strip():
                    fence = None
                    prev_blank = False
                continue
            opening = FENCE.match(line)
            if opening and not (opening.group(1)[0] == "`" and "`" in opening.group(2)):
                fence = (opening.group(1)[0], len(opening.group(1)))
                in_indented = False
                out.append(line)
                continue
            if not line.strip():
                prev_blank = True
                out.append(line)
                continue
            if indent_width(line) >= 4 and (in_indented or (prev_blank and not in_list)):
                in_indented = True    # an indented code block: kept as written
                prev_blank = False
                out.append(line)
                continue
            in_indented = False
            if LIST_ITEM.match(line):
                in_list = True
            elif indent_width(line) == 0 and prev_blank:
                in_list = False
            prev_blank = False
            out.append(self.rewrite_line(line))
        return "\n".join(out)


def page_title(name, markdown):
    """The first level-one heading of a page outside code, else its name with spaces for hyphens."""
    fence = None
    for line in markdown.splitlines():
        match = FENCE.match(line)
        if match:
            if fence is None:
                fence = (match.group(1)[0], len(match.group(1)))
            elif match.group(1)[0] == fence[0] and len(match.group(1)) >= fence[1] and not match.group(2).strip():
                fence = None
            continue
        title = None if fence else TITLE.match(line)
        if title:
            return title.group(1)
    return name.replace("-", " ")


def sidebar(titles, source_url):
    """The generated _Sidebar.md: Home first, then every other page by name, then where the pages come from."""
    names = sorted(titles, key=lambda n: (n != HOME, n.lower()))
    lines = ["**EIP wiki**", ""]
    lines += [f"- [{'Home' if n == HOME else titles[n]}]({n})" for n in names]
    lines += ["", f"These pages are published from [docs/wiki]({source_url}) in the repository on every merge that changes"
              " docs/wiki. An edit made in the Wiki tab is lost at the next publish, so change docs/wiki instead."]
    return "\n".join(lines) + "\n"


class SourceError(Exception):
    """docs/wiki holds something the script does not publish."""


def plan(source, repo_root, source_dir, blob_base, branch, warn=None):
    """The files the wiki must hold: {file name: content}. Refuses a page that is a symbolic link."""
    candidates = sorted(source.glob("*.md"))
    linked = [p.name for p in candidates if p.is_symlink()]
    if linked:
        raise SourceError("docs/wiki holds symbolic links, which are not published: " + ", ".join(linked))
    files = [p for p in candidates if p.is_file()]
    links = WikiLinks(source_dir, repo_root, {p.stem for p in files}, blob_base, branch, warn)
    wanted, titles = {}, {}
    for path in files:
        text = path.read_text(encoding="utf-8")
        wanted[path.name] = links.rewrite(text)
        if not path.stem.startswith("_"):
            titles[path.stem] = page_title(path.stem, text)
    if SIDEBAR not in wanted:
        wanted[SIDEBAR] = sidebar(titles, f"{blob_base}/tree/{branch}/{source_dir}")
    return wanted


def sync(wanted, wiki):
    """Make the wiki checkout hold exactly the wanted files. Returns (written, deleted) paths, sorted.

    Every symbolic link outside .git is removed before anything is written, and none is followed, so every write lands
    inside the checkout."""
    deleted, written = [], []
    for top, dirs, files in os.walk(wiki, topdown=True, followlinks=False):
        here = Path(top)
        if here == wiki:
            dirs[:] = [d for d in dirs if d != ".git"]
            files = [f for f in files if f != ".git"]  # a .git file (a pointer to the repository) belongs to the checkout
        for name in list(dirs):
            path = here / name
            if path.is_symlink():  # a link to a folder: removed, never entered
                path.unlink()
                deleted.append(path.relative_to(wiki).as_posix())
                dirs.remove(name)
        for name in files:
            path = here / name
            rel = path.relative_to(wiki).as_posix()
            if path.is_symlink() or rel not in wanted:
                path.unlink()
                deleted.append(rel)
    for top, dirs, _ in os.walk(wiki, topdown=False, followlinks=False):
        for name in dirs:
            path = Path(top) / name
            if path.relative_to(wiki).parts[0] != ".git" and not any(path.iterdir()):
                path.rmdir()
    for name, content in wanted.items():
        target = wiki / name
        if not target.is_file() or target.read_text(encoding="utf-8") != content:
            target.write_text(content, encoding="utf-8")
            written.append(name)
    return sorted(written), sorted(deleted)


def main(argv):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--source", required=True, help="the wiki source folder, docs/wiki")
    parser.add_argument("--wiki", required=True, help="the checkout of <repo>.wiki.git")
    parser.add_argument("--repo", required=True, help="<owner>/<repo>, for the absolute links")
    parser.add_argument("--repo-root", default=".", help="the repository checkout (default: the current folder)")
    parser.add_argument("--branch", default="master", help="the branch the absolute links point at (default: master)")
    parser.add_argument("--server-url", default="https://github.com", help="the GitHub address (default: https://github.com)")
    args = parser.parse_args(argv)

    repo_root = Path(args.repo_root).resolve()
    source = Path(args.source).resolve()
    wiki = Path(args.wiki).resolve()
    if not re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", args.repo):
        print(f"::error::--repo must be <owner>/<repo>, got {args.repo!r}", file=sys.stderr)
        return 2
    if not source.is_dir() or not (wiki / ".git").exists():
        print("::error::--source must be a folder and --wiki a git checkout", file=sys.stderr)
        return 2
    try:
        source_dir = source.relative_to(repo_root).as_posix()
    except ValueError:
        print("::error::--source must be inside --repo-root", file=sys.stderr)
        return 2

    blob_base = f"{args.server_url.rstrip('/')}/{args.repo}"
    try:
        wanted = plan(source, repo_root, source_dir, blob_base, args.branch)
    except SourceError as error:
        print(f"::error::{error}", file=sys.stderr)
        return 2
    written, deleted = sync(wanted, wiki)
    print(f"Wiki pages: {len(wanted)}; written: {len(written)}; deleted: {len(deleted)}")
    for name in written:
        print(f"  written {name}")
    for name in deleted:
        print(f"  deleted {name}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
