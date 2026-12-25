#!/bin/sh
# Rebuilds loadguard.bin, the block the launcher embeds. Needs gcc-mingw-w64-i686.
set -e
cd "$(dirname "$0")"
out="${1:-../../MiniLauncher/Assets/loadguard.bin}"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
i686-w64-mingw32-gcc -c -Os -Wall -Werror -ffreestanding -fno-jump-tables -fno-toplevel-reorder -fno-ident \
    -fno-asynchronous-unwind-tables -fno-stack-protector -fno-tree-loop-distribute-patterns -march=i686 -mno-sse \
    -o "$tmp/loadguard.o" loadguard.c
if i686-w64-mingw32-objdump -r "$tmp/loadguard.o" | grep -q R_386; then
    echo "loadguard.c needs relocations; it must not use globals, literals or library calls" >&2
    exit 1
fi
i686-w64-mingw32-objcopy -O binary -j .text "$tmp/loadguard.o" "$out"
