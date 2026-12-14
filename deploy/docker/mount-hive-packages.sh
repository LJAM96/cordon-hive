#!/usr/bin/env bash
# Mounts a folder of \qumulo-1\DFU_Library for the Hive server (uid 1654). Safe to re-run. Uses the existing DFUChat
# credentials file; no password is stored here.
#   sudo bash mount-hive-packages.sh Software/cordon/cordon-hive /mnt/hive-storage   # the whole library: {tool}\current|pending|archive
set -euo pipefail
SHARE=//qumulo-1.ccu.local/DFU_Library
SUB=${1:-Software/cordon/cordon-hive}
MP=${2:-/mnt/hive-storage}
CRED=/root/.smb-dfu
OPTS="credentials=$CRED,sec=ntlmssp,vers=3.0,uid=1654,gid=1654,forceuid,forcegid,file_mode=0640,dir_mode=0750,noperm,_netdev,nofail,x-systemd.requires=network-online.target"

[ "$(id -u)" -eq 0 ] || { echo "Run with sudo."; exit 1; }
[ -f "$CRED" ] || { echo "Missing $CRED"; exit 1; }

echo "== 1/4 Creating $SUB on the share (also proves the DFUChat account can write there)"
tmp=$(mktemp -d)
mount -t cifs "$SHARE" "$tmp" -o "credentials=$CRED,sec=ntlmssp,vers=3.0"
trap 'umount "$tmp" 2>/dev/null || true; rmdir "$tmp" 2>/dev/null || true' EXIT
mkdir -p "$tmp/$SUB"
umount "$tmp"; rmdir "$tmp"; trap - EXIT

echo "== 2/4 Preparing $MP (locked when not mounted, so nothing lands on the local disk by mistake)"
if ! mountpoint -q "$MP"; then
  mkdir -p "$MP"
  chattr +i "$MP"
fi

echo "== 3/4 Adding to /etc/fstab (backup taken)"
if ! grep -qE "[[:space:]]$MP[[:space:]]" /etc/fstab; then
  cp /etc/fstab "/etc/fstab.bak-hive-$(date +%Y%m%d%H%M%S)"
  echo "$SHARE/$SUB $MP cifs $OPTS 0 0" >> /etc/fstab
fi
systemctl daemon-reload
mountpoint -q "$MP" || mount "$MP"

echo "== 4/4 Checking Hive's container user (uid 1654) can write"
setpriv --reuid=1654 --regid=1654 --clear-groups sh -c "echo ok > '$MP/.hive-write-test' && rm '$MP/.hive-write-test'"
df -h "$MP"
echo "DONE: $SHARE/$SUB is mounted at $MP and writable by Hive."
