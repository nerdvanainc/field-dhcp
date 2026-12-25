#!/usr/bin/env bash
# Builds one release package under dist/ (ignored by git).
#   bash packaging/make_release.sh <version> <rid> [--force]
#   rid: win-x64 | linux-x64 | linux-arm64
# Runs from Git Bash on Windows or from bash on Linux.
# Existing output is never removed unless --force is given.
set -euo pipefail

usage="Usage: bash packaging/make_release.sh <version> <win-x64|linux-x64|linux-arm64> [--force]"
version="${1:?$usage}"
rid="${2:?$usage}"
force="${3:-}"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "Version must look like 1.2.3: $version" >&2; exit 1; }
case "$rid" in
  win-x64) exe=SimpleDhcp.exe; ext=zip; natives=(av_libglesv2.dll libHarfBuzzSharp.dll libSkiaSharp.dll) ;;
  linux-x64|linux-arm64) exe=SimpleDhcp; ext=tar.gz; natives=(libHarfBuzzSharp.so libSkiaSharp.so) ;;
  *) echo "Unknown rid: $rid" >&2; exit 1 ;;
esac
[ -z "$force" ] || [ "$force" = --force ] || { echo "$usage" >&2; exit 1; }

cd "$(dirname "$0")/.."

on_windows=0
case "$(uname -s)" in MINGW*|MSYS*|CYGWIN*) on_windows=1 ;; esac
# Fail before the long publish step if the archive cannot be written
if [ "$rid" = win-x64 ] && [ "$on_windows" = 0 ] && ! command -v zip >/dev/null; then
  echo "The zip command is needed to build $rid on this system" >&2
  exit 1
fi

name="SimpleDhcp-$version-$rid"
work="dist/work-$name"
archive="dist/$name.$ext"
publish="$work/publish"
stage="$work/$name"

existing=()
for p in "$work" "$archive" "$archive.sha256"; do
  [ -e "$p" ] && existing+=("$p")
done
if [ "${#existing[@]}" -gt 0 ]; then
  if [ "$force" != --force ]; then
    echo "Output already exists. Move it away or run again with --force:" >&2
    printf '  %s\n' "${existing[@]}" >&2
    exit 1
  fi
  echo "Removing previous output:"
  printf '  %s\n' "${existing[@]}"
  rm -rf -- "${existing[@]}"
fi
mkdir -p "$publish" "$stage"

# Only managed code goes into the executable. Native libraries stay next to it: extracting them
# to a temporary folder would let another program plant a DLL in the elevated process.
# Trimming stays off
dotnet publish src/SimpleDhcp.App -c Release -r "$rid" --self-contained true -o "$publish" \
  -p:Version="$version" -p:PublishSingleFile=true -p:PublishTrimmed=false \
  -p:IncludeNativeLibrariesForSelfExtract=false -p:IncludeAllContentForSelfExtract=false \
  -p:EnableCompressionInSingleFile=true \
  -p:DebugType=none -p:DebugSymbols=false

# Native packages drop debug symbols next to the output
rm -f -- "$publish"/*.pdb

# A new or missing file means the package list above is wrong
produced="$(ls -A "$publish" | LC_ALL=C sort)"
expected="$(printf '%s\n' "$exe" "${natives[@]}" | LC_ALL=C sort)"
[ "$produced" = "$expected" ] || { echo "Unexpected publish output:" >&2; echo "$produced" >&2; exit 1; }

cp "$publish"/* "$stage/"
cp -r NOTICE.md NOTICE.en.md THIRD_PARTY_NOTICES.md licenses "$stage/"
if [ -f LICENSE ]; then
  cp LICENSE "$stage/"
else
  echo "WARNING: there is no LICENSE file in the repository, so the package has none" >&2
fi

if [ "$rid" = win-x64 ]; then
  if [ "$on_windows" = 1 ]; then
    # bsdtar ships with Windows 10 and later and writes zip files
    (cd "$work" && "$(cygpath -u "$SYSTEMROOT")/System32/tar.exe" -a -cf "../$name.zip" "$name")
  else
    (cd "$work" && zip -q -r "../$name.zip" "$name")
  fi
else
  chmod +x "$stage/$exe"
  # Do not record the builder's user name in the archive
  opts=(--owner=0 --group=0 --numeric-owner)
  # Windows file systems have no execute bit, so a package built there would not start on Linux
  [ "$on_windows" = 1 ] && opts+=(--mode=a+rx)
  tar "${opts[@]}" -czf "$archive" -C "$work" "$name"
fi

(cd dist && sha256sum "$name.$ext" > "$name.$ext.sha256")
echo "Created $archive"
echo "Created $archive.sha256"
cat "$archive.sha256"
