#!/bin/sh
# Creates the secret FILES docker-compose.open-signup.yml mounts under /run/secrets (issue #311). Never overwrites an existing file, so it is safe to
# re-run. Usage: deploy/open-signup/gen-secrets.sh [directory]   (default ./secrets, or $FLOWLEDGER_SECRETS_DIR)
#
#   directory_key   TenantProtection:DirectoryKeyFile  base64 of 32 random bytes (HMAC key of the tenant directory; BACK IT UP, losing it loses the lookups)
#   tenant_kek      TenantEncryption:KekFile           base64 of 32 random bytes (key-encryption key of the per-tenant data keys; BACK IT UP)
#   smtp_password   Email:Smtp:PasswordFile            left EMPTY: put the SMTP password in it (or leave empty for an unauthenticated relay)
#   captcha_secret  Signup:Captcha:SecretKeyFile       left EMPTY: put the Cloudflare Turnstile secret in it when Signup__Captcha__Provider=turnstile
set -eu
dir="${1:-${FLOWLEDGER_SECRETS_DIR:-./secrets}}"
mkdir -p "$dir"
umask 077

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

# The containers run as a non-root user and read these through a bind mount, so the files must be readable by "other" on the host.
# The directory stays 0700-style private to the operator by being outside any shared path; keep it out of git (./secrets is ignored).
chmod 0644 "$dir/directory_key" "$dir/tenant_kek" "$dir/smtp_password" "$dir/captcha_secret"
echo "Done. Back up directory_key and tenant_kek together with the database; losing either makes the protected data unreadable."
