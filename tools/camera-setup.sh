#!/usr/bin/env bash
#
# Sets up the front door camera's secrets on the Mac mini after the security review
# (johannes-goellner/HannesCloud.Backend#263, hxhannes68/HannesCloud.SmartHomeProxy#7):
#
#   1. pulls this repository
#   2. writes go2rtc.env (camera login, LAN address, API password) — go2rtc no longer gets secrets.env
#   3. adds Go2Rtc__ApiPassword and Camera__CertificateSha256 to secrets.env
#   4. adjusts go2rtc in the global compose file: own env file, image 1.9.15, no port 1984
#   5. prints the proxy's Auth0 client id, which the server needs for SmartHome__IngestClients
#   6. optionally rebuilds and restarts everything
#
# Run it from anywhere; pass the global compose file (the one that also runs pvcollector,
# homeassistant, …):
#
#   ./tools/camera-setup.sh ../hannescloud-proxy/compose.yaml
#
# Safe to run again: existing values are kept, every file it changes is backed up first
# (<file>.bak-<timestamp>).
set -euo pipefail

repo="$(cd "$(dirname "$0")/.." && pwd)"
secrets="$repo/secrets.env"
go2rtc_env="$repo/go2rtc.env"
global_compose="${1:-}"
stamp="$(date +%Y%m%d-%H%M%S)"

say() { printf '\n\033[1m%s\033[0m\n' "$*"; }
fail() { printf '\033[31m%s\033[0m\n' "$*" >&2; exit 1; }
confirm() { read -r -p "$1 [j/N] " answer; [[ "$answer" =~ ^[jJyY]$ ]]; }

backup() { [[ -f "$1" ]] && cp -p "$1" "$1.bak-$stamp" && echo "  Backup: $1.bak-$stamp"; return 0; }

# Value of KEY in an env file, empty if missing.
get_env() { [[ -f "$1" ]] && awk -F= -v k="$2" '$1 == k { sub(/^[^=]*=/, ""); print; exit }' "$1" || true; }

# Sets KEY=VALUE in an env file: replaces the line if it exists, appends it otherwise.
set_env() {
  local file="$1" key="$2" value="$3" tmp
  tmp="$(mktemp)"
  if grep -q "^$key=" "$file" 2>/dev/null; then
    awk -F= -v k="$key" -v v="$value" '$1 == k { print k "=" v; next } { print }' "$file" > "$tmp"
  else
    cat "$file" > "$tmp" 2>/dev/null || true
    [[ -s "$tmp" && -n "$(tail -c1 "$tmp")" ]] && echo >> "$tmp"
    echo "$key=$value" >> "$tmp"
  fi
  cat "$tmp" > "$file"
  rm -f "$tmp"
}

[[ -f "$secrets" ]] || fail "secrets.env nicht gefunden: $secrets"
[[ -z "$global_compose" || -f "$global_compose" ]] || fail "Globale compose-Datei nicht gefunden: $global_compose"

# ── 1. Repository ────────────────────────────────────────────────────────────
say "1/6 Repository aktualisieren"
git -C "$repo" pull --ff-only

# ── 2. go2rtc.env ────────────────────────────────────────────────────────────
say "2/6 go2rtc.env"
camera_host="$(get_env "$secrets" Camera__Host)"
camera_user="$(get_env "$secrets" Camera__Username)"
camera_password="$(get_env "$secrets" Camera__Password)"
[[ -n "$camera_host" && -n "$camera_password" ]] || fail "Camera__Host und Camera__Password müssen in secrets.env stehen."

api_password="$(get_env "$go2rtc_env" Go2Rtc__ApiPassword)"
[[ -n "$api_password" ]] || api_password="$(get_env "$secrets" Go2Rtc__ApiPassword)"
[[ -n "$api_password" ]] || api_password="$(openssl rand -hex 24)"

lan_ip="$(get_env "$go2rtc_env" Go2Rtc__LanIp)"
[[ -n "$lan_ip" ]] || lan_ip="$(get_env "$secrets" Go2Rtc__LanIp)"
[[ -n "$lan_ip" ]] || lan_ip="$(ipconfig getifaddr en0 2>/dev/null || ipconfig getifaddr en1 2>/dev/null || true)"
[[ -n "$lan_ip" ]] || fail "LAN-IP des Mac mini nicht gefunden; bitte Go2Rtc__LanIp in secrets.env eintragen."

