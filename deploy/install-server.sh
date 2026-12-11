#!/usr/bin/env bash
set -euo pipefail

[[ $# -eq 3 ]] || { echo 'Usage: install-server.sh STAGE VERSION SHA256' >&2; exit 2; }
stage="$(cd -- "$1" && pwd -P)"
version="$2"
expected_hash="$3"
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
[[ $EUID -eq 0 && $stage == /var/tmp/agent-remote-control-"$version".* ]]
[[ $expected_hash =~ ^[0-9a-f]{64}$ ]]

archive="$stage/agent-remote-control-$version-server-linux-x64.tar.gz"
service=agent-remote-control.service
app=/usr/local/lib/agent-remote-control
release="$app/releases/$version-$(printf '%.12s' "$expected_hash")"
state=/var/lib/agent-remote-control
settings=/etc/agent-remote-control/server.env

exec 9>/run/lock/agent-remote-control-release.lock
flock -n 9
printf '%s  %s\n' "$expected_hash" "$archive" | sha256sum --check --status

if ! id arc-server >/dev/null 2>&1; then
    useradd --system --user-group --home-dir "$state" --shell /usr/sbin/nologin arc-server
fi
install -d -m 0755 "$app" "$app/releases"
install -d -m 0750 -o arc-server -g arc-server "$state" "$state/data"
install -d -m 0750 /etc/agent-remote-control
if [[ ! -f $settings ]]; then
    install -m 0600 "$stage/server.env.example" "$settings"
fi

if [[ ! -x $release/Server ]]; then
    unpack="$(mktemp -d "$app/releases/.incoming.XXXXXXXX")"
    tar -xzf "$archive" --no-same-owner -C "$unpack" --strip-components=1
    test -x "$unpack/Server"
    chmod 0755 "$unpack"
    mv -T -- "$unpack" "$release"
fi
previous="$(readlink -f "$app/current" || true)"
switch_release() {
    ln -sfn "$1" "$app/current.next"
    mv -Tf -- "$app/current.next" "$app/current"
}

install -m 0644 "$stage/agent-remote-control.service.example" "/etc/systemd/system/$service"
systemd-analyze verify "/etc/systemd/system/$service"
systemctl daemon-reload
switch_release "$release"

probe_health() {
    local response
    for attempt in $(seq 1 35); do
        if response=$(curl --fail --silent --max-time 2 http://127.0.0.1:5080/healthz) &&
           [[ $response == '{"status":"ok"}' ]] && systemctl is-active --quiet "$service"; then
            return 0
        fi
        sleep 1
    done
    return 1
}

if ! systemctl restart "$service" || ! probe_health; then
    if [[ $previous == "$app"/releases/* && -x $previous/Server ]]; then
        switch_release "$previous"
        systemctl restart "$service"
        probe_health
    fi
    echo 'Agent Remote Control release failed the health check' >&2
    exit 1
fi

systemctl enable "$service"
systemctl show "$service" -p ActiveState -p SubState -p MemoryCurrent
