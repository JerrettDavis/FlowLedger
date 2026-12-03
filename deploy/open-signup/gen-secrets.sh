#!/bin/sh
# Creates the secret FILES docker-compose.open-signup.yml mounts under /run/secrets (issue #311). Never overwrites an existing file's content, so it is
# safe to re-run (it re-applies the permissions). Usage: deploy/open-signup/gen-secrets.sh [directory]   (default ./secrets, or $FLOWLEDGER_SECRETS_DIR)
#
#   directory_key   TenantProtection:DirectoryKeyFile  base64 of 32 random bytes (HMAC key of the tenant directory; BACK IT UP, losing it loses the lookups)
#   tenant_kek      TenantEncryption:KekFile           base64 of 32 random bytes (key-encryption key of the per-tenant data keys; BACK IT UP)
#   smtp_password   Email:Smtp:PasswordFile            left EMPTY: put the SMTP password in it (or leave empty for an unauthenticated relay)
#   captcha_secret  Signup:Captcha:SecretKeyFile       left EMPTY: put the Cloudflare Turnstile secret in it when Signup__Captcha__Provider=turnstile
#
# Permissions: the directory is 0700 and every file 0640 owned by the operator with the GROUP of the container user (APP_UID/GID 1654 in the FlowLedger
# images, override with FLOWLEDGER_APP_GID). Nothing is world-readable: the container reads the bind-mounted file through its group, the operator keeps
# read/write for backups. Changing a file's group needs root, so this runs `sudo -n chgrp` when it is not root; if that is not possible the files stay
# 0600 (still private) and the script says exactly what to run, because the containers cannot read them until the group is set.
set -eu
umask 077
dir="${1:-${FLOWLEDGER_SECRETS_DIR:-./secrets}}"
gid="${FLOWLEDGER_APP_GID:-1654}"
mkdir -p "$dir"
chmod 0700 "$dir"

make_secret() { # name, shell command that prints the content
  if [ -e "$dir/$1" ]; then
    echo "keep   $dir/$1"
  else
    sh -c "$2" > "$dir/$1"
    echo "create $dir/$1"
  fi
}

make_secret directory_key 'openssl rand -base64 32'
make_secret tenant_kek 'openssl rand -base64 32'
make_secret smtp_password ':'
make_secret captcha_secret ':'

grouped=true
for name in directory_key tenant_kek smtp_password captcha_secret; do
  chmod 0600 "$dir/$name"
  if chgrp "$gid" "$dir/$name" 2>/dev/null || sudo -n chgrp "$gid" "$dir/$name" 2>/dev/null; then
    chmod 0640 "$dir/$name"
  else
    grouped=false
  fi
done

if [ "$grouped" = true ]; then
  echo "Done: $dir is 0700, files are 0640 with group $gid (nothing is world-readable)."
else
  echo "Files are 0600 and the containers cannot read them yet. Run once:  sudo chgrp $gid $dir/* && chmod 0640 $dir/*" >&2
fi
echo "Back up directory_key and tenant_kek together with the database; losing either makes the protected data unreadable."
