"""Copy the regular blobs from HEAD without applying checkout or archive filters."""

import os
import subprocess
import sys
from pathlib import Path


def materialize(destination):
    listing = subprocess.check_output(["git", "ls-tree", "-rz", "HEAD"])
    for entry in listing.split(b"\0")[:-1]:
        metadata, filename = entry.split(b"\t", 1)
        mode, kind, identifier = metadata.split()
        if kind != b"blob" or mode not in {b"100644", b"100755"}:
            raise ValueError("Unsupported tracked file type in scan snapshot")
        path = destination / os.fsdecode(filename)
        path.parent.mkdir(parents=True, exist_ok=True)
        with path.open("xb") as output:
            subprocess.run(["git", "cat-file", "blob", identifier], stdout=output, check=True)


if __name__ == "__main__":
    materialize(Path(sys.argv[1]))
