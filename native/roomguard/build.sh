#!/bin/sh
# Rebuilds roomguard.bin, the block the launcher embeds. Needs gcc-mingw-w64-i686.
set -e
cd "$(dirname "$0")"
out="${1:-../../MiniLauncher/Assets/roomguard.bin}"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
i686-w64-mingw32-gcc -c -Os -Wall -Werror -ffreestanding -fno-jump-tables -fno-toplevel-reorder -fno-ident \
    -fno-asynchronous-unwind-tables -fno-stack-protector -fno-tree-loop-distribute-patterns -march=i686 -mno-sse \
    -o "$tmp/roomguard.o" roomguard.c
if i686-w64-mingw32-objdump -r "$tmp/roomguard.o" | grep -q R_386; then
    echo "roomguard.c needs relocations; it must not use globals, literals or library calls" >&2
    exit 1
fi
i686-w64-mingw32-objcopy -O binary -j .text "$tmp/roomguard.o" "$out"