backup "$go2rtc_env"
touch "$go2rtc_env"
chmod 600 "$go2rtc_env"
set_env "$go2rtc_env" Camera__Host "$camera_host"
set_env "$go2rtc_env" Camera__Username "${camera_user:-admin}"
set_env "$go2rtc_env" Camera__Password "$camera_password"
set_env "$go2rtc_env" Go2Rtc__LanIp "$lan_ip"
set_env "$go2rtc_env" Go2Rtc__ApiPassword "$api_password"
echo "  go2rtc.env geschrieben (Kamera $camera_host, LAN-IP $lan_ip)"

# ── 3. secrets.env ───────────────────────────────────────────────────────────
say "3/6 secrets.env: API-Passwort und Kamera-Zertifikat"
backup "$secrets"
set_env "$secrets" Go2Rtc__ApiPassword "$api_password"

fingerprint="$(openssl s_client -connect "$camera_host:443" -servername "$camera_host" </dev/null 2>/dev/null \
  | openssl x509 -noout -fingerprint -sha256 2>/dev/null | cut -d= -f2 || true)"
pinned="$(get_env "$secrets" Camera__CertificateSha256)"
if [[ -z "$fingerprint" ]]; then
  echo "  Kamera unter https://$camera_host nicht erreichbar — Zertifikat bitte später eintragen."
elif [[ "$pinned" == "$fingerprint" ]]; then
  echo "  Zertifikat schon angepinnt: $fingerprint"
else
  echo "  Zertifikat der Kamera (SHA-256): $fingerprint"
  [[ -n "$pinned" ]] && echo "  Bisher angepinnt:               $pinned"
  echo "  Nur übernehmen, wenn du sicher im eigenen Netz bist (das ist der Abdruck, dem der Proxy ab jetzt vertraut)."
  if confirm "  Übernehmen?"; then
    set_env "$secrets" Camera__CertificateSha256 "$fingerprint"
    echo "  Angepinnt."
  fi
fi

# ── 4. Global compose ────────────────────────────────────────────────────────
say "4/6 Globale compose-Datei"
if [[ -z "$global_compose" ]]; then
  echo "  Übersprungen (keine Datei angegeben)."
else
  backup "$global_compose"
  tmp="$(mktemp)"
  # Only inside the go2rtc service block: image tag, env file, and no published API port.
  awk '
    /^  [A-Za-z0-9_.-]+:[[:space:]]*$/ { in_go2rtc = ($1 == "go2rtc:") }
    in_go2rtc && /image:[[:space:]]*alexxit\/go2rtc/ { sub(/alexxit\/go2rtc:.*/, "alexxit/go2rtc:1.9.15") }
    in_go2rtc && /HannesCloud\.SmartHomeProxy\/secrets\.env/ { sub(/secrets\.env/, "go2rtc.env") }
    in_go2rtc && /"1984:1984"/ { next }
    { print }
  ' "$global_compose" > "$tmp"
  if cmp -s "$tmp" "$global_compose"; then
    echo "  Schon aktuell."
  else
    diff -u "$global_compose" "$tmp" || true
    cat "$tmp" > "$global_compose"
    echo "  Angepasst."
  fi
  rm -f "$tmp"
  grep -q "go2rtc.env" "$global_compose" || echo "  Achtung: im go2rtc-Block steht kein go2rtc.env — bitte von Hand prüfen."
fi

# ── 5. Client id for the server ──────────────────────────────────────────────
say "5/6 Für den Server"
client_id="$(get_env "$secrets" Cloud__Auth0__ClientId)"
owner="$(get_env "$secrets" Cloud__OwnerUserId)"
echo "  Auf dem Server gehört in secrets.env (keine Geheimnisse, Claude kann das eintragen):"
echo "    SmartHome__IngestClients__${client_id}=${owner}"

# ── 6. Restart ───────────────────────────────────────────────────────────────
say "6/6 Neu bauen und starten"
echo "  Erst ausführen, wenn auf dem Server die neue nats.conf aktiv ist (eigener Inbox-Präfix)."
if [[ -n "$global_compose" ]] && confirm "  Jetzt 'docker compose up -d --build' für $(basename "$(dirname "$global_compose")") ausführen?"; then
  docker compose -f "$global_compose" up -d --build
  echo
  docker compose -f "$global_compose" ps --format '{{.Service}}: {{.Status}}'
  echo "  Prüfen: docker compose -f $global_compose logs --tail 40 smarthomeproxy go2rtc"
fi

say "Fertig."
