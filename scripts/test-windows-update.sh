#!/bin/sh
# Run in WSL against the actual Windows release ZIP. No live installation or signing key is used.
set -eu
cd "$(dirname "$0")/.."
version=$(sed -n 's:.*<Version>\([0-9.]*\)</Version>.*:\1:p' MusicWidget.csproj)
package="dist/MusicWidget-portable-$version-win-x64.zip"
[ -f "$package" ] || { echo 'Build the self-contained portable ZIP first.' >&2; exit 1; }
mkdir -p artifacts
work=$(mktemp -d artifacts/update-check.XXXXXXXX)
keys=$(mktemp -d)
trap 'rm -rf -- "$work" "$keys"' EXIT
ssh-keygen -q -t ed25519 -N '' -f "$keys/test"
cp "$keys/test.pub" "$work/key.pub"
cp "$package" "$work/release.zip"
python3 - "$work" <<'PY'
import sys
from pathlib import Path
from zipfile import ZipFile
root = Path(sys.argv[1])
previous = Path('dist/MusicWidget-portable-1.6.0-win-x64.zip')
if previous.exists():
    with ZipFile(previous) as old:
        (root / 'previous.dll').write_bytes(old.read('MusicWidget.dll'))
with ZipFile(root / 'release.zip') as release:
    for name in ('unsafe', 'broken'):
        directory = root / name
        directory.mkdir()
        with ZipFile(directory / 'release.zip', 'w') as bad:
            if name == 'unsafe':
                bad.writestr('../escaped.txt', 'must not escape')
            bad.writestr('MusicWidget.dll', release.read('MusicWidget.dll'))
            bad.writestr('MusicWidget.exe', b'not an executable')
PY
for fixture in "$work" "$work/unsafe" "$work/broken"; do
    python3 scripts/sign-windows-update.py FixtureReleaseDriveFile_170 --key "$keys/test" --package "$fixture/release.zip"
done
dotnet.exe run --project tests/MusicWidget.Regression.csproj -c Release -- --suite Updates --fixture "$(wslpath -w "$(realpath "$work")")" --snapshots 'artifacts\qa-1.7.0' "$@"
