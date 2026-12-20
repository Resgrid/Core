"""Tests for pr-summary.py. Run from the repository root:  python3 -m unittest discover -s scripts/release-notes/tests"""
import http.client
import importlib.util
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

SCRIPT = Path(__file__).resolve().parent.parent / "pr-summary.py"
spec = importlib.util.spec_from_file_location("pr_summary", SCRIPT)
pr_summary = importlib.util.module_from_spec(spec)
spec.loader.exec_module(pr_summary)


class ExtractSummaryTests(unittest.TestCase):
    def test_template_guidance_comments_are_dropped(self):
        body = ("## Summary\n<!-- What changes and why.\nLink the issue. -->\nFixes the CAD email parser.\n\n"
                "## Areas\n<!-- Tick every part. -->\n- [x] Web\n")
        self.assertEqual(pr_summary.extract_summary(body), "Fixes the CAD email parser.")

    def test_a_comment_in_a_code_span_is_text_and_does_not_end_the_summary(self):
        body = ("## Summary\nMJML wraps its layout in `<!--[if mso | IE]>` conditional comments.\n\n"
                "The Resgrid format now reads the text part.\n\n## Testing\nUnit tests.")
        self.assertEqual(pr_summary.extract_summary(body),
                         "MJML wraps its layout in `<!--[if mso | IE]>` conditional comments.\n\n"
                         "The Resgrid format now reads the text part.")

    def test_a_comment_in_a_fenced_block_is_kept(self):
        body = "## Summary\nExample:\n```html\n<!-- keep me -->\n<p>Call</p>\n```\nDone."
        self.assertEqual(pr_summary.extract_summary(body), "Example:\n```html\n<!-- keep me -->\n<p>Call</p>\n```\nDone.")

    def test_a_fence_line_with_an_info_string_does_not_close_a_block(self):
        body = "## Summary\nExample:\n```\n```html\n<!-- keep me -->\n```\nDone.\n## Testing\nNone."
        self.assertEqual(pr_summary.extract_summary(body), "Example:\n```\n```html\n<!-- keep me -->\n```\nDone.")

    def test_an_unclosed_comment_is_text_not_the_end_of_the_notes(self):
        body = "## Summary\nOutlook reads <!--[if mso]> blocks.\nSecond line.\n## Testing\nNone."
        self.assertEqual(pr_summary.extract_summary(body), "Outlook reads <!--[if mso]> blocks.\nSecond line.")

    def test_a_heading_inside_a_comment_is_not_the_summary(self):
        body = "<!--\n## Summary\nTemplate text.\n-->\n## Summary\nReal text."
        self.assertEqual(pr_summary.extract_summary(body), "Real text.")

    def test_backticks_in_one_paragraph_do_not_hide_a_comment_in_the_next(self):
        body = "## Summary\nPress the ` key.\n\n<!-- guidance -->\nDone `here`."
        self.assertEqual(pr_summary.extract_summary(body), "Press the ` key.\n\nDone `here`.")


class FindPullRequestTests(unittest.TestCase):
    def test_a_non_https_api_url_is_refused(self):
        with mock.patch.object(pr_summary.urllib.request, "urlopen") as urlopen:
            with self.assertRaises(ValueError):
                pr_summary.find_pull_request("file:///etc", "Resgrid/Core", "abc", None)
            urlopen.assert_not_called()

    def test_a_body_cut_off_mid_read_is_retried(self):
        with mock.patch.object(pr_summary.urllib.request, "urlopen", side_effect=http.client.IncompleteRead(b"[")) as urlopen, \
                mock.patch.object(pr_summary.time, "sleep"):
            with self.assertRaises(http.client.HTTPException):
                pr_summary.find_pull_request("https://api.github.com", "Resgrid/Core", "abc", None)
        self.assertEqual(urlopen.call_count, 4)

    def test_a_connection_reset_falls_back_to_the_commit_subject(self):
        with tempfile.TemporaryDirectory() as folder:
            output = Path(folder) / "summary.md"
            argv = ["pr-summary.py", "--output", str(output), "--repo", "Resgrid/Core", "--commit", "abc123"]
            with mock.patch.object(sys, "argv", argv), \
                    mock.patch.object(pr_summary, "find_pull_request", side_effect=ConnectionResetError()), \
                    mock.patch.object(pr_summary, "commit_subject", return_value="Fix the parser"), \
                    mock.patch.object(pr_summary, "warn"):
                pr_summary.main()
            self.assertEqual(output.read_text(encoding="utf-8"), "Fix the parser\n")


if __name__ == "__main__":
    unittest.main()
