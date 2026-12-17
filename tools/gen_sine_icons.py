#!/usr/bin/env python3
"""Compile SinE-Icons (upstream v2.0.0) + STools local spec-compliant SVG masters into C# NativeAOT static tables."""

from __future__ import annotations
import argparse
import json
import re
from pathlib import Path
from xml.etree import ElementTree as ET

SVG_NS = "{http://www.w3.org/2000/svg}"
SUPPORTED_SVG_TAGS = {f"{SVG_NS}svg", f"{SVG_NS}path", f"{SVG_NS}circle"}
SUPPORTED_PATH_OPS = set("MLHVCAQZz")
OPTICAL_SIZES = (12, 16, 20, 24)

# Curated upstream SinE-Icons subset required by STools (keeps NativeAOT binary compact).
UPSTREAM_ICON_IDS = [
    "home",
    "menu",
    "search",
    "paste",
    "sun",
    "monitor",
    "upload",
    "send",
    "copy",
    "link",
    "shield",
    "sliders",
    "keyboard",
    "settings",
    "check",
    "close",
    "plus",
    "minus",
    "chevron-down",
    "chevron-up",
    "chevron-left",
    "chevron-right",
    "refresh",
    "edit",
    "trash",
    "folder",
    "folder-open",
    "download",
    "external-link",
    "info",
    "warning",
    "error-circle",
    "check-circle",
    "lock",
    "unlock",
    "pin",
    "eye",
    "eye-off",
    "more",
    "power",
    "terminal",
    "list",
    "layers",
    "filter",
]

# Local STools-specific icons authored strictly to SinE-Icons v2.0.0 spec (kept local, not pushed upstream).
LOCAL_ICON_IDS = [
    ("translate", "屏幕翻译"),
    ("touchpad", "三指拖动"),
    ("keymouse", "键鼠共享"),
    ("ai-spark", "AI 服务"),
]

TOKEN_RE = re.compile(r"[A-Za-z]|[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?")


def pascal_case(icon_id: str) -> str:
    return "".join(part.capitalize() for part in icon_id.split("-"))


def fmt_f(val: float) -> str:
    if abs(val) < 1e-6:
        return "0f"
    s = f"{val:.4f}".rstrip("0").rstrip(".")
    return s + "f"


def parse_path_d(d: str, svg_path: Path) -> list[tuple[str, list[float]]]:
    tokens = TOKEN_RE.findall(d)
    cmds: list[tuple[str, list[float]]] = []
    i = 0
    op = ""
    while i < len(tokens):
        tok = tokens[i]
        if len(tok) == 1 and tok.isalpha():
            if tok not in SUPPORTED_PATH_OPS:
                raise ValueError(f"Unsupported SVG path command '{tok}' in {svg_path}")
            op = tok
            i += 1
            if op in ("Z", "z"):
                cmds.append(("Z", []))
                continue
        if not op:
            raise ValueError(f"Unexpected numeric token '{tok}' before command in {svg_path}")

        def take(n: int) -> list[float]:
            nonlocal i
            if i + n > len(tokens):
                raise ValueError(f"Truncated '{op}' command in {svg_path}")
            vals = [float(tokens[i + k]) for k in range(n)]
            i += n
            return vals

        if op == "M":
            cmds.append(("M", take(2)))
            op = "L"
        elif op == "L":
            cmds.append(("L", take(2)))
        elif op == "H":
            cmds.append(("H", take(1)))
        elif op == "V":
            cmds.append(("V", take(1)))
        elif op == "C":
            cmds.append(("C", take(6)))
        elif op == "Q":
            cmds.append(("Q", take(4)))
        elif op == "A":
            cmds.append(("A", take(7)))
        else:
            raise ValueError(f"Unsupported command '{op}' in {svg_path}")
    return cmds


