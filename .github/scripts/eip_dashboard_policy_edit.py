"""One-change edit of the repository policy file for a setting box of the EIP dashboard controls issue (step 4, part 4,
of docs/design/eip-dashboard-issue.md).

  change       the policy section, key and value that a setting box writes, from the fixed list below; None for any
               other box
  set_value    the policy file text with that one value set, edited line by line so the rest of the file (comments,
               blank lines, the order of keys, quoting) stays as it is; raises EditRefused with a reason code when the
               file cannot be edited safely, so the caller refuses in plain words instead of rewriting the whole file

Only the values of the fixed list below are ever written: `true` or `false`. A value is never taken from the issue text.
The edit is checked afterwards: the file, read with the safe YAML loader, must equal the file before the edit with only
that one key set, or the edit is refused. Lines are split on "\\n" only, after CRLF becomes LF; str.splitlines is never
used, and a file with a lone carriage return or with mixed line endings is refused.
"""
import copy
import importlib.util
import re
from pathlib import Path

HERE = Path(__file__).resolve().parent


def _load(name, file_name):
    spec = importlib.util.spec_from_file_location(name, HERE / file_name)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


setup_checks = _load("eip_dashboard_setup", "eip_dashboard_setup.py")

# The setting boxes that act, as (policy section, key). The control id of a box is "<control>=<target>"; the target
# "on" writes true and "off" writes false. Provider, model and the hard cost stop are a later part.
SETTINGS = {"ai-enabled": ("ai", "enabled"), "gate-advisory": ("gate", "advisoryOnly"),
            "gate-new-findings-only": ("gate", "newFindingsOnly"), "dashboard-details": ("dashboard", "details")}
TARGETS = {"on": True, "off": False}
# Characters that some readers take as a line break (str.splitlines does, and YAML 1.1 takes NEL, U+2028 and U+2029);
# a file that holds one is refused, so no reader sees a line that this edit does not.
OTHER_BREAKS = ("\x0b", "\x0c", "\x1c", "\x1d", "\x1e", "\x85", "\u2028", "\u2029")
PLAIN_VALUE = re.compile(r"[A-Za-z0-9_.+-]{1,64}", re.ASCII)
MAX_BYTES = 256 * 1024  # the most the contents API read of the controls facts takes (eip_dashboard_setup)

# Why an edit was refused, in plain words; the reply keeps the code in brackets.
REFUSAL_WORDS = {
    "line-endings": "the file mixes line endings, or holds a lone carriage return or another character that some "
                    "readers take as a line break, so a line-by-line edit is not safe",
    "not-yaml": "the file is not a YAML mapping that EIP can read",
    "too-large": "the file is larger than 256 KB",
    "section-repeated": "the section appears more than once at the top level of the file",
    "section-not-block": "the section is not written as an indented block (for example it is written on one line in "
                         "braces), so it cannot be edited one line at a time",
    "section-missing": "the file has no such section, and adding one would replace every setting of that section in "
                       "the EIP base policy (without an organisation policy, a section of the repository policy "
                       "replaces the base section whole)",
    "section-not-a-map": "the section does not hold settings (it is a list or a single value)",
    "key-repeated": "the setting appears more than once in its section",
    "value-not-plain": "the current value is not a single plain word on the setting's line (for example a reference "
                       "to another part of the file, or a value spread over several lines)",
    "no-change": "the file already holds that value",
    "edit-not-verified": "the edited file, read back, did not differ from the original in exactly that one setting",
}


class EditRefused(Exception):
    def __init__(self, code):
        super().__init__(code)
        self.code = code


def change(setting):
    """(section, key, value) of a setting box id such as "ai-enabled=on"; None for any id outside the fixed list."""
    if not isinstance(setting, str) or setting.count("=") != 1:
        return None
    control, target = setting.split("=")
    if control not in SETTINGS or target not in TARGETS:
        return None
    section, key = SETTINGS[control]
    return section, key, TARGETS[target]


def _literal(value):
    return "true" if value else "false"


def _newline(text):
    """The line ending of the file: "\\n", or "\\r\\n" when every line ends with it; refused when mixed or a lone
    carriage return appears."""
    if any(ch in text for ch in OTHER_BREAKS):
        raise EditRefused("line-endings")
    if "\r" not in text:
        return "\n"
    if "\r" in text.replace("\r\n", "") or text.count("\n") != text.count("\r\n"):
        raise EditRefused("line-endings")
    return "\r\n"


