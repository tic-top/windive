#!/bin/sh
echo "start $(date +%s)" >> "$0.trace"
while IFS= read -r line; do
  case "$line" in *'"id"'*) ;; *) continue ;; esac
  printf '%s\n' "$line" >> "$0.log"
  id=$(printf '%s' "$line" | sed -E 's/.*"id":([0-9]+).*/\1/')
  count=$(wc -l < "$0.log" | tr -d ' ')
  sed -n "${count}p" "$0.replies" | sed "s/ID/$id/" | tr '|' '\n'
  echo "reply $count $(date +%s)" >> "$0.trace"
done
