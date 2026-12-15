import subprocess
import tempfile
import unittest
from pathlib import Path

import snapshot


class ScanSnapshotTests(unittest.TestCase):
    def test_materializes_committed_bytes_independent_of_archive_attributes(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            repository = root / "source"
            repository.mkdir()
            subprocess.run(["git", "init", "-q", repository], check=True)
            (repository / ".gitattributes").write_text("fixture.txt export-ignore\n")
            (repository / "fixture.txt").write_bytes(b"committed bytes\r\n")
            subprocess.run(["git", "-C", repository, "add", "."], check=True)
            subprocess.run(
                ["git", "-C", repository, "-c", "user.name=Fixture",
                 "-c", "user.email=fixture@example.invalid", "commit", "-qm", "test: add fixture"],
                check=True,
            )
            (repository / "fixture.txt").write_text("uncommitted bytes\n")
            script = Path(snapshot.__file__).resolve()
            destination = root / "snapshot"
            destination.mkdir()
            subprocess.run(["python3", script, destination], cwd=repository, check=True)
            self.assertEqual((destination / "fixture.txt").read_bytes(), b"committed bytes\r\n")
