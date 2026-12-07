"""One-change edit of the repository policy file for a setting box of the EIP dashboard controls issue (step 4, part 4,
of docs/design/eip-dashboard-issue.md).

  change       the policy section, key and value that a setting box writes, from the fixed list below; None for any
               other box
  set_value    the policy file text with that one value set, edited line by line so the rest of the file (comments,
               blank lines, the order of keys, quoting) stays as it is; raises EditRefused with a reason code when the
               file cannot be edited safely, so the caller refuses in plain words instead of rewriting the whole file

Only values of the fixed forms below are ever written: `true` or `false`, a provider EIP knows, an exact model name of the
strict form (double-quoted, so the safe loader reads it back exactly), or a provisional cost preset. The act workflow
writes a value only when its box is on the list that the current facts render from the policy's allow-lists; a value is
never taken from the issue text.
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
ctl = _load("eip_dashboard_controls", "eip_dashboard_controls.py")

# The setting boxes, as (policy section, key). The control id of a box is "<control>=<target>": for the on and off boxes
# "on" writes true and "off" writes false; for ai-provider the target is a provider EIP knows, in lower case; for ai-model
# it is an exact model name of the strict form (never a pattern such as `gpt-4o*`); for ai-max-cost it is one of the
# provisional presets, an amount per run in the policy's cost currency (`ai.costCurrency`).
SETTINGS = {"ai-enabled": ("ai", "enabled"), "gate-advisory": ("gate", "advisoryOnly"),
            "gate-new-findings-only": ("gate", "newFindingsOnly"), "dashboard-details": ("dashboard", "details"),
            "ai-provider": ("ai", "provider"), "ai-model": ("ai", "model"), "ai-max-cost": ("ai", "maxCostPerRun")}
TARGETS = {"on": True, "off": False}
# The current value on the setting's line: a double-quoted text without escapes, a single-quoted text without a doubled
# quote, or one plain word.
CURRENT_VALUE = r"""("[^"\\\n]*"|'[^'\n]*'|[^ \t#"'][^ \t#]*)"""
# Characters that some readers take as a line break (str.splitlines does, and YAML 1.1 takes NEL, U+2028 and U+2029);
# a file that holds one is refused, so no reader sees a line that this edit does not.
OTHER_BREAKS = ("\x0b", "\x0c", "\x1c", "\x1d", "\x1e", "\x85", "\u2028", "\u2029")
PLAIN_VALUE = re.compile(r"[A-Za-z0-9_.+:/-]{1,128}", re.ASCII)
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
    "section-missing": "the file has no such section, or the section has no settings under it, and writing one "
                       "would replace every setting of that section in the EIP base policy (without an organisation "
                       "policy, a section of the repository policy replaces the base section whole)",
    "byte-order-mark": "the file starts with a byte order mark (an invisible character some editors add), so its first "
                       "line cannot be matched safely",
    "key-not-plain": "the setting's or the section's name is quoted or has a space before its colon",
    "section-not-a-map": "the section does not hold settings (it is a list or a single value)",
    "key-repeated": "a name appears more than once in the same part of the file",
    "value-not-plain": "the current value is not a single plain word on the setting's line, or the file uses a merge "
                       "key (`<<`) or a reference to another part of the file",
    "no-change": "the file already holds that value",
    "edit-not-verified": "the edited file, read back, did not differ from the original in exactly that one setting",
    "effective-not-verified": "the settings that reviews use, worked out from every policy layer (the EIP base, the "
                              "organisation policy and this file), would not differ in exactly that one setting",
}


class EditRefused(Exception):
    def __init__(self, code):
        super().__init__(code)
        self.code = code


def _target_value(control, target):
    """The value a box writes, or None when the target is not of the fixed form of its control."""
    if control == "ai-provider":
        return target if target in ctl.PROVIDERS else None
    if control == "ai-model":
        return target if ctl._name(target) and "*" not in target else None
    if control == "ai-max-cost":
        return float(target) if target in ctl.COST_PRESETS else None
    return TARGETS.get(target)


