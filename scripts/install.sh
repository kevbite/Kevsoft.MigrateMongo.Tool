#!/bin/sh
# Installs the migrate-mongo Native AOT binary. No .NET needed.
#
#   curl --proto '=https' --tlsv1.2 -fsSL https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/releases/latest/download/install.sh | sh
#   curl --proto '=https' --tlsv1.2 -fsSL .../install.sh | sh -s -- --version 0.2.0 --install-dir /usr/local/bin
#
# Options (or environment variables):
#   --version <v>        MIGRATE_MONGO_VERSION        release to install, e.g. 0.2.0 (default: latest)
#   --install-dir <dir>  MIGRATE_MONGO_INSTALL_DIR    default: /usr/local/bin as root, otherwise ~/.local/bin
#   --download-url <u>   MIGRATE_MONGO_DOWNLOAD_URL   base URL of the release assets (for mirrors and testing)
#
# Downloads use HTTPS only, redirects included, with TLS 1.2 or later; the one exception is a --download-url on this
# machine (http://127.0.0.1, http://localhost or http://[::1]), for testing and local mirrors. The archive is checked
# against SHA256SUMS, which comes from the same place: that catches a damaged download, not a tampered release. To check
# where a release came from, see https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/wiki/Verifying-Downloads.
set -eu

repository="kevbite/Kevsoft.MigrateMongo.Tool"
version="${MIGRATE_MONGO_VERSION:-}"
install_dir="${MIGRATE_MONGO_INSTALL_DIR:-}"
download_url="${MIGRATE_MONGO_DOWNLOAD_URL:-}"

fail() {
  echo "migrate-mongo install: $*" >&2
  exit 1
}

while [ $# -gt 0 ]; do
  case "$1" in
    --version) [ $# -ge 2 ] || fail "--version needs a value"; version="$2"; shift 2 ;;
    --install-dir) [ $# -ge 2 ] || fail "--install-dir needs a value"; install_dir="$2"; shift 2 ;;
    --download-url) [ $# -ge 2 ] || fail "--download-url needs a value"; download_url="$2"; shift 2 ;;
    -h|--help)
      echo "Usage: install.sh [--version <v>] [--install-dir <dir>] [--download-url <url>]"
      echo "Environment: MIGRATE_MONGO_VERSION, MIGRATE_MONGO_INSTALL_DIR, MIGRATE_MONGO_DOWNLOAD_URL"
      exit 0 ;;
    *) fail "unknown option '$1'" ;;
  esac
done

version="${version#v}"
if [ -z "$download_url" ]; then
  if [ -z "$version" ] || [ "$version" = "latest" ]; then
    download_url="https://github.com/$repository/releases/latest/download"
  else
    download_url="https://github.com/$repository/releases/download/v$version"
  fi
fi
download_url="${download_url%/}"

# True for an http:// URL whose whole authority is 127.0.0.1, localhost or [::1] with an optional numeric port: no user
# information (http://localhost:80@example.com is example.com) and nothing else.
is_local_http() {
  case "$1" in http://*) ;; *) return 1 ;; esac
  authority="${1#http://}"
  authority="${authority%%[/?#]*}"
  case "$authority" in
    127.0.0.1 | localhost | \[::1\]) return 0 ;;
    127.0.0.1:*) port="${authority#127.0.0.1:}" ;;
    localhost:*) port="${authority#localhost:}" ;;
    \[::1\]:*) port="${authority#\[::1\]:}" ;;
    *) return 1 ;;
  esac
  case "$port" in
    '' | *[!0-9]*) return 1 ;;
    *) return 0 ;;
  esac
}

if [ "${download_url#https://}" != "$download_url" ]; then
  protocols="=https"
elif is_local_http "$download_url"; then
  protocols="=http,https"
else
  fail "the download URL must start with https:// (http:// only for this machine), not $download_url"
fi

case "$(uname -s)" in
  Linux) os="linux" ;;
  Darwin) os="osx" ;;
  *) fail "$(uname -s) isn't supported. On Windows use install.ps1, or install the .NET tool: dotnet tool install -g Kevsoft.MigrateMongo.Tool" ;;
esac

case "$(uname -m)" in
  x86_64|amd64) arch="x64" ;;
  aarch64|arm64) arch="arm64" ;;
  *) fail "$(uname -m) isn't supported. Install the .NET tool instead: dotnet tool install -g Kevsoft.MigrateMongo.Tool" ;;
esac

if [ "$os" = "linux" ] && { [ -f /etc/alpine-release ] || ls /lib/ld-musl-* >/dev/null 2>&1; }; then
  os="linux-musl"
fi

