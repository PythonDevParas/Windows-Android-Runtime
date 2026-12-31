"""Unit tests for WAR.Installer IPC validation and progress window logic."""

import os
import sys
import unittest

sys.path.insert(0, os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "..", "src", "WAR.Installer")))

from ipc_client import validate_pipe_name, validate_status_message  # noqa: E402


class TestIpcValidation(unittest.TestCase):
    def test_valid_pipe_name(self) -> None:
        self.assertEqual(validate_pipe_name("WAR.IPC.123"), r"\\.\pipe\WAR.IPC.123")

    def test_rejects_non_war_pipe(self) -> None:
        with self.assertRaises(ValueError):
            validate_pipe_name("OTHER.Pipe")

    def test_rejects_path_traversal(self) -> None:
        with self.assertRaises(ValueError):
            validate_pipe_name(r"WAR\..\evil")

    def test_accepts_null_progress(self) -> None:
        msg = validate_status_message(
            {
                "operation": "install",
                "file": "game.apk",
                "status": "installing",
                "progress": None,
                "message": "Installing...",
            }
        )
        self.assertIsNotNone(msg)
        assert msg is not None
        self.assertIsNone(msg["progress"])

    def test_clamps_numeric_progress(self) -> None:
        msg = validate_status_message(
            {"operation": "install", "status": "installing", "progress": 142, "message": "x"}
        )
        self.assertIsNotNone(msg)
        assert msg is not None
        self.assertEqual(msg["progress"], 100)

    def test_rejects_boolean_progress(self) -> None:
        self.assertIsNone(
            validate_status_message({"operation": "install", "status": "installing", "progress": True})
        )

    def test_rejects_non_dict(self) -> None:
        self.assertIsNone(validate_status_message(["not", "a", "dict"]))


if __name__ == "__main__":
    unittest.main()
