#!/bin/sh
# The skill source gate (F6, design r2 §12.6 and §13.4 item 6). MudMaps.AgentText embeds every file under skills/
# at build time, and that embed is the only read of a skill source: the zip, its checksum and what /skills serves are
# all that one byte array. MSBuild follows links when it embeds, so this runs first and refuses a tree that holds
# anything but plain directories and regular files: no link at any depth (the root included) and no fifo, socket or
# device. The size, name and checksum bounds are checked again at run time on the embedded bytes.
# Usage: check-sources.sh <skills root>. Exit 0 clean, 2 the root is not a plain directory, 3 a link or other file.
set -eu
root=${1:?usage: check-sources.sh <skills root>}
if [ -L "$root" ] || [ ! -d "$root" ]; then
  echo "check-sources: $root is not a plain directory" >&2
  exit 2
fi
bad=$(find "$root" -mindepth 1 \( -type l -o \( ! -type f ! -type d \) \) -print)
if [ -n "$bad" ]; then
  echo "check-sources: skill sources must be plain directories and regular files; refused:" >&2
  printf '%s\n' "$bad" >&2
  exit 3
fi