rid="$os-$arch"
asset="migrate-mongo-$rid.tar.gz"

if [ -z "$install_dir" ]; then
  if [ "$(id -u)" = "0" ]; then
    install_dir="/usr/local/bin"
  else
    [ -n "${HOME:-}" ] || fail "HOME isn't set; pass --install-dir"
    install_dir="$HOME/.local/bin"
  fi
fi

temp="$(mktemp -d)"
trap 'rm -rf "$temp"' EXIT INT TERM

download() {
  if command -v curl >/dev/null 2>&1; then
    # --proto applies to redirects too; --proto-redir keeps them on HTTPS when a local --download-url uses http.
    curl -fsSL --retry 3 --proto "$protocols" --proto-redir '=https' --tlsv1.2 -o "$2" "$1"
  elif command -v wget >/dev/null 2>&1; then
    # wget has no option that keeps redirects on HTTPS (GNU wget's --https-only is for recursive downloads only), so
    # the response headers it logs are checked for a redirect anywhere else, and the download is refused. GNU wget is
    # asked for TLS 1.2 or later; BusyBox wget has no such option and uses what its TLS library allows.
    tls=""
    if wget --version 2>/dev/null | grep -q "GNU Wget"; then tls="--secure-protocol=TLSv1_2"; fi
    # shellcheck disable=SC2086 # $tls is empty or one word
    if ! wget $tls -S -O "$2" "$1" 2>"$temp/wget.log"; then
      cat "$temp/wget.log" >&2
      return 1
    fi
    # Each Location is resolved against the URL before it (//host/... keeps its scheme; /path and path keep its scheme and
    # host), and every hop has to be HTTPS, as curl's --proto-redir '=https' requires.
    insecure="$(awk -v url="$1" '
      tolower($1) == "location:" {
        location = $2
        sub(/\r$/, "", location)
        if (location ~ /^[A-Za-z][A-Za-z0-9+.-]*:/) {
          url = location
        } else if (location ~ /^\/\//) {
          match(url, /^[A-Za-z][A-Za-z0-9+.-]*:/)
          url = substr(url, 1, RLENGTH) location
        } else if (location ~ /^\//) {
          match(url, /^[A-Za-z][A-Za-z0-9+.-]*:\/\/[^\/?#]*/)
          url = substr(url, 1, RLENGTH) location
        } else {
          sub(/[?#].*$/, "", url)
          if (url ~ /^[A-Za-z][A-Za-z0-9+.-]*:\/\/[^\/]*\//) sub(/[^\/]*$/, "", url); else url = url "/"
          url = url location
        }
        if (tolower(url) !~ /^https:\/\//) { print url; exit }
      }' "$temp/wget.log")"
    if [ -n "$insecure" ]; then
      rm -f "$2"
      fail "$1 redirected to $insecure, which isn't HTTPS"
    fi
  else
    fail "curl or wget is needed to download migrate-mongo"
  fi
}

echo "Downloading $download_url/$asset"
download "$download_url/$asset" "$temp/$asset" || fail "couldn't download $download_url/$asset"
download "$download_url/SHA256SUMS" "$temp/SHA256SUMS" || fail "couldn't download $download_url/SHA256SUMS"

expected="$(awk -v name="$asset" '$2 == name || $2 == "*" name { print $1 }' "$temp/SHA256SUMS")"
[ -n "$expected" ] || fail "$asset isn't listed in SHA256SUMS"
if command -v sha256sum >/dev/null 2>&1; then
  actual="$(sha256sum "$temp/$asset" | awk '{ print $1 }')"
elif command -v shasum >/dev/null 2>&1; then
  actual="$(shasum -a 256 "$temp/$asset" | awk '{ print $1 }')"
else
  fail "sha256sum or shasum is needed to verify the download"
fi
[ "$expected" = "$actual" ] || fail "checksum mismatch for $asset (expected $expected, got $actual)"

tar -xzf "$temp/$asset" -C "$temp" migrate-mongo
mkdir -p "$install_dir"
# Install via a temporary name so a running copy isn't overwritten in place.
cp "$temp/migrate-mongo" "$install_dir/.migrate-mongo.new"
chmod 755 "$install_dir/.migrate-mongo.new"
mv -f "$install_dir/.migrate-mongo.new" "$install_dir/migrate-mongo"

echo "Installed $("$install_dir/migrate-mongo" version) to $install_dir/migrate-mongo"
case ":${PATH:-}:" in
  *":$install_dir:"*) ;;
  *) echo "Add $install_dir to your PATH to run migrate-mongo, e.g. export PATH=\"$install_dir:\$PATH\"" ;;
esac
