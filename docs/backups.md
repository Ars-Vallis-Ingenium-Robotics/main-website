# Site data backups

The site keeps everything it cannot rebuild from Git in one data directory:
`site.db`, the JSON stores (`accounts.json`, `countdowns.json`, ...) and
`keys/`. Production's is `~/.local/share/avi-site-prod/data`.

## What runs

| Piece | Where |
| --- | --- |
| Script | `deploy/backup/avi_site_backup.py`, installed to `~/.local/share/avi-site-backup/ops/` |
| Schedule | `avi-site-backup.timer`, nightly at 3:45 AM Pacific |
| Archives | `~/.local/share/avi-site-backup/archives/`, newest 30 kept |
| Passphrase | `~/.config/avi-site/backup-passphrase` (mode 600) |

Each night the service:

1. Copies `site.db` with SQLite's backup API, so changes still in the
   `-wal` file are included. The live database is opened read-only.
2. Copies every other file in the data directory, including `keys/`.
3. Packs the copy into one `tar.gz`, encrypts it with gpg (AES-256) and
   writes a `.sha256` checksum next to it.
4. Deletes local archives beyond the newest 30.
5. Copies the archive to Google Drive, if a folder is configured, and
   permanently deletes Drive copies beyond the newest 30.
6. Runs `verify`: decrypts the new archive into a temporary folder and
   fails the run unless the checksum matches, the database passes its
   integrity check, every JSON file parses, and no live table or file is
   missing from the archive.

A failed run shows as a failed unit:

```sh
systemctl --user status avi-site-backup.service
journalctl --user -u avi-site-backup.service -n 20
```

## The passphrase

Archives can only be opened with the passphrase file. If the server is lost
and nobody else holds a copy of the passphrase, the off-site archives are
unrecoverable. Keep a copy in a password manager. Never commit it, paste it
in chat, or put it on a command line.

## Restore drill

`deploy/backup/restore-drill.sh` unpacks the newest archive into a throwaway
folder and starts the current production release on it on a spare local
port. It passes only when the health check, the home page and the sign-in
page all answer 200 and the log has no errors. Then it deletes the folder.
It never touches the live site. Run it after changing anything here, and
before relying on a backup.

## Restoring production

1. Pick an archive from `~/.local/share/avi-site-backup/archives/`, or
   download one from the Drive folder together with its `.sha256` file.
2. Stop the site and move the current data aside. Do not delete it.

   ```sh
   systemctl --user stop avi-site-prod.service
   cd ~/.local/share/avi-site-prod
   mv data data.before-restore
   ```

3. Restore into a new, empty data directory.

   ```sh
   python3 ~/.local/share/avi-site-backup/ops/avi_site_backup.py restore \
       --archive <path to archive> \
       --target ~/.local/share/avi-site-prod/data \
       --passfile ~/.config/avi-site/backup-passphrase
   ```

4. Start the site and check it.

   ```sh
   systemctl --user start avi-site-prod.service
   curl -s -o /dev/null -w '%{http_code}\n' \
       -H 'Host: avirobotics.org' http://127.0.0.1:5080/healthz
   ```

5. Once the site is confirmed good, delete `data.before-restore`.

An archive made by an older release restores cleanly onto a newer release:
the site applies its numbered migrations at startup. Restoring a newer
archive onto an older release is not supported.

## First-time setup on a server

```sh
mkdir -p ~/.local/share/avi-site-backup/ops
chmod 700 ~/.local/share/avi-site-backup ~/.local/share/avi-site-backup/ops
install -m 700 deploy/backup/avi_site_backup.py ~/.local/share/avi-site-backup/ops/

# Create the passphrase once. This prints nothing.
( umask 077; python3 -c "import secrets; print(secrets.token_urlsafe(32))" \
    > ~/.config/avi-site/backup-passphrase )

install -m 644 deploy/systemd/avi-site-backup.service \
    deploy/systemd/avi-site-backup.timer ~/.config/systemd/user/
systemctl --user daemon-reload
systemctl --user enable --now avi-site-backup.timer
systemctl --user start avi-site-backup.service
```

After editing the script in Git, install it again with the `install -m 700`
line above. The timer runs the installed copy, not the checkout.

## Off-site copy

Create `~/.config/avi-site/backup.env` (mode 600) with two lines:

```
AVI_BACKUP_DRIVE_ACCOUNT=<google account>
AVI_BACKUP_DRIVE_FOLDER=<drive folder id>
```

The service reads that file if it exists. It lives on the server, not in
Git, because this repository is public. Uploads go through the host's
`gog-session` wrapper. Use a dedicated Drive folder that only the owner can
open.

## Tests

```sh
python3 tests/backup/test_avi_site_backup.py
```

The tests build a throwaway data directory with made-up rows. They cover
backup then verify, encryption and file modes, restore of rows still in the
`-wal` file, refusal to restore into a non-empty folder, damaged archives,
a wrong passphrase, a table missing from the archive, and retention.

They also cover what a failure leaves behind: a failed encryption leaves no
unencrypted copy, and a failed restore leaves no half-written folder.

Not covered by the tests: the Google Drive upload and pruning. Those need a
real Drive folder; they were checked by hand with made-up data.
