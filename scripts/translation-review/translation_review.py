"""Spreadsheet round trip for a native speaker's review of a machine-made translation, web app and Omni apps together.

  python translation_review.py export --language nl --omni ../Omni --out dutch-review.xlsx [--notes doubts.json]
  python translation_review.py import --language nl --omni ../Omni --file dutch-review.xlsx

Needs Python 3.10+ and openpyxl.

Export writes one row per English/translation pair that nobody has checked. The reviewer puts better text in "Correction", or
any mark in "OK". Import writes corrections to every place that uses the pair and marks those places reviewed: the resx
comment "machine-translated" becomes "reviewed", and the status changes in Omni's packages/i18n/review/<language>-review.csv and
in <language>-review.csv beside the starter content (seed-<language>.json and the Academy manifests, which hold no comments). A row
left blank stays unreviewed. A row whose text has changed since the export is reported and skipped.
"""

import argparse
import csv
import json
import re
import sys
from pathlib import Path
from xml.sax.saxutils import escape, unescape

CORE = Path(__file__).resolve().parents[2]
LOCALIZATION = CORE / "Core" / "Resgrid.Localization"
SEED = CORE / "Core" / "Resgrid.Model" / "SeedContent" / "Translations"
ACADEMY = CORE / "Core" / "Resgrid.Model" / "Academy" / "Manifests"
UNREVIEWED, REVIEWED = "machine-translated", "reviewed"
HEADER = ["Nr", "App", "Screen", "English", "Translation", "Question", "Correction", "OK"]
PLACEHOLDER = re.compile(r"\{\{[^}]*\}\}|\{\d+[^}]*\}|</?[a-zA-Z][^>]*>")
DATA = re.compile(r'<data (?P<attributes>[^>]*)>(?P<body>.*?)</data>', re.S)
VALUE = re.compile(r"<value>(.*?)</value>", re.S)
COMMENT = re.compile(r"<comment>(.*?)</comment>", re.S)
QUOTES = {"&quot;": '"', "&apos;": "'"}


def read(path):
    return path.read_bytes().decode("utf-8")


def write(path, text):
    path.write_bytes(text.encode("utf-8"))


def lines(text):
    return text.replace("\r\n", "\n")


def resx_strings(path):
    """name -> (value, comment)"""
    found = {}
    text = read(path)
    for match in DATA.finditer(text[max(text.rfind("</resheader>"), 0):]):
        name = re.search(r'name="([^"]*)"', match["attributes"])
        value, comment = VALUE.search(match["body"]), COMMENT.search(match["body"])
        if name and value:
            found[unescape(name[1], QUOTES)] = (lines(unescape(value[1], QUOTES)), comment[1] if comment else "")
    return found


def web_files(language):
    return sorted(p for p in LOCALIZATION.rglob(f"*.{language}.resx") if not {"bin", "obj"} & set(p.parts))


def web_places(language):
    for path in web_files(language):
        english = resx_strings(path.with_name(path.name[: -len(f".{language}.resx")] + ".en.resx"))
        for key, (text, comment) in resx_strings(path).items():
            if comment == UNREVIEWED and key in english:
                yield "Web", path.name.split(".")[0], (path, key), english[key][0], text


def content_table(language):
    path = SEED / "review" / f"{language}-review.csv"
    if not path.exists():
        return path, [["source", "english", "translation", "status"]]
    with path.open(encoding="utf-8", newline="") as file:
        return path, list(csv.reader(file))


def content_places(language):
    for source, english, text, status in content_table(language)[1][1:]:
        if status == "machine":
            yield "Web", source, (source, english), english, text


def omni_table(omni, language):
    path = omni / "packages" / "i18n" / "review" / f"{language}-review.csv"
    with path.open(encoding="utf-8", newline="") as file:
        return path, list(csv.reader(file))


def omni_places(omni, language):
    for row in omni_table(omni, language)[1][1:]:
        if row[4] == "machine":
            yield "Omni", f"{row[0]}: {row[1].split('.')[0]}", (row[0], row[1]), row[2], row[3]


def pairs(language, omni):
    """(English, translation) -> places that show it"""
    found = {}
    for app, screen, place, english, text in [*web_places(language), *content_places(language), *(omni_places(omni, language) if omni else [])]:
        found.setdefault((english, text), []).append((app, screen, place))
    return found


def export(arguments):
    from openpyxl import Workbook
    from openpyxl.styles import Alignment, Font, PatternFill
    from openpyxl.utils import get_column_letter

    notes = json.loads(Path(arguments.notes).read_text(encoding="utf-8")) if arguments.notes else {}
    book = Workbook()
    sheet = book.active
    sheet.title = arguments.language
    sheet.append(HEADER)
    # Questions first: those are the strings where a reviewer's answer matters most.
    ordered = sorted(pairs(arguments.language, arguments.omni).items(), key=lambda item: item[0][0] not in notes)
    for number, ((english, text), places) in enumerate(ordered, 1):
        apps = " + ".join(sorted({app for app, _, _ in places}, reverse=True))
        screens = ", ".join(dict.fromkeys(screen for _, screen, _ in places))
        sheet.append([number, apps, screens[:200], None, None, notes.get(english), None, None])
        for column, value in ((4, english), (5, text)):
            cell = sheet.cell(row=number + 1, column=column, value=value)
            cell.data_type = "s"  # text that starts with = is text, not a formula
    for column, width in enumerate((7, 12, 28, 60, 60, 34, 60, 8), 1):
        sheet.column_dimensions[get_column_letter(column)].width = width
        sheet.cell(row=1, column=column).font = Font(bold=True)
        for row in range(2, sheet.max_row + 1):
            cell = sheet.cell(row=row, column=column)
            cell.alignment = Alignment(wrap_text=True, vertical="top")
            if column >= 7:
                cell.fill = PatternFill("solid", fgColor="FFF7D6")
    sheet.freeze_panes = "A2"
    sheet.auto_filter.ref = sheet.dimensions
    book.save(arguments.out)
    print(f"{sheet.max_row - 1} rows written to {arguments.out}")