def parse_svg_primitives(svg_path: Path, default_stroke: float) -> list[dict]:
    root = ET.fromstring(svg_path.read_text(encoding="utf-8"))
    prims: list[dict] = []
    for elem in root:
        if elem.tag not in SUPPORTED_SVG_TAGS:
            raise ValueError(f"Unsupported SVG element '{elem.tag}' in {svg_path}")
        fill_attr = elem.attrib.get("fill", "none").strip()
        stroke_attr = elem.attrib.get("stroke", "currentColor").strip()
        is_fill = fill_attr != "none" and fill_attr != ""
        has_stroke = stroke_attr != "none"
        sw = float(elem.attrib.get("stroke-width", default_stroke)) if has_stroke else 0.0

        if elem.tag == f"{SVG_NS}path":
            d = elem.attrib.get("d", "")
            cmds = parse_path_d(d, svg_path)
            prims.append({"kind": "path", "fill": is_fill, "stroke": has_stroke, "sw": sw, "cmds": cmds})
        elif elem.tag == f"{SVG_NS}circle":
            cx = float(elem.attrib.get("cx", "0"))
            cy = float(elem.attrib.get("cy", "0"))
            r = float(elem.attrib.get("r", "0"))
            prims.append({"kind": "circle", "fill": is_fill, "stroke": has_stroke, "sw": sw, "cx": cx, "cy": cy, "r": r})
    return prims


def default_stroke_for_size(sz: int) -> float:
    return {12: 1.0, 16: 1.0, 20: 1.35, 24: 1.5}[sz]


