#!/usr/bin/env python3
"""Render the weekly repo health workflow from its template.

Usage: render.py [--default] [params.json] > repo-health.yml

With --default the script renders repo-health-default.template.yml (a workflow that runs
REPORT_COMMAND, no pnpm) and reads params-default.json unless a params file is given.

Every {{PLACEHOLDER}} in repo-health.template.yml must have a value in the params file
(default: params.json next to this script). The script stops with a non-zero exit code and a
clear message, and prints no partial workflow, when the params file is missing or unreadable,
when a value is missing, or when a value contains a line break.

Free-text values that become YAML scalars (WORKFLOW_NAME, JOB_NAME) are written as quoted
strings, so characters such as `"` or `: ` cannot break the workflow.
"""
import json
import pathlib
import re
import sys

PLACEHOLDER = re.compile(r"\{\{([A-Z_]+)\}\}")

# Placeholders that stand alone as a YAML scalar value and may hold free text.
QUOTED_SCALARS = {"WORKFLOW_NAME", "JOB_NAME"}


class RenderError(Exception):
    pass


def yaml_quote(value: str) -> str:
    # A JSON string is a valid YAML double-quoted scalar; escaping is handled by json.
    return json.dumps(value, ensure_ascii=False)


def render(template: str, params: dict) -> str:
    used = set(PLACEHOLDER.findall(template))
    missing = sorted(used - params.keys())
    if missing:
        raise RenderError(f"missing params: {missing}")
    multiline = sorted(k for k in used if "\n" in str(params[k]) or "\r" in str(params[k]))
    if multiline:
        raise RenderError(f"params must be single-line: {multiline}")
    for key in used:
        value = str(params[key])
        if key in QUOTED_SCALARS:
            value = yaml_quote(value)
        template = template.replace("{{" + key + "}}", value)
    return template


def load_params(path: pathlib.Path) -> dict:
    try:
        params = json.loads(path.read_text(encoding="utf-8"))
    except FileNotFoundError:
        raise RenderError(f"params file not found: {path}")
    except json.JSONDecodeError as err:
        raise RenderError(f"params file is not valid JSON: {path} ({err})")
    if not isinstance(params, dict):
        raise RenderError(f"params file must hold a JSON object: {path}")
    return params


def main(argv: list) -> int:
    here = pathlib.Path(__file__).resolve().parent
    args = argv[1:]
    default = "--default" in args
    args = [a for a in args if a != "--default"]
    stem = "params-default.json" if default else "params.json"
    template_name = "repo-health-default.template.yml" if default else "repo-health.template.yml"
    params_path = pathlib.Path(args[0]) if args else here / stem
    try:
        params = load_params(params_path)
        template = (here / template_name).read_text(encoding="utf-8")
        sys.stdout.write(render(template, params))
    except RenderError as err:
        sys.stderr.write(f"render.py: {err}\n")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
