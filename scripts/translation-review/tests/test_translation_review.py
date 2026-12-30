import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from openpyxl import load_workbook

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import translation_review

HEADER = '<?xml version="1.0"?>\n<root>\n  <!-- <data name="Example"><value>x</value></data> -->\n  <resheader name="writer"><value>w</value></resheader>\n'


def resx(entries):
    data = "".join(f'  <data name="{k}" xml:space="preserve">\n    <value>{v}</value>\n    <comment>machine-translated</comment>\n  </data>\n' for k, v in entries.items())
    return (HEADER + data + "</root>\n").replace("\n", "\r\n").encode()


class TranslationReviewTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.web, self.omni, self.book = self.root / "web", self.root / "omni", self.root / "review.xlsx"
        self.web.mkdir()
        (self.web / "Call.en.resx").write_bytes(resx({"Close": "Close call", "Alarm": "Alarm {0}", "List": "Units &amp; people"}))
        (self.web / "Call.nl.resx").write_bytes(resx({"Close": "Sluiten", "Alarm": "Alarm {0}", "List": "Eenheden &amp; mensen"}))
        translations, review = self.omni / "packages/i18n/src/translations/common", self.omni / "packages/i18n/review"
        translations.mkdir(parents=True)
        review.mkdir(parents=True)
        (translations / "nl.json").write_text(json.dumps({"calls": {"close": "Sluiten"}, "desk.languages.edit": "Talen"}), encoding="utf-8")
        (review / "nl-review.csv").write_text("namespace,key,english,dutch,status\ncommon,calls.close,Close call,Sluiten,machine\ncommon,desk.languages.edit,Languages,Talen,machine\n", encoding="utf-8")
        self.seed, self.academy = self.root / "seed", self.root / "academy"
        (self.seed / "review").mkdir(parents=True)
        self.academy.mkdir()
        (self.seed / "seed-nl.json").write_bytes('{\r\n "checklists": {\r\n  "Daily check": "Dagelijkse controle",\r\n  "Close call": "Bijna-ongeval"\r\n }\r\n}\r\n'.encode())
        (self.academy / "01-calls.json").write_text(json.dumps({"title": {"en": "Daily check", "nl": "Controle"}}, indent=2), encoding="utf-8")
        (self.seed / "review/nl-review.csv").write_text("source,english,translation,status\nchecklists,Daily check,Dagelijkse controle,machine\nchecklists,Close call,Bijna-ongeval,machine\nacademy/01-calls,Daily check,Controle,machine\n", encoding="utf-8")
        for name, folder in (("LOCALIZATION", self.web), ("SEED", self.seed), ("ACADEMY", self.academy)):
            patch = mock.patch.object(translation_review, name, folder)
            patch.start()
            self.addCleanup(patch.stop)

    def run_tool(self, command, *arguments):
        return translation_review.main([command, "--language", "nl", "--omni", str(self.omni), *arguments])

    def fill(self, answers):
        self.run_tool("export", "--out", str(self.book))
        book = load_workbook(self.book)
        sheet = book.active
        for row in range(2, sheet.max_row + 1):
            correction, ok = answers.get(sheet.cell(row, 4).value, (None, None))
            sheet.cell(row, 7).value, sheet.cell(row, 8).value = correction, ok
        book.save(self.book)
        return self.run_tool("import", "--file", str(self.book))

    def omni_strings(self):
        return json.loads((self.omni / "packages/i18n/src/translations/common/nl.json").read_text(encoding="utf-8"))

    def test_a_correction_reaches_every_place_that_uses_the_text(self):
        self.assertEqual(self.fill({"Close call": ("Interventie & oproep", None)}), 0)

        strings = translation_review.resx_strings(self.web / "Call.nl.resx")
        self.assertEqual(strings["Close"], ("Interventie & oproep", "reviewed"))
        self.assertEqual(strings["List"], ("Eenheden & mensen", "machine-translated"))
        self.assertEqual(self.omni_strings()["calls"]["close"], "Interventie & oproep")
        table = (self.omni / "packages/i18n/review/nl-review.csv").read_text(encoding="utf-8")
        self.assertIn("common,calls.close,Close call,Interventie & oproep,reviewed", table)
        self.assertIn("common,desk.languages.edit,Languages,Talen,machine", table)

    def test_ok_marks_the_text_reviewed_without_changing_anything_else(self):
        before = (self.web / "Call.nl.resx").read_bytes()

        self.assertEqual(self.fill({"Units & people": (None, "x")}), 0)

        first, last = before.rsplit(b"machine-translated", 1)
        self.assertEqual((self.web / "Call.nl.resx").read_bytes(), first + b"reviewed" + last)

    def test_starter_content_is_corrected_and_keeps_its_layout(self):
        before = (self.seed / "seed-nl.json").read_bytes()

        self.assertEqual(self.fill({"Daily check": ("Dagcontrole", None)}), 0)

        self.assertEqual((self.seed / "seed-nl.json").read_bytes(), before.replace("Dagelijkse controle".encode(), b"Dagcontrole"))
        self.assertEqual(json.loads((self.academy / "01-calls.json").read_text(encoding="utf-8"))["title"]["nl"], "Dagcontrole")
        table = (self.seed / "review/nl-review.csv").read_text(encoding="utf-8")
        self.assertIn("checklists,Daily check,Dagcontrole,reviewed", table)
        self.assertIn("academy/01-calls,Daily check,Dagcontrole,reviewed", table)
        self.assertIn("checklists,Close call,Bijna-ongeval,machine", table)

    def test_a_flat_dotted_key_is_changed_in_place(self):
        self.fill({"Languages": ("Taalkeuze", None)})

        self.assertEqual(self.omni_strings(), {"calls": {"close": "Sluiten"}, "desk.languages.edit": "Taalkeuze"})

    def test_a_correction_that_loses_a_placeholder_is_skipped(self):
        self.assertEqual(self.fill({"Alarm {0}": ("Alarm", None)}), 1)

        self.assertEqual(translation_review.resx_strings(self.web / "Call.nl.resx")["Alarm"], ("Alarm {0}", "machine-translated"))

    def test_text_that_changed_since_the_export_is_skipped(self):
        self.run_tool("export", "--out", str(self.book))
        (self.web / "Call.nl.resx").write_bytes(resx({"Close": "Afsluiten", "Alarm": "Alarm {0}", "List": "Eenheden &amp; mensen"}))
        book = load_workbook(self.book)
        for row in range(2, book.active.max_row + 1):
            if book.active.cell(row, 4).value == "Units & people":
                book.active.cell(row, 4).value = "Units and people"
                book.active.cell(row, 8).value = "x"
        book.save(self.book)

        self.assertEqual(self.run_tool("import", "--file", str(self.book)), 1)
        self.assertEqual(translation_review.resx_strings(self.web / "Call.nl.resx")["List"][1], "machine-translated")


if __name__ == "__main__":
    unittest.main()