def generate(upstream_dir: Path, local_dir: Path, out_file: Path) -> None:
    manifest = json.loads((upstream_dir / "manifest.json").read_text(encoding="utf-8"))
    version = manifest["version"]
    label_by_id = {item["id"]: item["label"] for item in manifest["icons"]}

    all_entries: list[tuple[str, str, Path]] = []
    for icon_id in UPSTREAM_ICON_IDS:
        if icon_id not in label_by_id:
            raise ValueError(f"Upstream SinE-Icons missing expected icon '{icon_id}'")
        all_entries.append((icon_id, label_by_id[icon_id], upstream_dir / "icons"))
    for icon_id, label in LOCAL_ICON_IDS:
        all_entries.append((icon_id, label, local_dir))

    # Flatten into compact tables:
    # - CmdOp[] + CmdData[] (float args)
    # - Prim[] (kind, flags, strokeWidth, cmdStart, cmdCount / cx,cy,r)
    # - Master[] (primStart, primCount) indexed by iconIndex * 4 + sizeIndex
    cmd_ops: list[int] = []
    cmd_args: list[float] = []
    prims_out: list[tuple[int, float, int, int, float, float, float]] = []
    masters_out: list[tuple[int, int]] = []

    op_code = {"M": 1, "L": 2, "H": 3, "V": 4, "C": 5, "Q": 6, "A": 7, "Z": 8}

    for icon_id, _label, base_dir in all_entries:
        for sz in OPTICAL_SIZES:
            svg_path = base_dir / str(sz) / f"{icon_id}.svg"
            if not svg_path.is_file():
                raise FileNotFoundError(f"Missing SVG master: {svg_path}")
            prims = parse_svg_primitives(svg_path, default_stroke_for_size(sz))
            p_start = len(prims_out)
            for p in prims:
                flags = (1 if p["fill"] else 0) | (2 if p["stroke"] else 0)
                if p["kind"] == "circle":
                    flags |= 4
                    prims_out.append((flags, p["sw"], 0, 0, p["cx"], p["cy"], p["r"]))
                else:
                    c_start = len(cmd_ops)
                    arg_start = len(cmd_args)
                    for op, vals in p["cmds"]:
                        cmd_ops.append(op_code[op])
                        cmd_args.extend(vals)
                    prims_out.append((flags, p["sw"], c_start, len(p["cmds"]), float(arg_start), 0.0, 0.0))
            masters_out.append((p_start, len(prims)))

    lines: list[str] = [
        f"// Auto-generated by tools/gen_sine_icons.py (SinE Icons v{version} + STools local icons) — DO NOT EDIT BY HAND.",
        "#nullable enable",
        "",
        "namespace SinE.Icons;",
        "",
        "internal enum SineIconId : ushort",
        "{",
    ]
    for idx, (icon_id, label, _) in enumerate(all_entries):
        lines.append(f"    {pascal_case(icon_id)} = {idx}, // {icon_id} ({label})")
    lines += [
        "}",
        "",
        "internal readonly struct SineIconPrim",
        "{",
        "    public readonly byte Flags; // bit0=Fill, bit1=Stroke, bit2=Circle",
        "    public readonly float StrokeWidth;",
        "    public readonly int CmdStart;",
        "    public readonly int CmdCount;",
        "    public readonly float A; // Circle.Cx or Path.ArgStart",
        "    public readonly float B; // Circle.Cy",
        "    public readonly float C; // Circle.R",
        "",
        "    public bool IsFill => (Flags & 1) != 0;",
        "    public bool IsStroke => (Flags & 2) != 0;",
        "    public bool IsCircle => (Flags & 4) != 0;",
        "    public int ArgStart => (int)A;",
        "",
        "    public SineIconPrim(byte flags, float strokeWidth, int cmdStart, int cmdCount, float a, float b, float c)",
        "    {",
        "        Flags = flags; StrokeWidth = strokeWidth; CmdStart = cmdStart; CmdCount = cmdCount;",
        "        A = a; B = b; C = c;",
        "    }",
        "}",
        "",
        "internal static class SineIconData",
        "{",
        f'    public const string Version = "{version}";',
        f"    public const int IconCount = {len(all_entries)};",
        "    public static readonly int[] OpticalSizes = [12, 16, 20, 24];",
        "",
        "    public static int SelectOpticalSize(float logicalDip) =>",
        "        logicalDip < 16f ? 12 : logicalDip < 20f ? 16 : logicalDip < 24f ? 20 : 24;",
        "",
        "    public static int OpticalSizeIndex(int opticalSize) => opticalSize switch",
        "    {",
        "        12 => 0,",
        "        16 => 1,",
        "        20 => 2,",
        "        _ => 3,",
        "    };",
        "",
        "    // Indexed by ((int)id * 4 + sizeIndex) -> (PrimStart, PrimCount)",
        "    public static readonly (int Start, int Count)[] Masters = [",
    ]
    for i in range(0, len(masters_out), 4):
        chunk = ", ".join(f"({s},{c})" for s, c in masters_out[i : i + 4])
        lines.append(f"        {chunk},")
    lines += [
        "    ];",
        "",
        "    public static readonly SineIconPrim[] Prims = [",
    ]
    for flags, sw, cs, cc, a, b, c in prims_out:
        lines.append(f"        new({flags}, {fmt_f(sw)}, {cs}, {cc}, {fmt_f(a)}, {fmt_f(b)}, {fmt_f(c)}),")
    lines += [
        "    ];",
        "",
        "    // 1=M(2), 2=L(2), 3=H(1), 4=V(1), 5=C(6), 6=Q(4), 7=A(7), 8=Z(0)",
        "    public static readonly byte[] CmdOps = [",
    ]
    for i in range(0, len(cmd_ops), 32):
        lines.append("        " + ", ".join(str(x) for x in cmd_ops[i : i + 32]) + ",")
    lines += [
        "    ];",
        "",
        "    public static readonly float[] CmdArgs = [",
    ]
    for i in range(0, len(cmd_args), 16):
        lines.append("        " + ", ".join(fmt_f(x) for x in cmd_args[i : i + 16]) + ",")
    lines += [
        "    ];",
        "}",
        "",
    ]

    out_file.parent.mkdir(parents=True, exist_ok=True)
    out_file.write_text("\n".join(lines), encoding="utf-8", newline="\n")
    print(f"Generated {out_file} ({len(all_entries)} icons x 4 sizes, {len(prims_out)} prims, {len(cmd_ops)} cmds)")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--upstream-icons", type=Path, required=True)
    parser.add_argument("--local-icons", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    generate(args.upstream_icons.resolve(), args.local_icons.resolve(), args.out.resolve())


if __name__ == "__main__":
    main()
