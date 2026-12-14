#!/usr/bin/env bash
# Renames Hive's package library on \\qumulo-1\DFU_Library and re-points the server mount at it. Stop hive-server first.
#   sudo bash move-hive-storage.sh Software/cordon/hive Software/cordon/cordon-hive
# Also removes the retired /mnt/hive-packages mount (it pointed inside the folder being renamed).
set -euo pipefail
SHARE=//qumulo-1.ccu.local/DFU_Library
FROM=${1:?old folder, e.g. Software/cordon/hive}
TO=${2:?new folder, e.g. Software/cordon/cordon-hive}
MP=/mnt/hive-storage
OLD_MP=/mnt/hive-packages
CRED=/root/.smb-dfu

[ "$(id -u)" -eq 0 ] || { echo "Run with sudo."; exit 1; }
[ -f "$CRED" ] || { echo "Missing $CRED"; exit 1; }
if docker ps --format '{{.Names}}' | grep -q '^cordon-hive-hive-server-1$'; then
  echo "hive-server is still running; stop it first."; exit 1
fi

echo "== 1/4 Unmounting $MP and the retired $OLD_MP"
mountpoint -q "$MP" && umount "$MP"
mountpoint -q "$OLD_MP" && umount "$OLD_MP"

echo "== 2/4 Renaming $FROM to $TO on the share"
tmp=$(mktemp -d)
mount -t cifs "$SHARE" "$tmp" -o "credentials=$CRED,sec=ntlmssp,vers=3.0"
trap 'umount "$tmp" 2>/dev/null || true; rmdir "$tmp" 2>/dev/null || true' EXIT
[ -d "$tmp/$FROM" ] || { echo "$FROM not found on the share"; exit 1; }
[ ! -e "$tmp/$TO" ] || { echo "$TO already exists on the share; not overwriting"; exit 1; }
mv "$tmp/$FROM" "$tmp/$TO"
umount "$tmp"; rmdir "$tmp"; trap - EXIT

echo "== 3/4 Updating /etc/fstab (backup taken)"
cp /etc/fstab "/etc/fstab.bak-hive-$(date +%Y%m%d%H%M%S)"
sed -i "s#^$SHARE/$FROM $MP #$SHARE/$TO $MP #" /etc/fstab
sed -i "\#[[:space:]]$OLD_MP[[:space:]]#d" /etc/fstab
grep -q "^$SHARE/$TO $MP " /etc/fstab || { echo "fstab entry for $MP not updated"; exit 1; }
rmdir "$OLD_MP" 2>/dev/null || { chattr -i "$OLD_MP" 2>/dev/null && rmdir "$OLD_MP"; } || true
systemctl daemon-reload
mount "$MP"

echo "== 4/4 Checking Hive's container user (uid 1654) can write"
setpriv --reuid=1654 --regid=1654 --clear-groups sh -c "echo ok > '$MP/.hive-write-test' && rm '$MP/.hive-write-test'"
df -h "$MP"
echo "DONE: $SHARE/$TO is mounted at $MP. Start hive-server again."
