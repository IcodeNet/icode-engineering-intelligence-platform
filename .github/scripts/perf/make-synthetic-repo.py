#!/usr/bin/env python3
"""Generates a synthetic git repository for the Review Host performance run (.github/workflows/eip-perf.yml).

The repository holds FILES files in TypeScript, C#, Python and Java (plus a few Markdown and JSON files), laid out
as <domain>/<layer>/<group> directories. Most source files import other source files of their own language the way
real code does (a relative specifier, a dotted module path, a Java import, a C# using static), so the blast radius
dimension has real work to do. A base commit holds the whole tree. A few commits of history touch some files, so that
hotspot churn has a git log to read. The head commit changes CHANGED files. The pull request under test is base..head.

Everything but the commit dates is a function of the arguments and the seed: the same arguments give the same tree
(the same file contents and the same tree hash). The commit dates default to the present, so that the hotspot window
(--since) sees the history; pass --epoch for fixed dates and identical commit hashes.

Only changed modules have importers among the unchanged files in a controlled number (--importers, fewer than the
100 at which the blast radius scan stops early), so that the scan reads every source file, which is the costly case.

Standard library only. Usage:
  make-synthetic-repo.py OUT_DIR [--files 20000] [--changed 600] [--seed 7] [--history-commits 20]
                                 [--importers 60] [--epoch N] [--meta FILE]
OUT_DIR must not exist or must be empty. --meta writes the summary as JSON (outside the repository). The summary is
also printed on standard output.
"""
import argparse
import json
import os
import posixpath
import random
import subprocess
import sys
import time

LANGS = ("ts", "cs", "py", "java")
LANG_WEIGHTS = (35, 25, 25, 15)
DOMAINS = ("orders", "billing", "catalog", "inventory", "shipping", "payments", "identity", "notifications",
           "search", "reporting", "analytics", "pricing", "returns", "loyalty", "fulfilment", "warehouse",
           "support", "audit", "settings", "gateway")
LAYERS = ("api", "domain", "infra", "util")
GROUP_SIZE = 50
OTHER_PERCENT = 5  # share of files that are Markdown or JSON
HEAVY_FILES = 3  # changed files that gain a function over the complexity limits (the host reports at most 5 without a limit entry)

GIT_ENV = {
    "GIT_AUTHOR_NAME": "Perf Generator",
    "GIT_AUTHOR_EMAIL": "perf@example.invalid",
    "GIT_COMMITTER_NAME": "Perf Generator",
    "GIT_COMMITTER_EMAIL": "perf@example.invalid",
    "GIT_CONFIG_NOSYSTEM": "1",
}


def pascal(word):
    return word[:1].upper() + word[1:]


class Item:
    """One file of the tree. Its path and its imports do not change between revisions; only the body does."""

    def __init__(self, index, kind, domain, layer, group):
        self.index = index
        self.kind = kind  # ts, cs, py, java, md or json
        self.domain = domain
        self.layer = layer
        self.group = group
        self.imports = []  # Items of the same language that this file imports
        if kind == "ts":
            self.path = f"web/src/{domain}/{layer}/g{group:03d}/svc_{index}.ts"
        elif kind == "py":
            self.path = f"services/{domain}/{layer}/g{group:03d}/svc_{index}.py"
        elif kind == "java":
            self.path = f"java/src/main/java/com/acme/{domain}/{layer}/g{group:03d}/Svc{index}.java"
        elif kind == "cs":
            self.path = f"dotnet/src/Acme.{pascal(domain)}/{pascal(layer)}/G{group:03d}/Svc{index}.cs"
        elif kind == "md":
            self.path = f"docs/notes/{domain}/note_{index}.md"
        else:
            self.path = f"config/{domain}/cfg_{index}.json"

    @property
    def is_source(self):
        return self.kind in LANGS

    @property
    def python_module(self):
        return self.path[:-3].replace("/", ".")

    @property
    def java_package(self):
        return f"com.acme.{self.domain}.{self.layer}.g{self.group:03d}"

    @property
    def cs_namespace(self):
        return f"Acme.{pascal(self.domain)}.{pascal(self.layer)}.G{self.group:03d}"


