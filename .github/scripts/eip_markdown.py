"""Escapes untrusted text (finding messages, rule ids, file paths) for the Markdown that the PR comment and the inline
suggestion comments carry. It is the Python twin of MarkdownText.Escape in review-host/src/ReviewHost.Core/MarkdownText.cs and
gives the same result for the same text: the escaped text shows the original characters and forms no link (written or automatic:
URL, www. and e-mail autolinks), reference, image, table break, HTML or mention.

Used by build-pr-comment.sh (its source is placed before the program text) and by post-suggestions.py (which loads it by path).
It needs only the standard library.
"""
import re
import unicodedata

SPECIAL = "\\`*_{}[]()#+!|~"
# Invisible; placed before an "&#64;" (an escaped "@") it stops an e-mail address from becoming a link.
WORD_JOINER = "\u2060"

_FLAGS = re.ASCII | re.IGNORECASE
_SCHEME_SEPARATOR = re.compile(r"://")
_WWW_PREFIX = re.compile(r"(?<![A-Za-z0-9])(www)\.", _FLAGS)
_MAIL_SCHEME = re.compile(r"(?<![A-Za-z0-9])(mailto|xmpp):", _FLAGS)
_ISSUE_REFERENCE = re.compile(r"(?<=\\)#(?=[0-9])")
_GH_REFERENCE = re.compile(r"(?<![A-Za-z0-9])(GH)-(?=[0-9])", _FLAGS)


def _break_autolinks(escaped):
    text = _SCHEME_SEPARATOR.sub(lambda m: "\\://", escaped)
    text = _WWW_PREFIX.sub(lambda m: m.group(1) + "\\.", text)
    text = _MAIL_SCHEME.sub(lambda m: m.group(1) + "\\:", text)
    text = text.replace("&#64;", WORD_JOINER + "&#64;")
    text = _ISSUE_REFERENCE.sub(lambda m: "#" + WORD_JOINER, text)
    return _GH_REFERENCE.sub(lambda m: m.group(1) + "\\-", text)


def md_escape(text):
    """Untrusted text as literal inline Markdown. Control characters (a run of them is one space) become a space; "&", "<", ">"
    and "@" are HTML-encoded; the Markdown specials are backslash-escaped; then every autolink is broken: the colon of each
    "scheme://", the dot of a word-initial "www.", the colon of a word-initial "mailto:" or "xmpp:", a word joiner before each
    "&#64;", a word joiner between an escaped "#" and a digit, and the hyphen of "GH-" before a digit."""
    out = []
    previous_break = False
    for ch in str(text if text is not None else ""):
        if unicodedata.category(ch) == "Cc":
            if not previous_break:
                out.append(" ")
            previous_break = True
            continue
        previous_break = False
        if ch == "&":
            out.append("&amp;")
        elif ch == "<":
            out.append("&lt;")
        elif ch == ">":
            out.append("&gt;")
        elif ch == "@":
            out.append("&#64;")
        elif ch in SPECIAL:
            out.append("\\" + ch)
        else:
            out.append(ch)
    return _break_autolinks("".join(out))
