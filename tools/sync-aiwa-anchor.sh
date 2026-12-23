#!/usr/bin/env bash
# Copy aiwa's アンカー算出 / スリーブ算出 engine (pdf.js + anchor.js) into FastDesk, unchanged.
# The counting rules live in aiwa (web/anchor/anchor.js); run this after they change there.
#   tools/sync-aiwa-anchor.sh [path to aiwa]   (default: ../aiwa)
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
aiwa="${1:-$here/../aiwa}"
src="$aiwa/web/anchor"
dst="$here/ui/FastDesk.UI/Assets/anchor/engine"
[ -f "$src/anchor.js" ] || { echo "not found: $src/anchor.js" >&2; exit 1; }
rm -rf "$dst"
mkdir -p "$dst"
cp -r "$src/anchor.js" "$src/jww.js" "$src/dxf.js" "$src/pdf.min.js" "$src/pdf.worker.min.js" "$src/cmaps" "$src/LICENSE-pdfjs.txt" "$dst/"
rev="$(git -C "$aiwa" log -1 --format='%h %cs' -- web/anchor 2>/dev/null || echo unknown)"
echo "$rev" > "$dst/AIWA_REVISION"
echo "copied aiwa web/anchor ($rev) → $dst"