def build_items(files, rng):
    """Assigns every file a kind and a place. Deterministic: the only randomness is the seeded generator."""
    other = files * OTHER_PERCENT // 100
    sources = files - other
    kinds = []
    for kind, weight in zip(LANGS, LANG_WEIGHTS):
        kinds += [kind] * (sources * weight // 100)
    while len(kinds) < sources:
        kinds.append(LANGS[len(kinds) % len(LANGS)])
    for i in range(other):
        kinds.append("md" if i % 2 == 0 else "json")
    rng.shuffle(kinds)
    items = []
    per_kind = {}
    for index, kind in enumerate(kinds):
        n = per_kind.get(kind, 0)
        per_kind[kind] = n + 1
        group = n // GROUP_SIZE
        domain = DOMAINS[group % len(DOMAINS)]
        layer = LAYERS[(group // len(DOMAINS)) % len(LAYERS)]
        items.append(Item(index, kind, domain, layer, group))
    return items


def wire_imports(items, changed, importers, rng):
    """Gives every source file two to five imports of unchanged files of its language. Then `importers` unchanged files
    also import one changed file. The changed files import anything of their language."""
    by_lang = {lang: [it for it in items if it.kind == lang] for lang in LANGS}
    stable = {lang: [it for it in by_lang[lang] if it.index not in changed] for lang in LANGS}
    for it in items:
        if not it.is_source:
            continue
        pool = by_lang[it.kind] if it.index in changed else stable[it.kind]
        if len(pool) < 2:
            continue
        count = rng.randint(2, 5)
        picks = {rng.randrange(len(pool)) for _ in range(count)}
        it.imports = [pool[i] for i in sorted(picks) if pool[i] is not it]
    candidates = [it for it in items if it.is_source and it.index not in changed]
    changed_sources = [it for it in items if it.is_source and it.index in changed]
    wired = 0
    if changed_sources:
        rng.shuffle(candidates)
        for it in candidates:
            if wired >= importers:
                break
            same = [c for c in changed_sources if c.kind == it.kind]
            if not same:
                continue
            it.imports.append(same[rng.randrange(len(same))])
            wired += 1
    return wired


def ts_specifier(src, dst):
    rel = posixpath.relpath(dst.path[:-3], posixpath.dirname(src.path))
    return rel if rel.startswith(".") else "./" + rel


def body_lines(rng, style, name, rev, extra):
    """Plausible function bodies with branches and loops, so that the AST metrics have something to measure.
    Every function has one branch in a loop, which is under the per-function complexity limits, so a run of the host records no limit for it.
    `extra` is the number of branches of one more function that a changed file gains (0 for none)."""
    lines = []
    for n in range(rng.randint(4, 8)):
        lines.append((style, f"{name}_step{n}", 1, rng.randint(0, 9)))
    if extra:
        lines.append((style, f"{name}_rev{rev}", extra, rng.randint(0, 9)))
    return lines


def render_ts(it, rng, rev, extra):
    out = []
    for dep in it.imports:
        out.append(f'import {{ run{dep.index} }} from "{ts_specifier(it, dep)}";')
    out.append("")
    out.append(f"export interface Options{it.index} {{ limit: number; label: string; }}")
    out.append("")
    for _, fn, branches, k in body_lines(rng, "ts", f"handle{it.index}", rev, extra):
        out.append(f"export function {fn}(input: number[], opts: Options{it.index}): number {{")
        out.append("  let total = 0;")
        out.append("  for (const value of input) {")
        for b in range(branches):
            out.append(f"    if (value % {b + 2} === {b % 2}) {{ total += value * {b + k + 1}; }} else if (value > opts.limit) {{ total -= {b + 1}; }}")
        out.append("  }")
        out.append("  return total;")
        out.append("}")
        out.append("")
    deps = " + ".join(f"run{d.index}()" for d in it.imports) or "0"
    out.append(f"export function run{it.index}(): number {{ return {deps} + {rev}; }}")
    return "\n".join(out) + "\n"


def render_py(it, rng, rev, extra):
    out = ['"""Synthetic module for the Review Host performance run."""']
    for dep in it.imports:
        out.append(f"from {dep.python_module} import run_{dep.index}")
    out.append("")
    for _, fn, branches, k in body_lines(rng, "py", f"handle_{it.index}", rev, extra):
        out.append("")
        out.append(f"def {fn}(values, limit):")
        out.append("    total = 0")
        out.append("    for value in values:")
        for b in range(branches):
            out.append(f"        if value % {b + 2} == {b % 2}:")
            out.append(f"            total += value * {b + k + 1}")
            out.append("        elif value > limit:")
            out.append(f"            total -= {b + 1}")
        out.append("    return total")
    out.append("")
    out.append("")
    deps = " + ".join(f"run_{d.index}()" for d in it.imports) or "0"
    out.append(f"def run_{it.index}():")
    out.append(f"    return {deps} + {rev}")
    return "\n".join(out) + "\n"


def render_java(it, rng, rev, extra):
    out = [f"package {it.java_package};", ""]
    for dep in it.imports:
        out.append(f"import {dep.java_package}.Svc{dep.index};")
    out.append("")
    out.append(f"public final class Svc{it.index} {{")
    out.append(f"    private Svc{it.index}() {{}}")
    for _, fn, branches, k in body_lines(rng, "java", f"handle{it.index}", rev, extra):
        out.append("")
        out.append(f"    public static int {fn}(int[] values, int limit) {{")
        out.append("        int total = 0;")
        out.append("        for (int value : values) {")
        for b in range(branches):
            out.append(f"            if (value % {b + 2} == {b % 2}) {{ total += value * {b + k + 1}; }} else if (value > limit) {{ total -= {b + 1}; }}")
        out.append("        }")
        out.append("        return total;")
        out.append("    }")
    deps = " + ".join(f"Svc{d.index}.run()" for d in it.imports) or "0"
    out.append("")
    out.append(f"    public static int run() {{ return {deps} + {rev}; }}")
    out.append("}")
    return "\n".join(out) + "\n"


def render_cs(it, rng, rev, extra):
    out = []
    for dep in it.imports:
        out.append(f"using static {dep.cs_namespace}.Svc{dep.index};")
    out.append("")
    out.append(f"namespace {it.cs_namespace};")
    out.append("")
    out.append(f"public static class Svc{it.index}")
    out.append("{")
    for _, fn, branches, k in body_lines(rng, "cs", f"Handle{it.index}", rev, extra):
        out.append(f"    public static int {fn}(int[] values, int limit)")
        out.append("    {")
        out.append("        var total = 0;")
        out.append("        foreach (var value in values)")
        out.append("        {")
        for b in range(branches):
            out.append(f"            if (value % {b + 2} == {b % 2}) {{ total += value * {b + k + 1}; }} else if (value > limit) {{ total -= {b + 1}; }}")
        out.append("        }")
        out.append("        return total;")
        out.append("    }")
        out.append("")
    deps = " + ".join(f"Svc{d.index}.Run()" for d in it.imports) or "0"
    out.append(f"    public static int Run() => {deps} + {rev};")
    out.append("}")
    return "\n".join(out) + "\n"


def render_md(it, rng, rev, extra):
    return f"# Note {it.index}\n\nThe {it.domain} {it.layer} notes, revision {rev}.\n\n- item {rng.randint(0, 999)}\n- item {rng.randint(0, 999)}\n"


def render_json(it, rng, rev, extra):
    return json.dumps({"name": f"cfg-{it.index}", "domain": it.domain, "revision": rev, "retries": rng.randint(1, 5)}, indent=2) + "\n"


RENDER = {"ts": render_ts, "py": render_py, "java": render_java, "cs": render_cs, "md": render_md, "json": render_json}


def content(it, seed, rev, extra=0):
    """The text of one file at one revision. The random stream depends on the seed, the file and the revision only."""
    rng = random.Random(f"{seed}:{it.index}:{rev}")
    return RENDER[it.kind](it, rng, rev, extra)


def git(repo, *args, env=None, stdin=None):
    environment = dict(os.environ)
    environment.update(GIT_ENV)
    if env:
        environment.update(env)
    result = subprocess.run(["git", "-c", "core.autocrlf=false", "-c", "commit.gpgsign=false", "-c", "gc.auto=0", *args],
                            cwd=repo, env=environment, input=stdin, capture_output=True, check=False)
    if result.returncode != 0:
        sys.exit(f"git {' '.join(args)} failed: {result.stderr.decode('utf-8', 'replace').strip()}")
    return result.stdout.decode("utf-8", "replace").strip()


def write(repo, it, text):
    full = os.path.join(repo, *it.path.split("/"))
    os.makedirs(os.path.dirname(full), exist_ok=True)
    with open(full, "w", encoding="utf-8", newline="\n") as handle:
        handle.write(text)


def commit(repo, message, when):
    stamp = f"{when} +0000"
    git(repo, "add", "-A")
    git(repo, "commit", "-q", "--allow-empty", "-m", message, env={"GIT_AUTHOR_DATE": stamp, "GIT_COMMITTER_DATE": stamp})
    return git(repo, "rev-parse", "HEAD")


def generate(out_dir, files, changed_count, seed, history_commits, importers, epoch):
    if files < 10:
        sys.exit("--files must be at least 10")
    if not 1 <= changed_count <= files:
        sys.exit("--changed must be from 1 to --files")
    if history_commits < 0 or importers < 0:
        sys.exit("--history-commits and --importers must not be negative")
    if os.path.isdir(out_dir) and os.listdir(out_dir):
        sys.exit(f"{out_dir} is not empty")
    os.makedirs(out_dir, exist_ok=True)

    rng = random.Random(f"layout:{seed}")
    items = build_items(files, rng)
    # Changed files: mostly source, as in a real pull request; the rest are Markdown or JSON.
    source_idx = [it.index for it in items if it.is_source]
    other_idx = [it.index for it in items if not it.is_source]
    want_other = min(len(other_idx), changed_count // 20)
    want_source = min(len(source_idx), changed_count - want_other)
    want_other = min(len(other_idx), changed_count - want_source)
    changed = set(rng.sample(source_idx, want_source) + rng.sample(other_idx, want_other))
    wired = wire_imports(items, changed, importers, rng)

    git(out_dir, "init", "-q", "-b", "main")
    git(out_dir, "config", "core.fsmonitor", "false")
    now = epoch if epoch is not None else int(time.time())
    # History: base time is far enough back that every commit is in the past and inside a 30 day window.
    spacing = 3600
    first = now - (history_commits + 2) * spacing - 600
    for it in items:
        write(out_dir, it, content(it, seed, 0))
    base = commit(out_dir, "Initial import", first)

    ordered_changed = sorted(changed)
    other_pool = [it.index for it in items if it.index not in changed]
    per_commit = max(1, min(len(items) // 10, 150))
    for n in range(1, history_commits + 1):
        hrng = random.Random(f"history:{seed}:{n}")
        half = per_commit // 2
        touched = hrng.sample(ordered_changed, min(half, len(ordered_changed)))
        touched += hrng.sample(other_pool, min(per_commit - len(touched), len(other_pool)))
        for index in touched:
            write(out_dir, items[index], content(items[index], seed, n))
        base = commit(out_dir, f"History {n}", first + n * spacing)

    head_rev = history_commits + 1
    # Every changed file gains a small function. The first few changed source files gain a complex one, as a real pull request has.
    heavy = [i for i in ordered_changed if items[i].is_source][:HEAVY_FILES]
    for index in ordered_changed:
        write(out_dir, items[index], content(items[index], seed, head_rev, extra=9 if index in heavy else 1))
    head = commit(out_dir, "Change the pull request files", now - 300)

    diff = git(out_dir, "diff", "--name-only", base, head).splitlines()
    by_kind = {}
    for it in items:
        by_kind[it.kind] = by_kind.get(it.kind, 0) + 1
    summary = {
        "files": len(git(out_dir, "ls-files").splitlines()),
        "changedFiles": len(diff),
        "changedSourceFiles": sum(1 for i in changed if items[i].is_source),
        "filesByKind": dict(sorted(by_kind.items())),
        "importersOfChanged": wired,
        "historyCommits": history_commits,
        "seed": seed,
        "baseSha": base,
        "headSha": head,
        "headTree": git(out_dir, "rev-parse", f"{head}^{{tree}}"),
        "baseTree": git(out_dir, "rev-parse", f"{base}^{{tree}}"),
    }
    return summary


def main(argv=None):
    parser = argparse.ArgumentParser(description="Generate a synthetic git repository for the Review Host performance run.")
    parser.add_argument("out_dir", help="directory of the new repository (absent or empty)")
    parser.add_argument("--files", type=int, default=20000, help="files in the tree (default 20000)")
    parser.add_argument("--changed", type=int, default=600, help="files the head commit changes (default 600)")
    parser.add_argument("--seed", type=int, default=7, help="seed of the layout and the contents (default 7)")
    parser.add_argument("--history-commits", type=int, default=20, help="commits between the first one and the base (default 20)")
    parser.add_argument("--importers", type=int, default=60, help="unchanged files that import a changed file (default 60, below the scan's early stop at 100)")
    parser.add_argument("--epoch", type=int, default=None, help="unix time of the head commit, for fixed commit hashes (default now)")
    parser.add_argument("--meta", default=None, help="write the summary as JSON to this file (outside the repository)")
    args = parser.parse_args(argv)
    summary = generate(args.out_dir, args.files, args.changed, args.seed, args.history_commits, args.importers, args.epoch)
    text = json.dumps(summary, indent=2, sort_keys=True)
    if args.meta:
        with open(args.meta, "w", encoding="utf-8") as handle:
            handle.write(text + "\n")
    print(text)
    return 0


if __name__ == "__main__":
    sys.exit(main())
