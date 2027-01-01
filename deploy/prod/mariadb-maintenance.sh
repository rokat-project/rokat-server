#!/usr/bin/env bash
# Dump or restore the application database over an authenticated local socket.
set -euo pipefail
umask 077
[[ $# == 1 && ( $1 == dump || $1 == restore ) ]] || exit 2
[[ ${MARIADB_DATABASE:-} =~ ^[A-Za-z0-9_]+$ ]] || exit 2
[[ -s ${MARIADB_ROOT_PASSWORD_FILE:-} ]] || exit 1
password=$(cat -- "$MARIADB_ROOT_PASSWORD_FILE")
password=${password%$'\r'}
# Option files cannot represent embedded newlines without changing the secret.
[[ -n $password && $password != *$'\n'* && $password != *$'\r'* ]] || exit 1
password=${password//\\/\\\\}
password=${password//\"/\\\"}
options=$(mktemp /run/rokat/maintenance.XXXXXX)
trap 'rm -f -- "$options"' EXIT
printf '[client]\nuser=root\npassword="%s"\nprotocol=socket\n' "$password" > "$options"
unset password
case "$1" in
  dump)
    mariadb-dump --defaults-extra-file="$options" --single-transaction \
      --quick --skip-lock-tables --hex-blob --routines --events \
      --databases "$MARIADB_DATABASE"
    ;;
  restore)
    mariadb --defaults-extra-file="$options" --binary-mode
    ;;
esac
