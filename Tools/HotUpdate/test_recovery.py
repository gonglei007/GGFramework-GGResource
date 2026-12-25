"""Crash the writer at a transaction boundary and recover in a fresh process."""
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
import uuid

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]


class ProcessRecoveryTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        scratch = tempfile.TemporaryDirectory()
        cls.addClassCleanup(scratch.cleanup)
        cls.build = Path(scratch.name)
        sdk = int(subprocess.check_output(["dotnet", "--version"], text=True).split(".")[0])
        if sdk < 8:
            raise RuntimeError("Requires .NET SDK 8 or newer")
        runtime = REPO / "HotUpdate/Runtime"
        manifest = REPO / "GGResource/Packages/com.gonglei.ggframework.ggresource.versioning/Runtime"
        for source in [HERE / "RecoveryProbe.cs", runtime / "ReleaseSet.cs",
                       runtime / "ReleaseProtocol.cs", manifest / "BundleVersionManifest.cs"]:
            shutil.copyfile(source, cls.build / source.name)
        (cls.build / "Recovery.csproj").write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net{sdk}.0</TargetFramework>
          <ImplicitUsings>enable</ImplicitUsings><NuGetAudit>false</NuGetAudit></PropertyGroup>
        </Project>""", encoding="utf-8")
        subprocess.run(["dotnet", "build", "-v:q", "--nologo", "-p:UseSharedCompilation=false", "-o", "out"],
                       cwd=cls.build, check=True, timeout=100)
        cls.exe = cls.build / "out/Recovery.dll"

    def setUp(self):
        self.root = self.build / uuid.uuid4().hex
        self.root.mkdir()

    def invoke(self, phase):
        candidate = uuid.uuid4().hex
        result = subprocess.run(["dotnet", self.exe, self.root, phase, candidate], timeout=20)
        self.assertEqual(result.returncode, 0 if phase == "recover" else 77)
        return self.root / candidate

    def test_uncommitted_installs_are_collected_on_reopen(self):
        unknown = self.root / uuid.uuid4().hex
        unknown.mkdir()
        (unknown / ".gg-pending").write_text(unknown.name)
        for phase in ("copy", "prepared"):
            orphan = self.invoke(phase)
            self.assertTrue((orphan / "table/data").exists())
            self.invoke("recover")
            self.assertFalse(orphan.exists())
            self.assertTrue(unknown.exists())

    def test_rename_protects_new_primary_and_stale_mirror(self):
        first = self.invoke("mirrored")
        second = self.invoke("mirrored")
        third = self.invoke("committed")
        self.invoke("recover")
        for folder in (first, second, third):
            self.assertTrue((folder / "table/data").exists())
        for suffix, expected in [("", third), (".bak", second)]:
            selection = json.loads((self.root / ("release-selection.json" + suffix)).read_bytes())
            self.assertEqual(selection["active"]["id"], expected.name)
