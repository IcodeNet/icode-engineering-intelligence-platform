"""Draws docs/images/eip-tower.svg: EIP as a futuristic building.

Usage: python3 make_tower.py <ai-head.webp>
The head at the top is EIP: iCode's AI head artwork, ai-head-640.webp from icode-web public/images/hero/, embedded in the
file (an SVG shown through <img> cannot load other files). Without the argument the script draws its own head in profile,
the earlier artwork. Each floor holds rooms for the work it serves
(checks, gates, repositories, reports). Animated signals travel from EIP
down to every room and back. Colours are the icode-design-tokens dark theme.
"""
import math
import base64
import random
import sys

# icode-design-tokens, dark theme
BG = "#0f172a"
BG_GLOW = "#1e3a8a"
WALL = "#020617"
PANEL = "#1e293b"
PANEL_2 = "#111c31"
LINE = "#334155"
INK = "#ffffff"
SOFT = "#cbd5e1"
MUTED = "#94a3b8"
ACCENT = "#fdba74"
ACCENT_PRESSED = "#fb923c"
ACCENT_INK = "#fed7aa"
INFO = "#38bdf8"
FOCUS = "#7dd3fc"
SUCCESS = "#4ade80"
WARNING = "#facc15"

W, H = 1200, 1180
CX = W / 2
HEADLINE = "'Bebas Neue', 'Oswald', 'Arial Narrow', Impact, sans-serif"
UI = "system-ui, -apple-system, 'Segoe UI', Helvetica, Arial, sans-serif"
MONO = "ui-monospace, SFMono-Regular, Menlo, Consolas, monospace"

random.seed(7)
out = []
add = out.append


def neurons():
    """A faint neural network behind everything."""
    pts = []
    for _ in range(70):
        pts.append((random.uniform(0, W), random.uniform(0, H)))
    add('<g id="neurons" opacity="0.55">')
    for i, (x1, y1) in enumerate(pts):
        near = sorted(pts, key=lambda p: (p[0] - x1) ** 2 + (p[1] - y1) ** 2)[1:4]
        for (x2, y2) in near:
            if (x2, y2) > (x1, y1):
                add(f'<line x1="{x1:.0f}" y1="{y1:.0f}" x2="{x2:.0f}" y2="{y2:.0f}" '
                    f'stroke="{FOCUS}" stroke-opacity="0.16" stroke-width="1"/>')
    for i, (x, y) in enumerate(pts):
        r = random.choice([1.6, 2, 2.4, 3])
        add(f'<circle cx="{x:.0f}" cy="{y:.0f}" r="{r}" fill="{FOCUS}" fill-opacity="0.5">')
        if i % 4 == 0:
            dur = random.uniform(2.5, 5)
            add(f'<animate attributeName="fill-opacity" values="0.2;0.9;0.2" dur="{dur:.1f}s" '
                f'begin="{random.uniform(0, 3):.1f}s" repeatCount="indefinite"/>')
        add('</circle>')
    add('</g>')


# Building geometry
TOWER_X0, TOWER_X1 = 110, 1090
SPINE_X = CX
FLOOR_TOP = 520
FLOOR_H = 136
FLOOR_GAP = 14
ROOM_W, ROOM_H = 200, 84

FLOORS = [
    ("CHECKS", INFO, ["Architecture", "Secrets and safety", "Tests", "API contracts"]),
    ("GATES", SUCCESS, ["Policy merge gate", "AI review", "Reviewer routing", "Audit record"]),
    ("REPOSITORIES", WARNING, ["orders-web", "payments-api", "mobile-app", "data-pipeline"]),
    ("REPORTS", ACCENT_PRESSED, ["Weekly repo health", "Daily digest", "GitHub issues", "Azure Boards"]),
]


HEAD = ("M214 486 C196 430 150 372 150 296 C150 172 238 92 338 92 C420 92 458 150 455 200 "
        "C454 222 471 246 480 263 C484 271 476 276 464 278 C468 291 464 298 457 302 "
        "C463 310 459 318 453 322 C459 337 451 352 431 358 C411 364 394 371 392 402 L394 486 Z")


def inside_head(x, y):
    """Rough test against the head outline (an ellipse that fits it)."""
    return ((x - 312) / 165) ** 2 + ((y - 260) / 175) ** 2 < 1 and y < 470


