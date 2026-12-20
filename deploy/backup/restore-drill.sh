#!/usr/bin/env bash
# Restore drill: prove the newest backup can run the site.
#
# Unpacks the newest production archive into a throwaway folder, starts the
# current production release on it on a spare local port, checks that the
# health check, the home page and the sign-in page all answer 200 and that
# the log has no errors, then stops it and deletes the folder.
#
# The live site and the live data directory are never touched. The drill
# starts the site without prod.env, so it has no Discord token or Google
# sign-in secrets and cannot post or send anything.
#
# Usage:  deploy/backup/restore-drill.sh
set -euo pipefail

BACKUP_SCRIPT="$HOME/.local/share/avi-site-backup/ops/avi_site_backup.py"
ARCHIVE_DIR="$HOME/.local/share/avi-site-backup/archives"
PASSFILE="$HOME/.config/avi-site/backup-passphrase"
RELEASE="$(readlink -f "$HOME/.local/share/avi-site-prod/current")"
DRILL_PORT=5198
DRILL_DIR="$(mktemp -d "${TMPDIR:-/tmp}/avi-restore-drill.XXXXXX")"
APP_PID=""

cleanup() {
    if [ -n "$APP_PID" ]; then
        kill "$APP_PID" 2>/dev/null || true
        wait "$APP_PID" 2>/dev/null || true
    fi
    rm -rf "$DRILL_DIR"
}
trap cleanup EXIT

newest_archive="$(ls "$ARCHIVE_DIR"/avi-site-prod-*.tar.gz.gpg | tail -n 1)"
echo "archive: $(basename "$newest_archive")"

python3 "$BACKUP_SCRIPT" restore \
    --archive "$newest_archive" \
    --target "$DRILL_DIR/data" \
    --passfile "$PASSFILE"

# env -i gives the drill a clean environment, so none of the production
# secrets from this shell or from prod.env reach it.
cd "$RELEASE"
env -i \
    PATH="$PATH" \
    HOME="$HOME" \
    DOTNET_NOLOGO=1 \
    ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS="http://127.0.0.1:$DRILL_PORT" \
    "AllowedHosts=localhost;127.0.0.1" \
    PayPal__Mode=Off \
    Store__DataDirectory="$DRILL_DIR/data" \
    /usr/bin/dotnet "$RELEASE/AviSite.Web.dll" > "$DRILL_DIR/app.log" 2>&1 &
APP_PID=$!

status="none"
for _attempt in $(seq 1 60); do
    status="$(curl -s -o /dev/null -w '%{http_code}' \
        "http://127.0.0.1:$DRILL_PORT/healthz" || true)"
    if [ "$status" = "200" ]; then
        break
    fi
    sleep 0.5
done
echo "healthz on restored data: $status"

pages_ok="yes"
for path in / /admin/login; do
    code="$(curl -s -o /dev/null -w '%{http_code}' \
        "http://127.0.0.1:$DRILL_PORT$path" || true)"
    echo "GET $path -> $code"
    if [ "$code" != "200" ]; then
        pages_ok="no"
    fi
done

errors="$(grep -c -i -E '^(fail|crit)|Unhandled exception' \
    "$DRILL_DIR/app.log" || true)"
echo "errors in the drill's log: $errors"

if [ "$status" != "200" ] || [ "$pages_ok" != "yes" ] || [ "$errors" != "0" ]; then
    echo "RESTORE DRILL FAILED"
    grep -i -A2 -E '^(fail|crit)' "$DRILL_DIR/app.log" | cut -c1-200 | head -20
    exit 1
fi
echo "RESTORE DRILL PASSED"