def _load_map(text, load_yaml_map):
    try:
        data = load_yaml_map(text)
    except Exception:  # noqa: BLE001 - any refusal of the reader (not YAML, too complex, no PyYAML) refuses the edit
        raise EditRefused("not-yaml")
    if not isinstance(data, dict):
        raise EditRefused("not-yaml")
    return data


def _top_key(name):
    return re.compile(re.escape(name) + r":(?=[ \t]|$)")


def _section_range(lines, skip, section, may_add_section):
    """(header index, end index) of the section's block, or None when it is missing and may be added."""
    starts = _top_key(section)
    heads = [i for i, line in enumerate(lines) if i not in skip and starts.match(line)]
    if len(heads) > 1:
        raise EditRefused("section-repeated")
    if not heads:
        if not may_add_section:
            raise EditRefused("section-missing")
        return None
    head = heads[0]
    if not re.fullmatch(re.escape(section) + r":[ \t]*(?:#[^\n]*)?", lines[head]):
        raise EditRefused("section-not-block")
    end = head + 1
    while end < len(lines) and (end in skip or not setup_checks._content(lines[end])
                                or setup_checks._indent(lines[end]) > 0):
        end += 1
    return head, end


def _replace_value(line, indent, key, value):
    match = re.fullmatch(" " * indent + re.escape(key) + r":([ \t]+)([^ \t#]+)((?:[ \t]+#[^\n]*)?)[ \t]*", line)
    if not match or not PLAIN_VALUE.fullmatch(match.group(2)):
        raise EditRefused("value-not-plain")
    return "%s%s:%s%s%s" % (" " * indent, key, match.group(1), _literal(value), match.group(3))


def _edit_lines(lines, section, key, value, may_add_section):
    skip = setup_checks.block_scalar_lines(lines)
    found = _section_range(lines, skip, section, may_add_section)
    if found is None:
        while lines and lines[-1] == "":
            lines.pop()
        return lines + ["%s:" % section, "  %s: %s" % (key, _literal(value)), ""]
    head, end = found
    children = [i for i in range(head + 1, end) if i not in skip and setup_checks._content(lines[i])]
    if not children:
        return lines[:head + 1] + ["  %s: %s" % (key, _literal(value))] + lines[head + 1:]
    indent = setup_checks._indent(lines[children[0]])
    if lines[children[0]].lstrip(" ").startswith("-") or "\t" in lines[children[0]][:indent + 1]:
        raise EditRefused("section-not-a-map")
    starts = re.compile(" " * indent + re.escape(key) + r":(?=[ \t]|$)")
    hits = [i for i in children if setup_checks._indent(lines[i]) == indent and starts.match(lines[i])]
    if len(hits) > 1:
        raise EditRefused("key-repeated")
    if hits:
        out = list(lines)
        out[hits[0]] = _replace_value(lines[hits[0]], indent, key, value)
        return out
    last = max(i for i in range(head + 1, end) if i in skip or setup_checks._content(lines[i]))
    return lines[:last + 1] + ["%s%s: %s" % (" " * indent, key, _literal(value))] + lines[last + 1:]


def set_value(text, section, key, value, may_add_section, load_yaml_map):
    """The policy text with section.key set to value (true or false), changing as few lines as it can.

    may_add_section is True only when an organisation policy is in use, where the layers merge key by key: without one,
    a section of the repository policy replaces the whole section of the EIP base policy, so adding a section would
    change more than one setting. load_yaml_map reads a policy layer as the controls facts do (the safe loader within the
    Review Host's limits). Raises EditRefused with a code of REFUSAL_WORDS."""
    if not isinstance(value, bool):
        raise ValueError("only true or false is written")
    if len(text.encode("utf-8")) > MAX_BYTES:
        raise EditRefused("too-large")
    newline = _newline(text)
    before = _load_map(text, load_yaml_map)
    current = before.get(section)
    if current is not None and not isinstance(current, dict):
        raise EditRefused("section-not-a-map")
    lines = text.replace("\r\n", "\n").split("\n")
    edited = newline.join(_edit_lines(lines, section, key, value, may_add_section))
    if edited == text:
        raise EditRefused("no-change")
    expected = copy.deepcopy(before)
    expected[section] = dict(current or {})
    expected[section][key] = value
    if _load_map(edited, load_yaml_map) != expected:
        raise EditRefused("edit-not-verified")
    return edited


def refusal_words(code):
    return REFUSAL_WORDS.get(code, "the file could not be edited safely")
