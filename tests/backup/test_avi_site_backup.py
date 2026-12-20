#!/usr/bin/env python3
"""Tests for deploy/backup/avi_site_backup.py.

Run:  python3 tests/backup/test_avi_site_backup.py

Every test builds a throwaway data directory with made-up rows, so nothing
here reads or writes real site data. Needs gpg on the PATH.
"""
from __future__ import annotations

import json
import os
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
SCRIPT = REPO / "deploy" / "backup" / "avi_site_backup.py"
LABEL = "selftest"


def run_script(
    *arguments: str,
    search_path: str | None = None,
) -> subprocess.CompletedProcess:
    """Run the backup script. `search_path` replaces PATH when given."""
    command = [sys.executable, str(SCRIPT), *arguments]
    # Drop any Drive settings from the caller's environment, so a test run
    # can never upload a test archive to a real Drive folder.
    environment = {
        name: value
        for name, value in os.environ.items()
        if not name.startswith("AVI_BACKUP_DRIVE_")
    }
    if search_path is not None:
        environment["PATH"] = search_path
    return subprocess.run(
        command, capture_output=True, text=True, env=environment
    )


def make_data_directory(data_dir: Path, hours_rows: int = 3) -> None:
    """A small stand-in for the site's data directory."""
    (data_dir / "keys").mkdir(parents=True)
    (data_dir / "keys" / "key-1.xml").write_text("<key/>", encoding="utf-8")
    accounts = {"accounts": [{"email": "lead@example.test"}]}
    (data_dir / "accounts.json").write_text(
        json.dumps(accounts), encoding="utf-8"
    )

    connection = sqlite3.connect(data_dir / "site.db")
    # WAL mode with no checkpoint leaves the rows in site.db-wal, which is
    # exactly the case a plain file copy would get wrong.
    connection.execute("PRAGMA journal_mode = WAL")
    connection.execute("PRAGMA wal_autocheckpoint = 0")
    connection.execute("CREATE TABLE hours (id INTEGER PRIMARY KEY, who TEXT)")
    for number in range(hours_rows):
        connection.execute(
            "INSERT INTO hours (who) VALUES (?)", (f"member-{number}",)
        )
    connection.commit()
    # Keep the connection open so the -wal file is not folded back in.
    make_data_directory.open_connections.append(connection)


make_data_directory.open_connections = []


