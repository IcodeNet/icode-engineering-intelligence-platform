"""Renders an EIP sticky PR comment to a PNG for the README.

The input is the comment's HTML exactly as GitHub renders it, so the image
matches what reviewers see. Shields.io badges are drawn locally in the same
colours, and the chosen <details> sections are opened.

Usage:
  gh api repos/<org>/<repo>/issues/<n>/comments \
    -H "Accept: application/vnd.github.full+json" \
    --jq '[.[]|select(.user.login=="github-actions[bot]")][0].body_html' > comment.html
  npm install github-markdown-css@5
  python3 render_report.py comment.html out.png \
    --css node_modules/github-markdown-css/github-markdown-light.css \
    --open "Why EIP|Findings" [--only Findings] [--max-items 4]

Needs Google Chrome (headless) and Pillow.
"""
import argparse
import html
import os
import re
import subprocess
import tempfile
import urllib.parse

from PIL import Image, ImageChops


def badges(body):
    def badge(match):
        canonical = re.search(r'data-canonical-src="([^"]+)"', match.group(0))
        path = urllib.parse.urlparse(html.unescape(canonical.group(1))).path
        parts = re.split(r"(?<!-)-(?!-)", path.split("/badge/")[1])
        label, message, colour = [p.replace("--", "-").replace("_", " ") for p in parts[:3]]
        return (
            f'<span class="b"><span class="bl">{html.escape(label)}</span>'
            f'<span class="bm" style="background:#{colour}">{html.escape(message)}</span></span>'
        )

    body = re.sub(r"<a[^>]*>\s*(<img[^>]*data-canonical-src[^>]*>)\s*</a>", lambda m: m.group(1), body)
    return re.sub(r'<img[^>]*data-canonical-src="https://img\.shields\.io[^>]*>', badge, body)


def details_block(body, key):
    pattern = r"<details>\s*<summary>(?:(?!</summary>).)*" + re.escape(key) + r".*?</details>"
    return re.search(pattern, body, re.S).group(0)


def keep_items(block, limit):
    listing = re.search(r"(<ul[^>]*>)(.*)(</ul>)", block, re.S)
    items = re.findall(r"<li>.*?</li>", listing.group(2), re.S)
    return block[: listing.start()] + listing.group(1) + "".join(items[:limit]) + listing.group(3) + block[listing.end():]


def page(body, css):
    return f"""<!doctype html><html><head><meta charset="utf-8"><style>{css}
html,body{{margin:0;background:#fff}}
.frame{{width:900px;padding:24px;box-sizing:border-box;font-family:-apple-system,BlinkMacSystemFont,"Segoe UI","Noto Sans",Helvetica,Arial,sans-serif}}
.card{{border:1px solid #d1d9e0;border-radius:6px;overflow:hidden}}
.hdr{{background:#f6f8fa;border-bottom:1px solid #d1d9e0;padding:8px 16px;font-size:14px;color:#59636e}}
.hdr b{{color:#1f2328}}
.markdown-body{{padding:16px;font-size:14px}}
.b{{display:inline-flex;font:11px/18px Verdana,Geneva,sans-serif;vertical-align:middle}}
.bl{{background:#555;color:#fff;padding:0 6px}} .bm{{color:#fff;padding:0 6px}}
</style></head><body><div class="frame"><div class="card">
<div class="hdr"><b>github-actions</b> bot commented</div>
<article class="markdown-body">{body}</article></div></div></body></html>"""


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("comment_html")
    parser.add_argument("out_png")
    parser.add_argument("--css", required=True)
    parser.add_argument("--open", default="", help="summary texts of <details> to open, separated by |")
    parser.add_argument("--only", help="keep only the title and this <details> section")
    parser.add_argument("--max-items", type=int, default=0, help="keep the first N list items of --only")
    args = parser.parse_args()

    body = open(args.comment_html, encoding="utf-8").read()
    if args.only:
        block = details_block(body, args.only)
        if args.max_items:
            block = keep_items(block, args.max_items)
        body = re.search(r"<h1[^>]*>.*?</h1>", body, re.S).group(0) + block
    body = badges(body)
    for key in filter(None, args.open.split("|")):
        body = re.sub(
            r"<details>(\s*<summary>(?:(?!</summary>).)*" + re.escape(key) + ")",
            r"<details open>\1",
            body,
            flags=re.S,
        )

    with tempfile.TemporaryDirectory() as tmp:
        html_path = os.path.join(tmp, "page.html")
        shot = os.path.join(tmp, "shot.png")
        with open(html_path, "w", encoding="utf-8") as f:
            f.write(page(body, open(args.css, encoding="utf-8").read()))
        subprocess.run(
            ["google-chrome", "--headless=new", "--no-sandbox", "--disable-gpu", "--hide-scrollbars",
             "--force-device-scale-factor=2", "--window-size=900,6000", f"--screenshot={shot}",
             f"file://{html_path}"],
            check=True, capture_output=True, timeout=120,
        )
        image = Image.open(shot).convert("RGB")

    box = ImageChops.difference(image, Image.new("RGB", image.size, (255, 255, 255))).getbbox()
    image = image.crop((0, 0, image.width, box[3] + 48))
    image = image.resize((image.width * 2 // 3, image.height * 2 // 3), Image.LANCZOS)
    image.quantize(colors=128, method=Image.Quantize.MEDIANCUT).save(args.out_png, optimize=True)


if __name__ == "__main__":
    main()