def brain(cx, cy):
    """EIP's mind: a head in profile. A human face at the front, a graph of
    neurons at the back, with signals running through it."""
    add('<g id="brain">')
    add(f'<circle cx="{cx}" cy="{cy-30}" r="250" fill="url(#halo)"/>')
    s_ = 0.92
    tx, ty = cx - 315 * s_, cy - 240 - 92 * s_ + 40
    add(f'<g transform="translate({tx:.1f} {ty:.1f}) scale({s_})">')
    add(f'<clipPath id="head"><path d="{HEAD}"/></clipPath>')
    add('<clipPath id="back"><rect x="0" y="0" width="352" height="520"/></clipPath>')
    # face: smooth, lit
    add(f'<path d="{HEAD}" fill="url(#skin)"/>')
    # back of the head: neurons
    add('<g clip-path="url(#head)"><g clip-path="url(#back)">')
    add(f'<rect x="0" y="0" width="352" height="520" fill="{WALL}"/>')
    pts = []
    while len(pts) < 58:
        x, y = random.uniform(150, 360), random.uniform(95, 480)
        if inside_head(x, y) or x < 260:
            pts.append((x, y))
    edges = set()
    for i, (x1, y1) in enumerate(pts):
        near = sorted(range(len(pts)), key=lambda j: (pts[j][0]-x1)**2 + (pts[j][1]-y1)**2)[1:4]
        for j in near:
            edges.add(tuple(sorted((i, j))))
    for (i, j) in edges:
        (x1, y1), (x2, y2) = pts[i], pts[j]
        add(f'<line x1="{x1:.0f}" y1="{y1:.0f}" x2="{x2:.0f}" y2="{y2:.0f}" stroke="{FOCUS}" '
            f'stroke-opacity="0.45" stroke-width="1.4"/>')
    for k, (x, y) in enumerate(pts):
        r = random.choice([2.5, 3, 3.5, 4.5])
        col = ACCENT if k % 5 == 0 else FOCUS
        add(f'<circle cx="{x:.0f}" cy="{y:.0f}" r="{r}" fill="{col}">'
            f'<animate attributeName="opacity" values="0.35;1;0.35" dur="{random.uniform(1.6, 3.6):.1f}s" '
            f'begin="{random.uniform(0, 2):.1f}s" repeatCount="indefinite"/></circle>')
    # signals racing along the graph
    elist = list(edges)
    for k in range(14):
        i, j = random.choice(elist)
        (x1, y1), (x2, y2) = pts[i], pts[j]
        dur = random.uniform(0.9, 1.8)
        add(f'<circle r="3" fill="{ACCENT_INK}"><animateMotion path="M {x1:.0f} {y1:.0f} L {x2:.0f} {y2:.0f}" '
            f'dur="{dur:.2f}s" begin="{random.uniform(0, 2):.2f}s" repeatCount="indefinite"/></circle>')
    add('</g></g>')
    # the seam where the face becomes the network: a soft light line
    add(f'<path d="M352 94 C340 200 344 320 360 470" fill="none" stroke="{ACCENT}" stroke-width="2" '
        f'stroke-opacity="0.7" stroke-dasharray="3 6" clip-path="url(#head)"/>')
    # face details: outline, brow, eye, lash, lips light
    add(f'<path d="{HEAD}" fill="none" stroke="{ACCENT_INK}" stroke-opacity="0.8" stroke-width="2.2"/>')
    add(f'<path d="M402 203 q15 -9 29 -1" fill="none" stroke="{ACCENT_INK}" stroke-width="2.4" stroke-linecap="round"/>')
    add(f'<path d="M408 216 q11 -7 22 0 q-11 6 -22 0 Z" fill="{BG}" stroke="{ACCENT_INK}" stroke-width="1.6"/>')
    add(f'<circle cx="421" cy="216" r="3.2" fill="{ACCENT}"><animate attributeName="opacity" '
        f'values="1;0.4;1" dur="3.2s" repeatCount="indefinite"/></circle>')
    add(f'<path d="M430 212 l9 -5" stroke="{ACCENT_INK}" stroke-width="1.6" stroke-linecap="round"/>')
    add(f'<path d="M455 300 q-8 4 -16 1" fill="none" stroke="{ACCENT_INK}" stroke-opacity="0.7" stroke-width="1.6"/>')
    # cheek highlight
    add(f'<path d="M380 120 C430 130 452 180 446 230" fill="none" stroke="{INK}" stroke-opacity="0.18" '
        f'stroke-width="6" stroke-linecap="round"/>')
    add('</g>')
    # crown band with the name
    add(f'<path d="M {cx-230} {cy+80} L {cx+230} {cy+80} L {cx+260} {cy+200} L {cx-260} {cy+200} Z" '
        f'fill="{WALL}" stroke="{ACCENT}" stroke-opacity="0.55" stroke-width="2"/>')
    add(f'<text x="{cx}" y="{cy+150}" text-anchor="middle" font-family="{HEADLINE}" '
        f'font-size="62" letter-spacing="10" fill="{INK}">EIP</text>')
    add(f'<text x="{cx}" y="{cy+182}" text-anchor="middle" font-family="{UI}" font-size="14" '
        f'letter-spacing="4" fill="{ACCENT_INK}">ENGINEERING INTELLIGENCE PLATFORM</text>')
    # neck joining the crown to the tower
    add(f'<path d="M {cx-120} {cy+200} L {cx+120} {cy+200} L {cx+170} {cy+246} L {cx-170} {cy+246} Z" '
        f'fill="{WALL}" stroke="{LINE}" stroke-width="2"/>')
    add('</g>')


