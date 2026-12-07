#!/usr/bin/env python3
"""Copy the wiki pages from docs/wiki into a checkout of the GitHub Wiki repository.

docs/wiki in this repository is the source of the wiki. The Wiki tab is a published copy: every run makes the wiki checkout
match docs/wiki, so a page that someone edits in the Wiki tab is overwritten, and a page that exists only in the Wiki tab is
deleted. The workflow .github/workflows/eip-wiki-publish.yml runs this script and then commits and pushes the checkout.

What the script does:
  - copies every docs/wiki/*.md page to the top folder of the wiki checkout with the same file name. Home.md is the wiki's
    home page, because GitHub Wiki shows the page named Home first;
  - rewrites relative links so they work in the wiki. A link to another page of docs/wiki becomes the page name without
    .md, for example [FAQ](FAQ), which is how a wiki links its own pages. A link to any other file or folder of the
    repository becomes an absolute link to that path on the default branch on github.com (blob for a file, tree for a
    folder, raw for an image). The #anchor part of a link is kept. Links with a scheme (https:, mailto:), links that are
    only an #anchor, and links inside code blocks and inline code are not changed;
  - writes _Sidebar.md (the menu that GitHub Wiki shows beside every page) from the page list when docs/wiki has no
    _Sidebar.md of its own;
  - deletes every file of the wiki checkout that the copy does not write, and so removes pages deleted from docs/wiki.
    The .git folder of the checkout is never touched.

It does not commit or push: the workflow does, only when something changed. Standard library only.

Usage: wiki-publish.py --source docs/wiki --wiki <wiki checkout> --repo <owner>/<repo>
                       [--repo-root .] [--branch master] [--server-url https://github.com]
"""
import argparse
import posixpath
import re
import sys
from pathlib import Path

FENCE = re.compile(r"^\s*(```|~~~)")
INLINE_CODE = re.compile(r"`[^`\n]*`")
LINK = re.compile(r"(!?)(\[(?:[^\]\\]|\\.)*\])\(\s*(<[^>]*>|[^)\s]*)((?:\s+\"[^\"]*\")?)\s*\)")
SCHEME = re.compile(r"^[A-Za-z][A-Za-z0-9+.-]*:")
TITLE = re.compile(r"^#\s+(.+?)\s*#*\s*$")
SIDEBAR = "_Sidebar.md"
HOME = "Home"


class WikiLinks:
    """Rewrites the relative links of one docs/wiki page for the wiki."""

    def __init__(self, source_dir, repo_root, pages, blob_base, branch="master"):
        self.branch = branch          # the branch the absolute links point at
        self.source_dir = source_dir  # docs/wiki, relative to the repository root, with / separators
        self.repo_root = repo_root
        self.pages = pages            # the page names (file names without .md) that the wiki holds
        self.blob_base = blob_base    # https://github.com/<owner>/<repo>, with no trailing /

    def target(self, raw, image=False):
        """The wiki form of one link target, or None to keep it as written."""
        wrapped = raw.startswith("<") and raw.endswith(">")
        value = raw[1:-1] if wrapped else raw
        if not value or value.startswith("#") or value.startswith("/") or SCHEME.match(value):
            return None
        path, hash_sign, fragment = value.partition("#")
        anchor = hash_sign + fragment
        joined = posixpath.normpath(posixpath.join(self.source_dir, path))
        if joined == ".." or joined.startswith("../"):
            return None  # outside the repository: leave it, the doc link check reports it
        folder, name = posixpath.split(joined)
        if not image and folder == self.source_dir and name.endswith(".md") and name[:-3] in self.pages:
            return name[:-3] + anchor
        if joined == ".":
            kind, joined = "tree", ""
        elif image:
            kind = "raw"
        elif (self.repo_root / joined).is_dir():
            kind = "tree"
        else:
            kind = "blob"
        url = f"{self.blob_base}/{kind}/{self.branch}" + (f"/{joined}" if joined else "") + anchor
        return f"<{url}>" if wrapped else url

    def rewrite_line(self, line):
        # Inline code is masked with the same number of placeholder characters, so a link inside code is not matched while a
        # link whose text holds code, such as [`policy.yml`](policy.yml), still is. Replacements are made on the real line.
        masked = INLINE_CODE.sub(lambda m: "\0" * len(m.group(0)), line)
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
        out, in_fence = [], False
        for line in markdown.split("\n"):
            if FENCE.match(line):
                in_fence = not in_fence
                out.append(line)
            elif in_fence:
                out.append(line)
            else:
                out.append(self.rewrite_line(line))
        return "\n".join(out)


def page_title(name, markdown):
    """The first level-one heading of a page, else its name with spaces for hyphens."""
    in_fence = False
    for line in markdown.splitlines():
        if FENCE.match(line):
            in_fence = not in_fence
            continue
        match = None if in_fence else TITLE.match(line)
        if match:
            return match.group(1)
    return name.replace("-", " ")


def sidebar(titles, source_url):
    """The generated _Sidebar.md: Home first, then every other page by name, then where the pages come from."""
    names = sorted(titles, key=lambda n: (n != HOME, n.lower()))
    lines = ["**EIP wiki**", ""]
    lines += [f"- [{'Home' if n == HOME else titles[n]}]({n})" for n in names]
    lines += ["", f"These pages are published from [docs/wiki]({source_url}) in the repository on every merge."
              " An edit made in the Wiki tab is lost at the next publish, so change docs/wiki instead."]
    return "\n".join(lines) + "\n"


def plan(source, repo_root, source_dir, blob_base, branch):
    """The files the wiki must hold: {file name: content}."""
    files = sorted(p for p in source.glob("*.md") if p.is_file())
    pages = {p.stem for p in files}
    links = WikiLinks(source_dir, repo_root, pages, blob_base, branch)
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
    """Make the wiki checkout hold exactly the wanted files. Returns (written, deleted) file names, sorted."""
    written, deleted = [], []
    for path in sorted(wiki.rglob("*"), reverse=True):
        rel = path.relative_to(wiki)
        if rel.parts[0] == ".git":
            continue
        if path.is_dir() and not path.is_symlink():
            if not any(path.iterdir()):
                path.rmdir()
            continue
        if rel.as_posix() not in wanted:
            path.unlink()
            deleted.append(rel.as_posix())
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
    wanted = plan(source, repo_root, source_dir, blob_base, args.branch)
    written, deleted = sync(wanted, wiki)
    print(f"Wiki pages: {len(wanted)}; written: {len(written)}; deleted: {len(deleted)}")
    for name in written:
        print(f"  written {name}")
    for name in deleted:
        print(f"  deleted {name}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
