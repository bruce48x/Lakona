"""Exercise the same snapshot export as the runner, without building a harness."""
import hashlib
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import run


class SnapshotTests(unittest.TestCase):
    def test_both_revisions_export_their_own_shared_build_inputs(self):
        with tempfile.TemporaryDirectory() as root:
            output = Path(root)
            launch = subprocess.run

            def without_build(command, *args, **kwargs):
                if command[:2] == ["dotnet", "build"]:
                    return subprocess.CompletedProcess(command, 0)
                return launch(command, *args, **kwargs)

            with patch.object(subprocess, "run", without_build):
                run.prepare(output, "HEAD")
            hashes = json.loads((output / "current-sha256.json").read_text())
            for name in ("src/RpcDiagnosticLogger.cs", "src/RpcPayloadLogging.cs", "Directory.Build.props"):
                baseline = run.git("show", "HEAD:" + name)
                self.assertEqual(baseline.splitlines(), (output / "baseline" / name).read_bytes().splitlines())
                contents = (run.ROOT / name).read_bytes()
                self.assertEqual(contents, (output / "current" / name).read_bytes())
                self.assertEqual(hashlib.sha256(contents).hexdigest(), hashes[name])


if __name__ == "__main__":
    unittest.main()