def building():
    bottom = FLOOR_TOP + len(FLOORS) * (FLOOR_H + FLOOR_GAP)
    # tower body, slightly tapered
    add(f'<path d="M {TOWER_X0+20} {FLOOR_TOP-24} L {TOWER_X1-20} {FLOOR_TOP-24} '
        f'L {TOWER_X1} {bottom+10} L {TOWER_X0} {bottom+10} Z" fill="{WALL}" fill-opacity="0.82" '
        f'stroke="{LINE}" stroke-width="2"/>')
    # edge light strips
    for x0, x1 in ((TOWER_X0 + 20, TOWER_X0), (TOWER_X1 - 20, TOWER_X1)):
        add(f'<line x1="{x0}" y1="{FLOOR_TOP-24}" x2="{x1}" y2="{bottom+10}" stroke="{FOCUS}" '
            f'stroke-opacity="0.45" stroke-width="2"/>')
    # spine (the lift shaft that carries signals)
    add(f'<rect x="{SPINE_X-14}" y="{FLOOR_TOP-70}" width="28" height="{bottom-FLOOR_TOP+40}" '
        f'rx="6" fill="{PANEL_2}" stroke="{ACCENT}" stroke-opacity="0.35"/>')
    # plinth
    add(f'<rect x="{TOWER_X0-60}" y="{bottom+10}" width="{TOWER_X1-TOWER_X0+120}" height="26" '
        f'rx="4" fill="{PANEL}" stroke="{LINE}"/>')
    add(f'<text x="{CX}" y="{bottom+29}" text-anchor="middle" font-family="{UI}" font-size="13" '
        f'letter-spacing="3" fill="{MUTED}">ICODE.NET</text>')
    return bottom


def floors():
    rooms = []
    for f, (name, colour, labels) in enumerate(FLOORS):
        y = FLOOR_TOP + f * (FLOOR_H + FLOOR_GAP)
        add(f'<g id="floor-{f+1}">')
        add(f'<rect x="{TOWER_X0+30}" y="{y}" width="{TOWER_X1-TOWER_X0-60}" height="{FLOOR_H}" '
            f'rx="10" fill="{BG}" fill-opacity="0.65" stroke="{colour}" stroke-opacity="0.35"/>')
        add(f'<text x="{TOWER_X0+46}" y="{y+22}" font-family="{HEADLINE}" font-size="18" '
            f'letter-spacing="2" fill="{colour}">{name}</text>')
        layout = [SPINE_X - 28 - 2 * ROOM_W - 14, SPINE_X - 28 - ROOM_W,
                  SPINE_X + 28, SPINE_X + 28 + ROOM_W + 14]
        for r, label in enumerate(labels):
            rx = layout[r]
            ry = y + 34
            rooms.append((rx, ry, colour, f, r))
            add('<g class="room">')
            add(f'<rect x="{rx:.0f}" y="{ry}" width="{ROOM_W}" height="{ROOM_H}" rx="8" '
                f'fill="{PANEL}" stroke="{colour}" stroke-width="1.5"/>')
            for k in range(6):
                wx = rx + 16 + k * 29
                add(f'<rect x="{wx:.0f}" y="{ry+12}" width="19" height="8" rx="2" fill="{colour}" '
                    f'fill-opacity="0.25"><animate attributeName="fill-opacity" '
                    f'values="0.15;0.7;0.15" dur="{random.uniform(2.5, 6):.1f}s" '
                    f'begin="{random.uniform(0, 4):.1f}s" repeatCount="indefinite"/></rect>')
            add(f'<text x="{rx + ROOM_W/2:.0f}" y="{ry+56}" text-anchor="middle" font-family="{UI}" '
                f'font-size="16" font-weight="600" fill="{INK}">{label}</text>')
            add('</g>')
        add('</g>')
    return rooms


