"""Generates SimVars.json, the SimVar catalogue behind the search on the SimVars page.

SimVars cannot be enumerated from a running sim, so the catalogue is baked at dev time
from two sources:

1. The MSFS SDK SimvarWatcher sample (textsimvars.cs, units.cs): SimVars.Names and
   SimVars.DefaultUnits are parallel arrays giving the unit SimConnect actually accepts for
   each SimVar (the docs' unit text, e.g. "Pounds per square foot (psf)" or
   "Enum:0 = auto ...", often is not a valid SimConnect unit string). units.cs lists every
   unit for the unit picker.
2. The MSFS SDK docs (the MSFS_SDK_Docs markdown checkout): category, index type,
   description and the documented units, from msfs2024 first, msfs2020 as fallback.

Usage:
    python gen_simvars.py <SimvarWatcher sample dir> <MSFS_SDK_Docs root> <output-json>

e.g.
    python gen_simvars.py "C:/MSFS 2024 SDK/Samples/VisualStudio/SimvarWatcher" \
        C:/GitHub/MSFS_SDK_Docs MSFSVariableWatcher/Data/SimVars.json
"""

import json
import re
import sys
from pathlib import Path

DOC_SETS = [
    ("2024", "msfs2024/flighting/programming-apis/simvars"),
    ("2020", "msfs2020/Programming_Tools/SimVars"),
]

# Pages under the SimVar folders that are not SimVar tables.
SKIP_PAGES = {"simulation-variables", "simulation-variable-units",
              "simulation_variables", "simulation_variable_units"}

ARRAY_RE = re.compile(r"string\[\]\s+(\w+)\s*=\s*new\s+string\[\]\s*\{(.*?)\};", re.S)
STRING_RE = re.compile(r'"([^"]*)"')
BACKTICK_RE = re.compile(r"`([^`]+)`")
LINK_RE = re.compile(r"\[([^\]]*)\]\([^)]*\)")
NAME_RE = re.compile(r"^[A-Z0-9][A-Z0-9 _]*[A-Z0-9]$")


# ---------------------------------------------------------------- SDK sample tables

def read_arrays(path):
    """Returns {array name: [entries]} for every C# string array literal in <path>."""
    text = path.read_text(encoding="utf-8-sig")
    return {m.group(1): STRING_RE.findall(m.group(2)) for m in ARRAY_RE.finditer(text)}


def read_sample(sample):
    arrays = read_arrays(sample / "textsimvars.cs")
    names, units = arrays["Names"], arrays["DefaultUnits"]
    if len(names) != len(units):
        sys.exit(f"Names ({len(names)}) and DefaultUnits ({len(units)}) differ in length")

    default_units = {}
    for name, unit in zip(names, units):
        name = name.strip()
        if name and name != "NONE" and name not in default_units:
            default_units[name] = unit.strip()

    unit_names = {u.strip() for u in read_arrays(sample / "units.cs")["Names"] if u.strip()}
    return default_units, unit_names


# ---------------------------------------------------------------- SDK docs tables

def clean(cell):
    """Strips markdown (links, note icons, emphasis, escapes) and collapses whitespace."""
    text = LINK_RE.sub(r"\1", cell)
    text = text.replace("\U0001F4A1\uFE0E", "").replace("\U0001F4A1", "")
    text = text.replace("`", "").replace("***", "").replace("**", "")
    text = text.replace(r"\*", "*").replace(r"\_", "_").replace(r"\|", "|")
    text = re.sub(r"\s+", " ", text).strip()
    return "" if text.upper() in ("N/A", "-") else text


def tidy_units(text):
    """The 2024 docs run enum lists together ("Enum:0 = auto1 = off"); give them air."""
    if not re.match(r"^(Enum|Flags|Mask)\b", text, re.I):
        return text  # e.g. "RPM (0 to 16384 = 0 to 100%)" must stay as it is
    text = re.sub(r"^(Enum|Flags|Mask)\s*:\s*", r"\1: ", text, flags=re.I)
    # Left-to-right, so "x16 = y" splits before 16, not between 1 and 6.
    text = re.sub(r"(?<=[^\s:;])(\d+ = )", r"; \1", text)
    # The 2020 docs number list items instead: "Enum: 1. 0 = auto 2. 1 = off".
    text = re.sub(r"\s\d+\.\s+(?=\d+ = )", "; ", text)
    return text.replace(":;", ":").strip()


def split_row(line):
    line = line.strip()
    if line.startswith("|"):
        line = line[1:]
    if line.endswith("|"):
        line = line[:-1]
    # Cells never contain an escaped pipe in these pages, so a plain split is safe.
    return [c.strip() for c in line.split("|")]


