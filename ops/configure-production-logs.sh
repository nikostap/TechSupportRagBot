#!/usr/bin/env bash
set -euo pipefail

if [[ $(id -u) -ne 0 ]]; then
    echo 'Run as root' >&2
    exit 1
fi

mkdir -p /etc/systemd/journald.conf.d /etc/systemd/system/logrotate.timer.d
cat >/etc/systemd/journald.conf.d/90-classeng-size-limit.conf <<'EOF'
[Journal]
Storage=persistent
SystemMaxUse=100M
SystemMaxFileSize=100M
RuntimeMaxUse=100M
RuntimeMaxFileSize=100M
EOF

cat >/etc/systemd/system/logrotate.timer.d/90-classeng-frequency.conf <<'EOF'
[Timer]
OnCalendar=
OnCalendar=*:0/10
AccuracySec=1min
EOF

python3 - <<'PY'
from pathlib import Path
import re

for path in Path('/etc/logrotate.d').iterdir():
    if not path.is_file():
        continue
    original = path.read_text()
    if '{' not in original:
        continue
    result = re.sub(r'(?m)^\s*(?:daily|weekly|monthly|yearly|hourly|rotate\s+\d+|(?:minsize|maxsize|size)\s+\S+)\s*$', '', original)
    result = re.sub(r'(?m)^([^\n]*\{)\s*$', r'\1\n    size 100M\n    rotate 0', result)
    if result != original:
        path.write_text(result)

config = Path('/etc/logrotate.conf')
original = config.read_text()
result = re.sub(r'(?m)^\s*(?:daily|weekly|monthly|yearly|hourly|rotate\s+\d+|(?:minsize|maxsize|size)\s+\S+)\s*$', '', original)
result = 'size 100M\nrotate 0\n' + result
if result != original:
    config.write_text(result)
PY

logrotate -d /etc/logrotate.conf >/dev/null 2>&1
if [[ -f /etc/sysstat/sysstat ]]; then
    sed -i -E 's/^HISTORY=.*/HISTORY=1/' /etc/sysstat/sysstat
fi
systemctl daemon-reload
systemctl restart systemd-journald
systemctl restart logrotate.timer
journalctl --rotate
journalctl --vacuum-size=100M