def signals(rooms, brain_y):
    """Packets leave EIP, run down the spine, into a room, and come back."""
    add('<g id="signals">')
    for i, (rx, ry, colour, f, r) in enumerate(rooms):
        if r in (1, 2):
            door_y = ry + ROOM_H / 2
            door_x = rx + ROOM_W if rx < SPINE_X else rx
            path = f"M {SPINE_X} {brain_y} L {SPINE_X} {door_y} L {door_x:.0f} {door_y}"
        else:
            corridor = ry + ROOM_H + 9
            mid = rx + ROOM_W / 2
            path = (f"M {SPINE_X} {brain_y} L {SPINE_X} {corridor} L {mid:.0f} {corridor} "
                    f"L {mid:.0f} {ry + ROOM_H}")
        pts = path[2:].split(" L ")
        back = "M " + " L ".join(reversed(pts))
        add(f'<path d="{path}" fill="none" stroke="{colour}" stroke-opacity="0.18" stroke-width="1.5"/>')
        begin = i * 0.55
        dur = 2.6 + f * 0.35
        add(f'<circle r="5" fill="{ACCENT}"><animateMotion path="{path}" dur="{dur:.2f}s" '
            f'begin="{begin:.2f}s" repeatCount="indefinite"/>'
            f'<animate attributeName="opacity" values="0;1;1;0" keyTimes="0;0.1;0.85;1" '
            f'dur="{dur:.2f}s" begin="{begin:.2f}s" repeatCount="indefinite"/></circle>')
        add(f'<circle r="4" fill="{colour}"><animateMotion path="{back}" dur="{dur:.2f}s" '
            f'begin="{begin + dur/2:.2f}s" repeatCount="indefinite"/>'
            f'<animate attributeName="opacity" values="0;1;1;0" keyTimes="0;0.1;0.85;1" '
            f'dur="{dur:.2f}s" begin="{begin + dur/2:.2f}s" repeatCount="indefinite"/></circle>')
    add('</g>')


add(f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {W} {H}" width="{W}" height="{H}" '
    f'role="img" aria-labelledby="t d">')
add('<title id="t">EIP: the iCode Engineering Intelligence Platform</title>')
add('<desc id="d">A futuristic tower on a background of neurons. '
    + ("iCode's AI head at the top, a face of light and circuitry, is EIP. " if len(sys.argv) > 1 else 'The brain at the top is EIP. ') +
    'Floors below hold rooms for checks, gates, repositories and reports. Signals travel from EIP '
    'down the central shaft into each room and come back with results.</desc>')
add('<defs>')
add(f'<radialGradient id="sky" cx="30%" cy="18%" r="85%"><stop offset="0" stop-color="{BG_GLOW}"/>'
    f'<stop offset="0.6" stop-color="{BG}"/></radialGradient>')
add(f'<radialGradient id="halo"><stop offset="0" stop-color="{ACCENT}" stop-opacity="0.35"/>'
    f'<stop offset="1" stop-color="{ACCENT}" stop-opacity="0"/></radialGradient>')
add(f'<linearGradient id="glass" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="{FOCUS}" '
    f'stop-opacity="0.16"/><stop offset="1" stop-color="{PANEL_2}" stop-opacity="0.95"/></linearGradient>')
add(f'<linearGradient id="skin" x1="0" y1="0" x2="1" y2="0"><stop offset="0.45" stop-color="{PANEL_2}"/>'
    f'<stop offset="0.8" stop-color="{PANEL}"/><stop offset="1" stop-color="#3b4a63"/></linearGradient>')
add('</defs>')
add(f'<rect width="{W}" height="{H}" fill="url(#sky)"/>')
neurons()
bottom = building()
BRAIN_Y = 250
brain(CX, BRAIN_Y)
rooms = floors()
signals(rooms, FLOOR_TOP - 60)
add('</svg>')

svg = "\n".join(out)
if len(sys.argv) > 1:
    # Replace the drawn head with the AI head artwork: a radial mask fades its edges, and the screen blend lets its dark
    # parts take the tower's blue.
    a = svg.index('<g transform="translate(310.2 -34.6) scale(0.92)">')
    b = svg.rindex('</g>', a, svg.index('<path d="M 370.0 330 L 830.0 330')) + 4
    img = base64.b64encode(open(sys.argv[1], 'rb').read()).decode()
    svg = svg[:a] + ('<defs><radialGradient id="aiheadfade" cx="50%" cy="45%" r="55%"><stop offset="0.62" stop-color="#fff"/>'
                     '<stop offset="1" stop-color="#000"/></radialGradient><mask id="aiheadmask">'
                     '<rect x="420" y="-40" width="360" height="450" fill="url(#aiheadfade)"/></mask></defs>'
                     f'<image href="data:image/webp;base64,{img}" x="420" y="-40" width="360" height="450" '
                     'preserveAspectRatio="xMidYMid slice" mask="url(#aiheadmask)" style="mix-blend-mode:screen"/>') + svg[b:]
open("eip-tower.svg", "w").write(svg)
print("rooms", len(rooms), "bottom", bottom)
