#!/bin/sh
# Uploads the dSYMs of an iOS build to duckpanel. The "Upload dSYMs to duckpanel" Run Script phase runs it as
#   upload-symbols.sh <duckpanel url> [folder]
# The folder defaults to $DWARF_DSYM_FOLDER_PATH. The token comes from DUCKPANEL_UPLOAD_TOKEN in the environment;
# DUCKPANEL_UPLOAD_SYMBOLS=false turns the upload off. It never fails the build: it always exits 0.
umask 077

case ${DUCKPANEL_UPLOAD_SYMBOLS:-} in [Ff][Aa][Ll][Ss][Ee]) exit 0 ;; esac

# Every line goes through redact so the token can never be printed. awk reads the token from its environment.
redact() {
    awk 'BEGIN { t = ENVIRON["DUCKPANEL_UPLOAD_TOKEN"] }
        { if (t != "") while ((i = index($0, t)) > 0) $0 = substr($0, 1, i - 1) "[redacted]" substr($0, i + length(t)); print }'
}
say() { printf 'duckpanel: %s\n' "$1" | redact; }

case ${DUCKPANEL_UPLOAD_TOKEN:-} in
*[![:space:]]*) ;;
*) unset DUCKPANEL_UPLOAD_TOKEN; say "no DUCKPANEL_UPLOAD_TOKEN; no symbols uploaded"; exit 0 ;;
esac
url=${1%/}
folder=${2:-${DWARF_DSYM_FOLDER_PATH:-}}
if [ -z "$url" ] || [ -z "$folder" ]; then
    say "no duckpanel URL or dSYM folder; no symbols uploaded"
    exit 0
fi

# The token reaches curl in a private header file, never on its command line.
temp=$(mktemp -d "${TMPDIR:-/tmp}/duckpanel.XXXXXX") || { say "symbol upload unavailable"; exit 0; }
trap 'rm -rf "$temp"' EXIT
trap 'exit 0' HUP INT TERM
auth=$temp/auth
printf 'Authorization: Bearer %s\n' "$DUCKPANEL_UPLOAD_TOKEN" > "$auth" || { say "symbol upload unavailable"; exit 0; }

# request <route> [file]: sets $status; the response is in $temp/body and its headers in $temp/headers.
# A file is sent gzip-compressed as a stream; Retry-After is honoured once, clamped to 0..60 s.
request() {
    attempt=0
    while :; do
        : > "$temp/body"
        if [ -n "${2:-}" ]; then
            status=$(gzip -c "$2" | curl -q -sS --connect-timeout 30 --max-time 1800 -o "$temp/body" \
                -D "$temp/headers" -w '%{http_code}' -H "@$auth" -H 'Content-Encoding: gzip' \
                -H 'Content-Type: application/octet-stream' -H 'Expect:' -T - "$url/v1/$1" 2>/dev/null)
        else
            status=$(curl -q -sS --connect-timeout 30 --max-time 1800 -o "$temp/body" -D "$temp/headers" \
                -w '%{http_code}' -H "@$auth" "$url/v1/$1" 2>/dev/null)
        fi
        [ "$status" = 429 ] && [ $attempt = 0 ] || return 0
        attempt=1
        wait=$(sed -n 's/^[Rr][Ee][Tt][Rr][Yy]-[Aa][Ff][Tt][Ee][Rr]:[[:space:]]*\([0-9][0-9]*\).*/\1/p' "$temp/headers" | head -n 1)
        [ -n "$wait" ] || wait=1
        [ ${#wait} -le 2 ] && [ "$wait" -le 60 ] || wait=60
        sleep "$wait"
    done
}

# The server's reason: one line, the token redacted in the whole body before it is cut to 200 characters.
reason() {
    tr '\r\n' '  ' < "$temp/body" | redact | cut -c 1-200
}

# Logs a failed request. 401, 409 and 503 end the run; other statuses skip the file.
failed() {
    if [ -z "$status" ]; then
        say "curl unavailable; no symbols uploaded"
        exit 0
    fi
    if [ "$status" = 000 ]; then
        say "cannot reach $url; no symbols uploaded"
        exit 0
    fi
    say "$label HTTP $status $(reason)"
    case $status in 401 | 409 | 503) exit 0 ;; esac
}

# upload <fingerprint> <encoded name> <optional debug id> <file>
upload() {
    request "symbols/check?fingerprint=$1${3:+&debug_id=$3}"
    if [ "$status" = 200 ]; then
        say "$label already there ($(sed -n 's/.*"state"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$temp/body" | head -n 1))"
        return
    fi
    if [ "$status" != 404 ]; then
        failed
        return
    fi
    request "symbols?name=$2&fingerprint=$hash${3:+&debug_id=$3}" "$4"
    case $status in
    200 | 202) say "uploaded $label" ;;
    *) failed ;;
    esac
}

found=0
for file in "$folder"/*.dSYM/Contents/Resources/DWARF/*; do
    [ -f "$file" ] || continue
    found=1
    name=${file##*/}
    size=$(wc -c < "$file" | tr -d ' ')
    label="$name ($(awk -v s="$size" 'BEGIN { printf "%.3f", s / 1000000 }') MB)"
    if [ "$size" -gt 2147483648 ]; then
        say "$label exceeds 2 GiB, skipped"
        continue
    fi
    hash=$(shasum -a 256 "$file" | cut -d ' ' -f 1)
    encoded=$(printf %s "$name" | od -An -tx1 -v | tr -d ' \n' | sed 's/../%&/g')
    upload "$hash" "$encoded" "" "$file"
done
[ $found = 1 ] || say "no dSYMs in $folder"

case ${DUCKPANEL_UPLOAD_LINE_MAP:-} in [Ff][Aa][Ll][Ss][Ee]) exit 0 ;; esac
framework="$folder/UnityFramework.framework.dSYM"
[ -d "$framework" ] || exit 0
map="$(dirname "$0")/../Il2CppOutputProject/Source/il2cppOutput/Symbols/LineNumberMappings.json"
if [ ! -f "$map" ]; then
    say "no IL2CPP line map in the Xcode project; C# lines will be missing"
    exit 0
fi

hash=$(shasum -a 256 "$map" 2>/dev/null | cut -d ' ' -f 1)
marker="$(dirname "$0")/line-map.sha256"
if [ -z "$hash" ] || [ ! -f "$marker" ] || [ "$(cat "$marker" 2>/dev/null)" != "$hash" ]; then
    say "line map is from an earlier Unity build; not uploaded"
    exit 0
fi
# UUID: XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX (architecture) path
xcrun dwarfdump --uuid "$framework" 2>/dev/null |
    awk '$1 == "UUID:" { print tolower($2) }' |
    grep -E '^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$' > "$temp/ids"
while IFS= read -r id; do
    label="LineNumberMappings.json ($id)"
    upload "$hash" LineNumberMappings.json "$id" "$map"
done < "$temp/ids"
exit 0