def set_resx(path, changes):
    text = read(path)
    newline = "\r\n" if "\r\n" in text else "\n"
    start = max(text.rfind("</resheader>"), 0)

    def replace(match):
        name = re.search(r'name="([^"]*)"', match["attributes"])
        key = unescape(name[1], QUOTES) if name else None
        if key not in changes:
            return match[0]
        value = f"<value>{escape(changes[key]).replace(chr(10), newline)}</value>"
        body = VALUE.sub(lambda _: value, match["body"], count=1)
        return f"<data {match['attributes']}>{COMMENT.sub(lambda _: f'<comment>{REVIEWED}</comment>', body, count=1)}</data>"

    write(path, text[:start] + DATA.sub(replace, text[start:]))


def set_json(path, change):
    """Rewrites a JSON file with its own indent and line endings."""
    text = read(path)
    tree = json.loads(text)
    change(tree)
    indent = len(re.search(r"\n( *)\S", text)[1])
    changed = json.dumps(tree, ensure_ascii=False, indent=indent) + ("\n" if text.endswith("\n") else "")
    write(path, changed.replace("\n", "\r\n") if "\r\n" in text else changed)


def set_content(language, changes):
    def seed(tree):
        for (source, english), text in changes.items():
            if source in tree:
                tree[source][english] = text

    def academy(node, source):
        if isinstance(node, dict) and "en" in node and language in node:
            node[language] = changes.get((source, node["en"]), node[language])
        elif isinstance(node, (dict, list)):
            for child in node.values() if isinstance(node, dict) else node:
                academy(child, source)

    set_json(SEED / f"seed-{language}.json", seed)
    for path in ACADEMY.rglob("*.json"):
        source = f"academy/{path.stem}"
        if any(owner == source for owner, _ in changes):
            set_json(path, lambda tree: academy(tree, source))
    path, rows = content_table(language)
    for row in rows[1:]:
        if (row[0], row[1]) in changes:
            row[2:] = [changes[row[0], row[1]], REVIEWED]
    with path.open("w", encoding="utf-8", newline="") as file:
        csv.writer(file, lineterminator="\n").writerows(rows)


def set_omni(omni, language, changes):
    root = omni / "packages" / "i18n"
    for namespace in {namespace for namespace, _ in changes}:
        path = root / "src" / "translations" / namespace / f"{language}.json"
        tree = json.loads(read(path))
        for (owner, key), text in changes.items():
            if owner == namespace:
                *groups, leaf = [key] if key in tree else key.split(".")  # some keys are written flat, dots and all
                node = tree
                for group in groups:
                    node = node[group]
                node[leaf] = text
        write(path, json.dumps(tree, ensure_ascii=False, indent=2) + "\n")
    path, rows = omni_table(omni, language)
    for row in rows[1:]:
        if (row[0], row[1]) in changes:
            row[3:] = [changes[row[0], row[1]], REVIEWED]
    with path.open("w", encoding="utf-8", newline="") as file:
        csv.writer(file, lineterminator="\n").writerows(rows)


def import_(arguments):
    from openpyxl import load_workbook

    current = pairs(arguments.language, arguments.omni)
    resx, content, app, problems, corrected, checked = {}, {}, {}, [], 0, 0
    book = load_workbook(arguments.file)
    rows = book.active.iter_rows(min_row=1, values_only=True)
    columns = {name: index for index, name in enumerate(next(rows))}
    for row in rows:
        number, english, text, correction, ok = (row[columns[name]] for name in ("Nr", "English", "Translation", "Correction", "OK"))
        correction = lines(str(correction)) if correction is not None and str(correction).strip() else None
        if correction is None and not ok:
            continue
        english, text = lines(str(english)), lines(str(text))
        places = current.get((english, text))
        if not places:
            problems.append(f"row {number}: the text changed since the export, or it is already reviewed")
            continue
        if correction and sorted(PLACEHOLDER.findall(correction)) != sorted(PLACEHOLDER.findall(english)):
            problems.append(f"row {number}: the correction needs the same placeholders as the English: {' '.join(PLACEHOLDER.findall(english)) or 'none'}")
            continue
        checked += 1
        corrected += correction is not None
        for kind, _, place in places:
            if kind == "Web" and isinstance(place[0], str):
                content[place] = correction or text
            elif kind == "Web":
                resx.setdefault(place[0], {})[place[1]] = correction or text
            else:
                app[place] = correction or text
    for path, changes in resx.items():
        set_resx(path, changes)
    if content:
        set_content(arguments.language, content)
    if app:
        set_omni(arguments.omni, arguments.language, app)
    print(f"{checked} rows reviewed, {corrected} of them corrected.")
    if problems:
        print(f"{len(problems)} rows skipped:\n- " + "\n- ".join(problems), file=sys.stderr)
    return 1 if problems else 0


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    for name in ("export", "import"):
        command = commands.add_parser(name)
        command.add_argument("--language", required=True)
        command.add_argument("--omni", type=Path, help="the Omni checkout; leave out for the web app alone")
        if name == "export":
            command.add_argument("--out", required=True)
            command.add_argument("--notes", help="JSON of English text to a question for the reviewer")
        else:
            command.add_argument("--file", required=True)
    arguments = parser.parse_args(argv)
    return (export if arguments.command == "export" else import_)(arguments) or 0


if __name__ == "__main__":
    sys.exit(main())