def change(setting):
    """(section, key, value) of a setting box id such as "ai-enabled=on" or "ai-model=acme-model-large"; None for any id
    outside the fixed list or with a target of another form. Whether the value is on the policy's allow-lists is checked
    by the act workflow against the boxes that the current facts render."""
    if not isinstance(setting, str) or setting.count("=") != 1:
        return None
    control, target = setting.split("=")
    if control not in SETTINGS:
        return None
    value = _target_value(control, target)
    if value is None:
        return None
    section, key = SETTINGS[control]
    return section, key, value


def written(value):
    """True for a value of a form this module writes: true or false, a cost preset, or a name of the strict form."""
    return (isinstance(value, bool) or (isinstance(value, float) and "%.2f" % value in ctl.COST_PRESETS)
            or (isinstance(value, str) and ctl._name(value) is not None))


def literal(value):
    """The YAML text of a value: true or false, an amount with two decimals, or a double-quoted name. A name of the
    strict form holds no quote, backslash or line break, so the safe loader reads the quoted text back exactly."""
    if not written(value):
        raise ValueError("only true or false, a cost preset or a name of the strict form is written")
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, float):
        return "%.2f" % value
    return '"%s"' % value


def _literal(value):
    return literal(value)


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


def _strict_check(text):
    """Reads the text again with a safe loader that refuses a repeated name in one mapping (key-repeated) and a merge key
    `<<` (value-not-plain): with either, the line this edit changes may not be the value a reader takes."""
    import yaml  # noqa: PLC0415 - load_yaml_map has already refused when PyYAML is missing

    class StrictLoader(yaml.SafeLoader):
        def construct_mapping(self, node, deep=False):
            seen = set()
            for key_node, _ in node.value:
                if key_node.tag == "tag:yaml.org,2002:merge":
                    raise EditRefused("value-not-plain")
                key = self.construct_object(key_node, deep=True)
                marker = repr(key)
                if marker in seen:
                    raise EditRefused("key-repeated")
                seen.add(marker)
            return super().construct_mapping(node, deep=deep)

    try:
        yaml.load(text, Loader=StrictLoader)  # noqa: S506 - a subclass of SafeLoader
    except yaml.YAMLError:
        raise EditRefused("not-yaml")


def _load_map(text, load_yaml_map):
    try:
        data = load_yaml_map(text)
    except Exception:  # noqa: BLE001 - any refusal of the reader (not YAML, too complex, no PyYAML) refuses the edit
        raise EditRefused("not-yaml")
    if not isinstance(data, dict):
        raise EditRefused("not-yaml")
    _strict_check(text)
    return data


def _top_key(name):
    return re.compile(re.escape(name) + r":(?=[ \t]|$)")


def _any_spelling(indent, name):
    """The name at that indent in any spelling a YAML reader takes as the same key: plain, quoted, or with spaces before
    the colon."""
    return re.compile(" " * indent + r"""(?:%s|"%s"|'%s')[ \t]*:(?=[ \t]|$)""" % ((re.escape(name),) * 3))


def _refuse_other_spellings(lines, indexes, indent, name, plain_hits):
    others = [i for i in indexes if setup_checks._indent(lines[i]) == indent and _any_spelling(indent, name).match(lines[i])]
    if len(others) != len(plain_hits):
        raise EditRefused("key-not-plain")


