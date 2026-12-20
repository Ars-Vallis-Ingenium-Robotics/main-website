#!/usr/bin/env python3
"""Back up, verify and restore the AVI Robotics site's data directory.

The data directory holds everything the site cannot rebuild from Git:
site.db (hours, purchasing, projects, forms, Discord bot state), the JSON
stores (accounts, countdowns, orders, ...) and keys/ (sign-in cookie keys).

Commands
  backup   Copy the data directory into one encrypted archive, keep the newest
           N archives locally, and optionally copy the archive to Google Drive.
  verify   Decrypt the newest archive into a temporary folder and prove it is
           usable: checksum matches, the database passes its integrity check,
           every JSON file parses, and no live table or file is missing.
  restore  Unpack one archive into an empty folder. It never touches the live
           data directory; see docs/backups.md for the swap-in steps.

Nothing secret is printed. gpg reads the passphrase from a mode-600 file.
Row contents are never printed, only counts.
"""
from __future__ import annotations

import argparse
import datetime as dt
import hashlib
import json
import os
import shutil
import sqlite3
import subprocess
import sys
import tarfile
import tempfile
from pathlib import Path

DATABASE_NAME = "site.db"

# SQLite keeps these next to a live database. They are only meaningful to the
# running process, so the snapshot replaces them and they are never copied.
SQLITE_SIDECAR_SUFFIXES = ("-wal", "-shm", "-journal")

ARCHIVE_PREFIX = "avi-site"
GOG = Path.home() / ".local" / "bin" / "gog-session"

# A JSON store can be rewritten by the site while we copy it. Retry a few
# times before giving up on a copy that does not parse.
COPY_ATTEMPTS = 3


class BackupError(Exception):
    """A backup, verify or restore step failed. The message says which."""


def log(message: str) -> None:
    print(f"[avi-site-backup] {message}", flush=True)


# --------------------------------------------------------------------------
# Small helpers
# --------------------------------------------------------------------------