class BackupTests(unittest.TestCase):
    def setUp(self) -> None:
        self.scratch = tempfile.TemporaryDirectory()
        root = Path(self.scratch.name)
        self.data_dir = root / "data"
        self.out_dir = root / "archives"
        self.passfile = root / "passphrase"
        self.passfile.write_text("selftest-passphrase\n", encoding="utf-8")
        self.passfile.chmod(0o600)
        make_data_directory(self.data_dir)

    def tearDown(self) -> None:
        for connection in make_data_directory.open_connections:
            connection.close()
        make_data_directory.open_connections.clear()
        self.scratch.cleanup()

    # -- helpers -----------------------------------------------------------

    def backup(
        self,
        keep: int = 30,
        search_path: str | None = None,
    ) -> subprocess.CompletedProcess:
        return run_script(
            "backup",
            "--data-dir", str(self.data_dir),
            "--out-dir", str(self.out_dir),
            "--passfile", str(self.passfile),
            "--label", LABEL,
            "--keep", str(keep),
            search_path=search_path,
        )

    def restore(self, target: Path) -> subprocess.CompletedProcess:
        return run_script(
            "restore",
            "--archive", str(self.archives()[0]),
            "--target", str(target),
            "--passfile", str(self.passfile),
        )

    def folder_with_a_gpg_that_always_fails(self) -> Path:
        folder = Path(self.scratch.name) / "broken-tools"
        folder.mkdir()
        fake_gpg = folder / "gpg"
        fake_gpg.write_text("#!/bin/sh\nexit 2\n", encoding="utf-8")
        fake_gpg.chmod(0o700)
        return folder

    def verify(self) -> subprocess.CompletedProcess:
        return run_script(
            "verify",
            "--out-dir", str(self.out_dir),
            "--passfile", str(self.passfile),
            "--label", LABEL,
            "--data-dir", str(self.data_dir),
        )

    def archives(self) -> list[Path]:
        return sorted(self.out_dir.glob(f"avi-site-{LABEL}-*.tar.gz.gpg"))

    # -- tests -------------------------------------------------------------

    def test_backup_then_verify_passes(self) -> None:
        result = self.backup()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(len(self.archives()), 1)

        result = self.verify()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("restore verification PASSED", result.stdout)

    def test_archive_is_encrypted_and_private(self) -> None:
        self.backup()
        archive = self.archives()[0]
        content = archive.read_bytes()
        self.assertNotIn(b"member-0", content)
        self.assertNotIn(b"lead@example.test", content)
        self.assertEqual(archive.stat().st_mode & 0o777, 0o600)
        self.assertEqual(self.out_dir.stat().st_mode & 0o777, 0o700)

    def test_restore_brings_back_rows_still_in_the_wal_file(self) -> None:
        self.backup()
        target = Path(self.scratch.name) / "restored"
        result = run_script(
            "restore",
            "--archive", str(self.archives()[0]),
            "--target", str(target),
            "--passfile", str(self.passfile),
        )
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

        connection = sqlite3.connect(target / "site.db")
        count = connection.execute("SELECT COUNT(*) FROM hours").fetchone()[0]
        connection.close()
        self.assertEqual(count, 3)
        self.assertTrue((target / "accounts.json").is_file())
        self.assertTrue((target / "keys" / "key-1.xml").is_file())
        self.assertFalse((target / "site.db-wal").exists())

    def test_restore_refuses_a_folder_that_is_not_empty(self) -> None:
        self.backup()
        result = run_script(
            "restore",
            "--archive", str(self.archives()[0]),
            "--target", str(self.data_dir),
            "--passfile", str(self.passfile),
        )
        self.assertEqual(result.returncode, 1)
        self.assertIn("not empty", result.stdout)

    def test_verify_fails_when_the_archive_is_damaged(self) -> None:
        self.backup()
        archive = self.archives()[0]
        with archive.open("ab") as handle:
            handle.write(b"x")
        result = self.verify()
        self.assertEqual(result.returncode, 1)
        self.assertIn("checksum mismatch", result.stdout)

    def test_verify_fails_with_the_wrong_passphrase(self) -> None:
        self.backup()
        self.passfile.write_text("not-the-passphrase\n", encoding="utf-8")
        result = self.verify()
        self.assertEqual(result.returncode, 1)

    def test_verify_fails_when_the_archive_lacks_a_live_table(self) -> None:
        self.backup()
        connection = sqlite3.connect(self.data_dir / "site.db")
        connection.execute("CREATE TABLE added_later (id INTEGER)")
        connection.commit()
        connection.close()
        result = self.verify()
        self.assertEqual(result.returncode, 1)
        self.assertIn("missing tables", result.stdout)

    def test_only_the_newest_archives_are_kept(self) -> None:
        # Archive names differ by the second, so write three stand-ins with
        # older timestamps and let one real run prune them.
        self.out_dir.mkdir()
        for stamp in ("20200101T000000Z", "20200102T000000Z", "20200103T000000Z"):
            old = self.out_dir / f"avi-site-{LABEL}-{stamp}.tar.gz.gpg"
            old.write_bytes(b"old")
            old.with_name(old.name + ".sha256").write_text("0  old\n")
        result = self.backup(keep=2)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

        names = [archive.name for archive in self.archives()]
        self.assertEqual(len(names), 2)
        self.assertIn("20200103T000000Z", names[0])
        leftovers = list(self.out_dir.glob("*20200101T000000Z*"))
        self.assertEqual(leftovers, [])

    def test_failed_encryption_leaves_nothing_unencrypted_behind(self) -> None:
        broken_tools = self.folder_with_a_gpg_that_always_fails()
        search_path = f"{broken_tools}{os.pathsep}{os.environ['PATH']}"
        result = self.backup(search_path=search_path)
        self.assertEqual(result.returncode, 1)
        self.assertIn("gpg exited with 2", result.stdout)
        # No archive, no unencrypted tarball, no leftover working folder.
        self.assertEqual(list(self.out_dir.iterdir()), [])

    def test_keep_must_be_at_least_one(self) -> None:
        for keep in (0, -1):
            result = self.backup(keep=keep)
            self.assertEqual(result.returncode, 2, f"--keep {keep}")
            self.assertIn("must be at least 1", result.stderr)
        self.assertFalse(self.out_dir.exists())

    def test_failed_restore_leaves_no_folder_behind(self) -> None:
        self.backup()
        self.passfile.write_text("not-the-passphrase\n", encoding="utf-8")
        scratch = Path(self.scratch.name)
        before = sorted(path.name for path in scratch.iterdir())

        # Neither "restore-root" nor "data" exists yet.
        result = self.restore(scratch / "restore-root" / "data")
        self.assertEqual(result.returncode, 1)
        after = sorted(path.name for path in scratch.iterdir())
        self.assertEqual(after, before)

    def test_restore_creates_missing_parent_folders(self) -> None:
        self.backup()
        target = Path(self.scratch.name) / "new" / "deeper" / "data"
        result = self.restore(target)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertTrue((target / "site.db").is_file())

    def test_an_archive_always_arrives_with_its_checksum(self) -> None:
        self.backup()
        archive = self.archives()[0]
        checksum_file = archive.with_name(archive.name + ".sha256")
        recorded = checksum_file.read_text(encoding="utf-8").split()
        self.assertEqual(recorded[1], archive.name)
        self.assertEqual(len(recorded[0]), 64)
        names = sorted(path.name for path in self.out_dir.iterdir())
        self.assertEqual(names, [archive.name, checksum_file.name])

    def test_restore_fills_a_folder_that_exists_but_is_empty(self) -> None:
        self.backup()
        target = Path(self.scratch.name) / "restored"
        target.mkdir()
        result = self.restore(target)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertTrue((target / "site.db").is_file())
        self.assertEqual(target.stat().st_mode & 0o777, 0o700)

    def test_an_empty_checksum_file_is_a_clear_failure(self) -> None:
        self.backup()
        archive = self.archives()[0]
        archive.with_name(archive.name + ".sha256").write_text("")
        result = self.verify()
        self.assertEqual(result.returncode, 1)
        self.assertIn("checksum file", result.stdout)
        self.assertNotIn("Traceback", result.stderr)

    def test_backup_fails_without_a_database(self) -> None:
        empty = Path(self.scratch.name) / "empty"
        empty.mkdir()
        result = run_script(
            "backup",
            "--data-dir", str(empty),
            "--out-dir", str(self.out_dir),
            "--passfile", str(self.passfile),
            "--label", LABEL,
        )
        self.assertEqual(result.returncode, 1)


if __name__ == "__main__":
    unittest.main(verbosity=2)
