"""Tests for the SBOM side of submit-build.py."""
import argparse
import gzip
import importlib.util
import pathlib
import unittest
import urllib.parse

SCRIPT = pathlib.Path(__file__).resolve().parents[1] / "submit-build.py"
spec = importlib.util.spec_from_file_location("submit_build", SCRIPT)
submit_build = importlib.util.module_from_spec(spec)
spec.loader.exec_module(submit_build)


class ParseSbomTests(unittest.TestCase):
    def test_artifact_and_path(self):
        self.assertEqual(submit_build.parse_sbom("relay=out/relay.cdx.json"), ("relay", "out/relay.cdx.json"))

    def test_bare_path_is_the_whole_build(self):
        self.assertEqual(submit_build.parse_sbom("sbom.cdx.json"), ("", "sbom.cdx.json"))
        self.assertEqual(submit_build.parse_sbom("=sbom.cdx.json"), ("", "sbom.cdx.json"))

    def test_missing_path_is_refused(self):
        with self.assertRaises(argparse.ArgumentTypeError):
            submit_build.parse_sbom("relay=")


class SbomRequestTests(unittest.TestCase):
    endpoint = "https://api.example.test/api/v4/ReleaseNotes/Builds"
    token = "t" * 40

    def test_artifact_sbom_is_posted_gzip_to_the_receipt(self):
        raw = b'{"bomFormat":"CycloneDX","specVersion":"1.6"}'
        request = submit_build.sbom_request(self.endpoint + "/", self.token, "1b4e28ba-2fa1-11d2-883f-0016d3cca427",
                                            "ResgridRelay-Console-2.1.40-linux-x64.tar.gz", raw)
        url = urllib.parse.urlsplit(request.full_url)
        self.assertEqual(url.path, "/api/v4/ReleaseNotes/Builds/1b4e28ba-2fa1-11d2-883f-0016d3cca427/Sboms")
        self.assertEqual(urllib.parse.parse_qs(url.query), {"subject": ["ResgridRelay-Console-2.1.40-linux-x64.tar.gz"]})
        self.assertEqual(request.get_method(), "POST")
        self.assertEqual(request.get_header("Content-encoding"), "gzip")
        self.assertEqual(request.get_header("X-resgrid-release-producer"), self.token)
        self.assertEqual(gzip.decompress(request.data), raw)

    def test_whole_build_sbom_has_no_subject(self):
        request = submit_build.sbom_request(self.endpoint, self.token, "abc", "", b"{}")
        self.assertEqual(urllib.parse.urlsplit(request.full_url).query, "")

    def test_same_document_compresses_identically(self):
        first = submit_build.sbom_request(self.endpoint, self.token, "abc", "", b"{}")
        second = submit_build.sbom_request(self.endpoint, self.token, "abc", "", b"{}")
        self.assertEqual(first.data, second.data)


if __name__ == "__main__":
    unittest.main()