def sha256_of(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        while True:
            chunk = handle.read(1024 * 1024)
            if not chunk:
                break
            digest.update(chunk)
    return digest.hexdigest()


def checksum_file_for(archive: Path) -> Path:
    return archive.with_name(archive.name + ".sha256")


def list_archives(out_dir: Path, label: str) -> list[Path]:
    """Archives for one label, oldest first.

    Names carry a UTC timestamp, so sorting by name sorts by age.
    """
    pattern = f"{ARCHIVE_PREFIX}-{label}-*.tar.gz*"
    archives = [
        path
        for path in out_dir.glob(pattern)
        if not path.name.endswith(".sha256")
    ]
    return sorted(archives)


def is_sqlite_file(relative_path: Path) -> bool:
    """True for the live database and its sidecar files."""
    name = relative_path.name
    if name == DATABASE_NAME:
        return True
    return any(
        name == DATABASE_NAME + suffix for suffix in SQLITE_SIDECAR_SUFFIXES
    )


def data_files(data_dir: Path) -> list[Path]:
    """Every regular file in the data directory except the SQLite files.

    Paths are relative to the data directory and include keys/.
    """
    found = []
    for path in sorted(data_dir.rglob("*")):
        if not path.is_file():
            continue
        relative = path.relative_to(data_dir)
        if is_sqlite_file(relative):
            continue
        found.append(relative)
    return found


# --------------------------------------------------------------------------
# Copying the live data
# --------------------------------------------------------------------------

def snapshot_database(live_db: Path, copy: Path) -> None:
    """Copy a live SQLite database safely.

    A plain file copy can miss changes still sitting in the -wal file. The
    SQLite backup API reads a consistent view instead. The source is opened
    read-only so a backup run can never change the live database.
    """
    source = sqlite3.connect(f"file:{live_db}?mode=ro", uri=True)
    target = sqlite3.connect(copy)
    try:
        source.backup(target)
    finally:
        target.close()
        source.close()

    check = sqlite3.connect(copy)
    try:
        result = check.execute("PRAGMA quick_check").fetchone()[0]
    finally:
        check.close()
    if result != "ok":
        raise BackupError(f"database snapshot failed quick_check: {result}")


def copy_is_complete(copy: Path) -> bool:
    """A .json copy must parse; other files are accepted as they are."""
    if copy.suffix != ".json":
        return True
    try:
        json.loads(copy.read_text(encoding="utf-8"))
    except (ValueError, UnicodeDecodeError):
        return False
    return True


def copy_data_file(data_dir: Path, relative: Path, staging: Path) -> None:
    source = data_dir / relative
    target = staging / relative
    target.parent.mkdir(parents=True, exist_ok=True)
    for _attempt in range(COPY_ATTEMPTS):
        shutil.copy2(source, target)
        if copy_is_complete(target):
            return
    raise BackupError(f"{relative} did not copy as valid JSON")


def stage_data_directory(data_dir: Path, staging: Path) -> int:
    """Fill `staging` with a consistent copy of the data directory.

    Returns the number of files staged, not counting the database.
    """
    snapshot_database(data_dir / DATABASE_NAME, staging / DATABASE_NAME)
    relatives = data_files(data_dir)
    for relative in relatives:
        copy_data_file(data_dir, relative, staging)
    return len(relatives)


def write_archive(staging: Path, archive: Path) -> None:
    with tarfile.open(archive, "w:gz") as tar:
        for path in sorted(staging.rglob("*")):
            if path.is_file():
                tar.add(path, arcname=str(path.relative_to(staging)))
    os.chmod(archive, 0o600)


# --------------------------------------------------------------------------
# Encryption
# --------------------------------------------------------------------------

def run_gpg(arguments: list[str], passfile: Path) -> None:
    command = [
        "gpg",
        "--batch",
        "--yes",
        "--quiet",
        "--pinentry-mode", "loopback",
        "--passphrase-file", str(passfile),
        *arguments,
    ]
    subprocess.run(command, check=True)


def encrypt(plain: Path, passfile: Path) -> Path:
    """Encrypt `plain` and return the encrypted file, written next to it."""
    encrypted = plain.with_name(plain.name + ".gpg")
    run_gpg(
        [
            "--symmetric",
            "--cipher-algo", "AES256",
            "--output", str(encrypted),
            str(plain),
        ],
        passfile,
    )
    os.chmod(encrypted, 0o600)
    return encrypted


def decrypt(encrypted: Path, plain: Path, passfile: Path) -> None:
    run_gpg(["--output", str(plain), "--decrypt", str(encrypted)], passfile)


# --------------------------------------------------------------------------
# Retention and the off-site copy
# --------------------------------------------------------------------------

def prune_local(out_dir: Path, label: str, keep: int) -> None:
    archives = list_archives(out_dir, label)
    for old in archives[:-keep]:
        old.unlink(missing_ok=True)
        checksum_file_for(old).unlink(missing_ok=True)
        log(f"pruned local {old.name}")


def run_drive(*arguments: str) -> dict | list:
    command = [str(GOG), "drive", *arguments, "--json", "--no-input"]
    result = subprocess.run(command, capture_output=True, text=True)
    if result.returncode != 0:
        detail = result.stderr.strip()[:400]
        raise BackupError(f"Google Drive {arguments[0]} failed: {detail}")
    try:
        return json.loads(result.stdout or "{}")
    except ValueError:
        raise BackupError(
            f"Google Drive {arguments[0]} did not answer with JSON"
        ) from None


def copy_to_drive(archive: Path, account: str, folder: str) -> None:
    """Upload the archive and its checksum file.

    The checksum file goes too, so a copy downloaded from Drive can be
    checked and restored without anything from this host.
    """
    for path in (archive, checksum_file_for(archive)):
        run_drive(
            "upload", str(path),
            "--parent", folder,
            "--account", account,
        )
    log(f"uploaded {archive.name} to Google Drive")


def delete_from_drive(item: dict, account: str) -> None:
    # --permanent skips the Drive trash, which would otherwise keep
    # deleted people's data for another 30 days.
    run_drive(
        "delete", item["id"],
        "--account", account,
        "--permanent",
        "--force",
    )


def prune_drive(label: str, keep: int, account: str, folder: str) -> None:
    listing = run_drive(
        "ls",
        "--parent", folder,
        "--max", "500",
        "--account", account,
    )
    files = listing.get("files", []) if isinstance(listing, dict) else listing
    prefix = f"{ARCHIVE_PREFIX}-{label}-"
    ours = [item for item in files if item.get("name", "").startswith(prefix)]

    archives = [item for item in ours if not item["name"].endswith(".sha256")]
    archives.sort(key=lambda item: item["name"])
    old_names = {item["name"] for item in archives[:-keep]}

    for item in ours:
        archive_name = item["name"].removesuffix(".sha256")
        if archive_name in old_names:
            delete_from_drive(item, account)
            log(f"pruned Google Drive {item['name']}")


# --------------------------------------------------------------------------
# Unpacking and checking an archive
# --------------------------------------------------------------------------

def confirm_checksum(archive: Path) -> None:
    checksum_file = checksum_file_for(archive)
    if not checksum_file.is_file():
        raise BackupError(f"no checksum file next to {archive.name}")
    words = checksum_file.read_text(encoding="utf-8").split()
    if not words:
        raise BackupError(f"checksum file for {archive.name} is empty")
    expected = words[0]
    if expected != sha256_of(archive):
        raise BackupError(f"checksum mismatch for {archive.name}")


def unpack(archive: Path, passfile: Path | None, target: Path) -> None:
    """Decrypt (when needed) and extract `archive` into `target`."""
    with tempfile.TemporaryDirectory() as scratch:
        tarball = archive
        if archive.suffix == ".gpg":
            if passfile is None:
                raise BackupError("archive is encrypted; --passfile required")
            tarball = Path(scratch) / archive.stem
            decrypt(archive, tarball, passfile)
        with tarfile.open(tarball, "r:gz") as tar:
            tar.extractall(target, filter="data")


def table_names(database: Path) -> set[str]:
    connection = sqlite3.connect(f"file:{database}?mode=ro", uri=True)
    try:
        rows = connection.execute(
            "SELECT name FROM sqlite_master WHERE type = 'table'"
        ).fetchall()
    finally:
        connection.close()
    return {row[0] for row in rows}


def check_restored_database(database: Path) -> tuple[int, int]:
    """Integrity-check a restored database.

    Returns (number of tables, total number of rows).
    """
    if not database.is_file():
        raise BackupError(f"archive has no {DATABASE_NAME}")
    connection = sqlite3.connect(f"file:{database}?mode=ro", uri=True)
    try:
        result = connection.execute("PRAGMA integrity_check").fetchone()[0]
        if result != "ok":
            raise BackupError(f"restored database is damaged: {result}")
        tables = table_names(database)
        total_rows = 0
        for table in tables:
            count = connection.execute(
                f'SELECT COUNT(*) FROM "{table}"'
            ).fetchone()[0]
            total_rows += count
    finally:
        connection.close()
    return len(tables), total_rows


def check_restored_files(restored: Path) -> int:
    """Every restored .json file must parse. Returns the file count."""
    relatives = data_files(restored)
    for relative in relatives:
        if not copy_is_complete(restored / relative):
            raise BackupError(f"restored {relative} is not valid JSON")
    return len(relatives)


def check_against_live(restored: Path, data_dir: Path) -> None:
    """Fail when the archive lacks a table or file the live site has."""
    live_tables = table_names(data_dir / DATABASE_NAME)
    restored_tables = table_names(restored / DATABASE_NAME)
    missing_tables = sorted(live_tables - restored_tables)
    if missing_tables:
        raise BackupError(f"archive is missing tables: {missing_tables}")

    live_files = set(data_files(data_dir))
    restored_files = set(data_files(restored))
    missing_files = sorted(str(path) for path in live_files - restored_files)
    if missing_files:
        raise BackupError(f"archive is missing files: {missing_files}")


def check_restored_copy(restored: Path, data_dir: Path | None) -> str:
    """Run every check on an unpacked archive. Returns a one-line summary."""
    tables, rows = check_restored_database(restored / DATABASE_NAME)
    files = check_restored_files(restored)
    if data_dir is not None:
        check_against_live(restored, data_dir)
    return f"{tables} tables, {rows} rows, {files} other files"


# --------------------------------------------------------------------------
# Commands
# --------------------------------------------------------------------------

def write_encrypted_archive(
    data_dir: Path,
    out_dir: Path,
    name: str,
    passfile: Path,
) -> tuple[Path, int]:
    """Copy, pack and encrypt the data directory.

    Returns the encrypted archive and the number of files in it, not
    counting the database.

    The unencrypted copy and the unencrypted archive only ever exist inside
    one temporary folder. That folder is deleted when this function ends,
    also when a step fails, so a failed run leaves nothing readable behind.
    """
    with tempfile.TemporaryDirectory(dir=out_dir) as workspace_name:
        workspace = Path(workspace_name)
        staging = workspace / "staging"
        staging.mkdir()
        file_count = stage_data_directory(data_dir, staging)

        plain_archive = workspace / name
        write_archive(staging, plain_archive)
        encrypted = encrypt(plain_archive, passfile)

        archive = out_dir / encrypted.name
        checksum = checksum_file_for(encrypted)
        digest = sha256_of(encrypted)
        checksum.write_text(f"{digest}  {archive.name}\n", encoding="utf-8")

        # The workspace is inside out_dir, so each move is a rename on one
        # filesystem: a file appears complete or not at all. The checksum
        # goes first, so an archive is never in place without its checksum.
        os.replace(checksum, checksum_file_for(archive))
        os.replace(encrypted, archive)
    return archive, file_count


def command_backup(options: argparse.Namespace) -> None:
    data_dir = Path(options.data_dir)
    out_dir = Path(options.out_dir)
    passfile = Path(options.passfile)

    if not (data_dir / DATABASE_NAME).is_file():
        raise BackupError(f"no {DATABASE_NAME} in {data_dir}")
    if not passfile.is_file():
        raise BackupError(f"passphrase file {passfile} does not exist")

    out_dir.mkdir(parents=True, exist_ok=True)
    os.chmod(out_dir, 0o700)

    stamp = dt.datetime.now(dt.timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    name = f"{ARCHIVE_PREFIX}-{options.label}-{stamp}.tar.gz"

    archive, file_count = write_encrypted_archive(
        data_dir, out_dir, name, passfile
    )
    size = archive.stat().st_size
    log(f"wrote {archive.name}: {size} bytes, database + {file_count} files")

    prune_local(out_dir, options.label, options.keep)

    if options.drive_account and options.drive_folder:
        copy_to_drive(archive, options.drive_account, options.drive_folder)
        prune_drive(
            options.label,
            options.keep,
            options.drive_account,
            options.drive_folder,
        )
    else:
        log("no Google Drive folder configured; archive is on this host only")


def newest_archive(out_dir: Path, label: str) -> Path:
    archives = list_archives(out_dir, label)
    if not archives:
        raise BackupError(f"no '{label}' archives in {out_dir}")
    return archives[-1]


def command_verify(options: argparse.Namespace) -> None:
    out_dir = Path(options.out_dir)
    passfile = Path(options.passfile) if options.passfile else None
    data_dir = Path(options.data_dir) if options.data_dir else None

    if options.archive:
        archive = Path(options.archive)
    else:
        archive = newest_archive(out_dir, options.label)

    confirm_checksum(archive)
    with tempfile.TemporaryDirectory() as restored_name:
        restored = Path(restored_name)
        unpack(archive, passfile, restored)
        summary = check_restored_copy(restored, data_dir)
    log(f"verified {archive.name}: {summary}")
    log("restore verification PASSED")


def nearest_existing_folder(path: Path) -> Path:
    """The closest folder above `path` that already exists."""
    for parent in path.absolute().parents:
        if parent.is_dir():
            return parent
    raise BackupError(f"no existing folder above {path}")


def command_restore(options: argparse.Namespace) -> None:
    archive = Path(options.archive)
    target = Path(options.target)
    passfile = Path(options.passfile) if options.passfile else None

    if target.exists() and any(target.iterdir()):
        raise BackupError(f"{target} is not empty; restore needs an empty folder")
    confirm_checksum(archive)

    # Unpack and check in a temporary folder near the target. Nothing is
    # created at or above the target until every check has passed, so a
    # failed restore leaves nothing behind.
    workspace_parent = nearest_existing_folder(target)
    with tempfile.TemporaryDirectory(dir=workspace_parent) as workspace_name:
        unpacked = Path(workspace_name) / "data"
        unpacked.mkdir(mode=0o700)
        unpack(archive, passfile, unpacked)
        summary = check_restored_copy(unpacked, data_dir=None)
        target.parent.mkdir(parents=True, exist_ok=True)
        if target.exists():
            target.rmdir()
        os.replace(unpacked, target)
    os.chmod(target, 0o700)
    log(f"restored {archive.name} into {target}: {summary}")
    log("the live data directory was not changed; see docs/backups.md")


def count_of_at_least_one(text: str) -> int:
    """Read --keep. Zero or less would prune nothing, or the wrong archives."""
    try:
        count = int(text)
    except ValueError:
        raise argparse.ArgumentTypeError(f"{text!r} is not a whole number")
    if count < 1:
        raise argparse.ArgumentTypeError("must be at least 1")
    return count


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    commands = parser.add_subparsers(dest="command", required=True)

    backup = commands.add_parser("backup", help="write a new archive")
    backup.add_argument("--data-dir", required=True)
    backup.add_argument("--out-dir", required=True)
    backup.add_argument("--passfile", required=True)
    backup.add_argument("--label", default="prod")
    backup.add_argument("--keep", type=count_of_at_least_one, default=30)
    # The Drive settings usually come from the service's environment file,
    # so the account and folder id stay out of this public repository.
    backup.add_argument(
        "--drive-account",
        default=os.environ.get("AVI_BACKUP_DRIVE_ACCOUNT"),
    )
    backup.add_argument(
        "--drive-folder",
        default=os.environ.get("AVI_BACKUP_DRIVE_FOLDER"),
    )
    backup.set_defaults(run=command_backup)

    verify = commands.add_parser("verify", help="prove an archive restores")
    verify.add_argument("--out-dir", required=True)
    verify.add_argument("--passfile")
    verify.add_argument("--label", default="prod")
    verify.add_argument("--archive", help="default: the newest archive")
    verify.add_argument(
        "--data-dir",
        help="also compare the archive against this live data directory",
    )
    verify.set_defaults(run=command_verify)

    restore = commands.add_parser("restore", help="unpack into an empty folder")
    restore.add_argument("--archive", required=True)
    restore.add_argument("--target", required=True)
    restore.add_argument("--passfile")
    restore.set_defaults(run=command_restore)

    return parser


def main() -> int:
    options = build_parser().parse_args()
    try:
        options.run(options)
    except BackupError as error:
        log(f"FAILED: {error}")
        return 1
    except subprocess.CalledProcessError as error:
        log(f"FAILED: {error.cmd[0]} exited with {error.returncode}")
        return 1
    except (OSError, sqlite3.Error, tarfile.TarError) as error:
        # A missing file, a full disk, a locked database, a broken archive.
        log(f"FAILED: {type(error).__name__}: {error}")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
