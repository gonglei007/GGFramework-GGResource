import tempfile
import unittest
from pathlib import Path

from nunit_summary import summarize


class NUnitSummaryTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.xml = self.root / "edit-mode.xml"

    def test_public_identity_only(self):
        self.xml.write_text("""<test-run><test-suite>
          <test-case fullname="Game.Fixture.Init(secret)" result="Failed"><message>secret</message></test-case>
          <test-case fullname="Game.Fixture.Skip" result="Passed"/>
          <test-case fullname="Game.Fixture.Init(1)" result="Error"/>
          <test-case fullname="bad/secret" result="Failure"/></test-suite></test-run>""")
        row, = summarize(self.root)["stages"]
        self.assertEqual(row, dict(stage="edit-mode", result="parsed", failed=3, cases=["Game.Fixture.Init"]))

    def test_missing_and_incomplete(self):
        self.assertEqual(summarize(self.root)["stages"], [])
        self.xml.write_text("<test-run")
        self.assertEqual(summarize(self.root)["stages"][0]["result"], "unreadable")

    def test_summary_bound(self):
        self.xml.write_text("<test-run>" + "".join(
            f'<test-case name="Case{i}" result="Failed"/>' for i in range(52)) + "</test-run>")
        row, = summarize(self.root)["stages"]
        self.assertEqual((len(row["cases"]), row["failed"]), (20, 52))
