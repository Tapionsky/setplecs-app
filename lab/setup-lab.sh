#!/usr/bin/env bash
# Prepares and starts the Setplecs SSH/SFTP lab.
#   LAB_BIND=0.0.0.0 ./setup-lab.sh   -> exposes the lab to the LAN (e.g. to test from a Windows PC)
set -euo pipefail
cd "$(dirname "$0")"
mkdir -p keys
PASSPHRASE="SetplecsKey-2026"
if [ ! -f keys/lab_ed25519 ]; then
  ssh-keygen -q -t ed25519 -N "$PASSPHRASE" -C "setplecs-lab-ed25519" -f keys/lab_ed25519
  ssh-keygen -q -t rsa -b 3072 -N "$PASSPHRASE" -C "setplecs-lab-rsa" -f keys/lab_rsa
fi
cat keys/lab_ed25519.pub keys/lab_rsa.pub > ssh/authorized_keys
docker compose up -d --build
echo
echo "Lab ready:"
echo "  SSH+SFTP : ${LAB_BIND:-127.0.0.1}:2222   (without SFTP: port 2223)"
echo "  User     : setplecs / SetplecsLab-2026  · key lab/keys/lab_ed25519 (passphrase: $PASSPHRASE)"
echo "  Challenge: mfa / SetplecsMfa-2026 + TOTP from secret JBSWY3DPEHPK3PXP (one-time codes: 11112222, 33334444)"
for p in 2222 2223; do ssh-keyscan -p $p 127.0.0.1 2>/dev/null | ssh-keygen -lf - -E sha256 | sed "s/^/  Fingerprint :$p /"; done
