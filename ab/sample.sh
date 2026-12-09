#!/bin/sh
# SPDX-License-Identifier: AGPL-3.0-or-later

set -u
LC_ALL=C
export LC_ALL

timestamp=$(date -u '+%Y-%m-%dT%H:%M:%SZ' 2>/dev/null) || timestamp=

# Query the stored row directly, rather than invoking a potentially caching getter.
delay=$(docker exec -w /app dispatcharr sh -c '
    export DJANGO_SECRET_KEY
    DJANGO_SECRET_KEY=$(cat /data/jwt) || exit 1
    python manage.py shell -c '"'"'
from core.models import CoreSettings
import json
row = CoreSettings.objects.filter(key="proxy_settings").values().get()
for value in row.values():
    if isinstance(value, str):
        try:
            value = json.loads(value)
        except (ValueError, TypeError):
            continue
    if isinstance(value, dict) and "new_client_behind_seconds" in value:
        delay = value["new_client_behind_seconds"]
        if type(delay) in (int, float) and delay >= 0:
            print(delay)
        break
'"'"'
' 2>/dev/null | tail -n 1) || delay=
case $delay in
    ''|*[!0-9.]*) delay= ;;
esac

# Python keeps the key out of command-line arguments and never prints the body.
stats=$(python3 - <<'PY' 2>/dev/null
import os
import json
import subprocess
import urllib.request

path = os.environ.get("DISPATCHARR_API_KEY_FILE", "/opt/grainwave-secrets/dispatcharr-admin-api-key")
try:
    try:
        with open(path, encoding="utf-8") as f:
            key = f.read().strip()
    except OSError:
        key = subprocess.check_output(
            ["sudo", "-n", "cat", path], stderr=subprocess.DEVNULL,
            timeout=5, text=True
        ).strip()
except (OSError, subprocess.SubprocessError):
    key = ""
if not key:
    print("nokey,,")
else:
    try:
        request = urllib.request.Request(
            "http://127.0.0.1:9191/proxy/stats/",
            headers={"X-API-Key": key}, method="GET"
        )
        with urllib.request.urlopen(request, timeout=10) as response:
            data = json.load(response)
        live = data["live"]
        channels = live["channels"]
        count = live["count"]
        if type(count) is not int or count < 0 or not isinstance(channels, list):
            raise ValueError("invalid live stats")
        counts = [channel["client_count"] for channel in channels]
        if any(type(n) is not int or n < 0 for n in counts) or count != len(channels):
            raise ValueError("invalid client counts")
        print("ok,{},{}".format(count, sum(counts)))
    except Exception:
        print("error,,")
PY
) || stats='error,,'
case $stats in
    ok,[0-9]*,[0-9]*|nokey,,|error,,) ;;
    *) stats='error,,' ;;
esac

events=
if logs=$(docker logs dispatcharr --since 5m 2>&1); then
    events=$(printf '%s\n' "$logs" | grep -cE 'Stream ends prematurely|buffering|no data') || :
fi
case $events in
    ''|*[!0-9]*) events= ;;
esac

printf '%s,%s,%s,%s\n' "$timestamp" "$delay" "$stats" "$events" \
    >> /opt/grainwave-gateway/ab/samples.csv 2>/dev/null || :
exit 0