def parse_page(path, version):
    """Yields dicts (name, category, index, description, units) for every SimVar row."""
    category = re.sub(r"[-_]", " ", path.stem).title()
    header = []

    for raw in path.read_text(encoding="utf-8", errors="replace").splitlines():
        line = raw.strip()
        if line.startswith("# "):
            category = line[2:].strip()
            continue
        if not line.startswith("|"):
            continue

        cells = split_row(line)
        if all(re.fullmatch(r":?-{2,}:?", c) for c in cells if c):
            continue
        if cells[0].lower().startswith("simulation variable"):
            header = [c.lower() for c in cells]
            continue

        m = BACKTICK_RE.search(cells[0])
        if not m:
            continue
        name = m.group(1).strip()
        index = ""
        # The 2020 docs suffix the name: "ENG COMBUSTION:index", "FUELSYSTEM PUMP SWITCH:N".
        if ":" in name:
            name, suffix = name.split(":", 1)
            name = name.strip()
            index = "Index" if suffix.strip().lower() in ("index", "n") else suffix.strip()
        if not NAME_RE.fullmatch(name):
            continue

        # The header rows are unreliable (missing or extra columns), the data rows are not:
        #   2024: name | index | description | units | settable
        #   2024 (breaker table): name | index | units | settable
        #   2020: name | description | units | settable
        if version == "2024" and len(cells) >= 5:
            index, desc, raw_units = clean(cells[1]), clean(cells[2]), cells[3]
        elif version == "2024" and len(cells) == 4 and "description" not in header:
            index, desc, raw_units = clean(cells[1]), "", cells[2]
        elif len(cells) >= 4:
            desc, raw_units = clean(cells[1]), cells[2]
        else:
            continue

        units = clean(raw_units)
        if units.lower().startswith("struct") or "SIMCONNECT_DATA" in units:
            # The link text is mangled ("Struct structstructure"); the link anchor or the
            # SIMCONNECT_DATA_* type names the structure.
            kind = re.search(r"SIMCONNECT_DATA_(\w+)", raw_units) or re.search(r"#(\w+)\)", raw_units)
            units = f"Struct ({kind.group(1).upper()})" if kind else "Struct"

        yield {
            "name": name,
            "category": category,
            "index": index,
            "description": desc,
            "docUnits": tidy_units(units),
        }


def read_docs(root):
    """Returns {name: entry} with 2024 info taking precedence over 2020."""
    entries = {}
    for version, rel in DOC_SETS:
        folder = root / rel
        if not folder.is_dir():
            print(f"WARNING: {folder} not found, skipping")
            continue
        for path in sorted(folder.rglob("*.md")):
            if path.stem.lower() in SKIP_PAGES:
                continue
            for row in parse_page(path, version):
                existing = entries.get(row["name"])
                if existing is None:
                    row["sims"] = [version]
                    entries[row["name"]] = row
                else:
                    if version not in existing["sims"]:
                        existing["sims"].append(version)
                    # Fill gaps a newer page left empty.
                    for key in ("index", "description", "docUnits"):
                        if not existing[key] and row[key]:
                            existing[key] = row[key]
    return entries


# ---------------------------------------------------------------- merge

def reading_unit(name, default_units, doc_units):
    """The unit to read with: the sample's SimConnect unit, else a safe guess from the docs."""
    if name in default_units:
        unit = default_units[name]
        if "SIMCONNECT_DATA" in unit:
            return unit
        # A few list alternatives ("Bool, string", "inch of mercury, inHg"); take the first.
        return unit.split(",")[0].strip() or "number"
    low = doc_units.lower()
    if low.startswith("string"):
        return "string"
    if low.startswith("bool"):
        return "Bool"
    if low.startswith(("enum", "flags", "mask")):
        return "Enum"
    # Docs unit text is free-form ("Pounds per square foot (psf)"); "number" always works.
    return "number"


def main():
    if len(sys.argv) != 4:
        print(__doc__)
        sys.exit(1)

    sample, docs_root, out = Path(sys.argv[1]), Path(sys.argv[2]), Path(sys.argv[3])

    default_units, unit_names = read_sample(sample)
    docs = read_docs(docs_root)

    simvars = []
    for name in sorted(set(default_units) | set(docs)):
        doc = docs.get(name, {})
        unit = reading_unit(name, default_units, doc.get("docUnits", ""))
        # LATLONALT / XYZ structures need their own SimConnect data type; the page cannot
        # read them yet, so they are listed (searchable) but flagged.
        is_struct = "SIMCONNECT_DATA" in unit or "STRUCT" in doc.get("docUnits", "").upper()
        if is_struct:
            unit = ""
        simvars.append({
            "name": name,
            "unit": unit,
            "isStruct": is_struct,
            "category": doc.get("category", "Other"),
            "index": doc.get("index", ""),
            "description": doc.get("description", ""),
            "docUnits": doc.get("docUnits", ""),
            "sims": doc.get("sims", []),
        })

    units = set(unit_names)
    units.update(s["unit"] for s in simvars if s["unit"])

    data = {"simVars": simvars, "units": sorted(units, key=str.lower)}
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_text(json.dumps(data, indent=1, ensure_ascii=False) + "\n", encoding="utf-8")

    documented = sum(1 for s in simvars if s["description"] or s["docUnits"])
    print(f"{len(simvars)} simvars ({documented} documented, "
          f"{len(simvars) - len(default_units)} docs-only), {len(units)} units -> {out}")


if __name__ == "__main__":
    main()
