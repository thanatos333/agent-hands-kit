#!/bin/bash
# create-signing-identity.sh [NAME]
# Creates a self-signed code-signing certificate + key in the login keychain (once per Mac).
# Signing every build with this identity keeps the code signature's designated requirement
# (identifier + certificate) the same, so the Accessibility / Screen Recording grants survive
# rebuilds. An ad-hoc signature (codesign -s -) is tied to the cdhash and changes on every build.
# No Apple Developer Program needed; nothing is notarized. Keychain prompts may appear.
set -euo pipefail
NAME="${1:-AHK Desktop Agent Local}"
if security find-identity -p codesigning 2>/dev/null | grep -q "\"$NAME\""; then
  echo "identity \"$NAME\" already exists"; security find-identity -p codesigning | grep "\"$NAME\""; exit 0
fi
TMP="$(mktemp -d)"; trap 'rm -rf "$TMP"' EXIT
cat > "$TMP/cert.cnf" <<EOF
[ req ]
distinguished_name = dn
x509_extensions = ext
prompt = no
[ dn ]
CN = $NAME
[ ext ]
basicConstraints = critical,CA:false
keyUsage = critical,digitalSignature
extendedKeyUsage = critical,codeSigning
EOF
/usr/bin/openssl req -new -x509 -newkey rsa:2048 -nodes -days 3650 -config "$TMP/cert.cnf" -keyout "$TMP/key.pem" -out "$TMP/cert.pem"
PASS="ahk-$(date +%s)"
# -legacy is needed by OpenSSL 3 for a p12 that `security` can read; LibreSSL (macOS /usr/bin/openssl) ignores it
/usr/bin/openssl pkcs12 -export -inkey "$TMP/key.pem" -in "$TMP/cert.pem" -name "$NAME" -out "$TMP/id.p12" -passout "pass:$PASS" 2>/dev/null \
  || /usr/bin/openssl pkcs12 -export -legacy -inkey "$TMP/key.pem" -in "$TMP/cert.pem" -name "$NAME" -out "$TMP/id.p12" -passout "pass:$PASS"
KC="$HOME/Library/Keychains/login.keychain-db"
security import "$TMP/id.p12" -k "$KC" -P "$PASS" -T /usr/bin/codesign
# Trust it for code signing (asks for your login password once).
security add-trusted-cert -r trustRoot -p codeSign -k "$KC" "$TMP/cert.pem" || echo "note: trust step skipped; codesign may still work with an untrusted self-signed identity"
security find-identity -p codesigning | grep "\"$NAME\"" || { echo "identity not found after import"; exit 1; }
echo "ok: sign with scripts/sign.sh (identity \"$NAME\")"