def _section_range(lines, skip, section, may_add_section):
    """(header index, end index) of the section's block, or None when it is missing and may be added."""
    starts = _top_key(section)
    heads = [i for i, line in enumerate(lines) if i not in skip and starts.match(line)]
    if len(heads) > 1:
        raise EditRefused("section-repeated")
    _refuse_other_spellings(lines, [i for i in range(len(lines)) if i not in skip], 0, section, heads)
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
    match = re.fullmatch(" " * indent + re.escape(key) + r":([ \t]+)" + CURRENT_VALUE + r"((?:[ \t]+#[^\n]*)?)[ \t]*",
                         line)
    if not match or not (match.group(2)[0] in "\"'" or PLAIN_VALUE.fullmatch(match.group(2))):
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
        if not may_add_section:  # an empty section is null, so the base section applies; filling it replaces that
            raise EditRefused("section-missing")
        return lines[:head + 1] + ["  %s: %s" % (key, _literal(value))] + lines[head + 1:]
    indent = setup_checks._indent(lines[children[0]])
    if lines[children[0]].lstrip(" ").startswith("-") or "\t" in lines[children[0]][:indent + 1]:
        raise EditRefused("section-not-a-map")
    starts = re.compile(" " * indent + re.escape(key) + r":(?=[ \t]|$)")
    hits = [i for i in children if setup_checks._indent(lines[i]) == indent and starts.match(lines[i])]
    if len(hits) > 1:
        raise EditRefused("key-repeated")
    _refuse_other_spellings(lines, children, indent, key, hits)
    if hits:
        out = list(lines)
        out[hits[0]] = _replace_value(lines[hits[0]], indent, key, value)
        return out
    last = max(i for i in range(head + 1, end) if i in skip or setup_checks._content(lines[i]))
    return lines[:last + 1] + ["%s%s: %s" % (" " * indent, key, _literal(value))] + lines[last + 1:]


def _same(current, value):
    """True when the current value already is the value: the same type and value, or, for an amount, a number or a
    quoted number (such as "0.10") equal to it."""
    if isinstance(value, float) and not isinstance(current, bool):
        try:
            return abs(float(str(current).strip()) - value) < 1e-9
        except ValueError:
            return False
    return type(current) is type(value) and current == value


def _effective_check(before, after, section, key, value, effective):
    """effective(layer) is the policy reviews use with that repository layer; it must change in section.key only."""
    try:
        old, new = effective(copy.deepcopy(before)), effective(copy.deepcopy(after))
    except Exception:  # noqa: BLE001 - a layer the Review Host would refuse is not an edit EIP proposes
        raise EditRefused("effective-not-verified")
    expected = copy.deepcopy(old)
    part = expected.get(section)
    expected[section] = dict(part) if isinstance(part, dict) else {}
    expected[section][key] = value
    if new != expected or old == new:
        raise EditRefused("effective-not-verified")


def set_value(text, section, key, value, may_add_section, load_yaml_map, effective=None):
    """The policy text with section.key set to value (true or false, a cost preset or a name), changing as few lines as
    it can.

    may_add_section is True only when an organisation policy is in use, where the layers merge key by key: without one,
    a section of the repository policy replaces the whole section of the EIP base policy, so adding a section would
    change more than one setting; an empty section (a header with nothing under it) counts as missing, because it is
    null and the base section applies. load_yaml_map reads a policy layer as the controls facts do (the safe loader
    within the Review Host's limits). effective, when given, turns a repository layer into the policy reviews use (every
    layer merged, locks applied), and the edit must change it in section.key alone. Raises EditRefused with a code of
    REFUSAL_WORDS."""
    if not written(value):
        raise ValueError("only true or false, a cost preset or a name of the strict form is written")
    if len(text.encode("utf-8")) > MAX_BYTES:
        raise EditRefused("too-large")
    if text.startswith("\ufeff"):
        raise EditRefused("byte-order-mark")
    newline = _newline(text)
    before = _load_map(text, load_yaml_map)
    current = before.get(section)
    if current is not None and not isinstance(current, dict):
        raise EditRefused("section-not-a-map")
    if current is None and not may_add_section:
        raise EditRefused("section-missing")
    if isinstance(current, dict) and key in current and _same(current[key], value):
        raise EditRefused("no-change")
    lines = text.replace("\r\n", "\n").split("\n")
    edited = newline.join(_edit_lines(lines, section, key, value, may_add_section))
    if edited == text:
        raise EditRefused("no-change")
    expected = copy.deepcopy(before)
    expected[section] = dict(current or {})
    expected[section][key] = value
    after = _load_map(edited, load_yaml_map)
    if after != expected:
        raise EditRefused("edit-not-verified")
    if effective is not None:
        _effective_check(before, after, section, key, value, effective)
    return edited


def refusal_words(code):
    return REFUSAL_WORDS.get(code, "the file could not be edited safely")
