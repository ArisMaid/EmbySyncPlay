#!/bin/sh
set -eu

EXT_FILE="/system/dashboard-ui/ext.js"
LOADER_NAME="${1:-syncplay-loader-1.5.10}"
MODULE="extmod.push(\"${LOADER_NAME}\");"

if ! grep -Fq "$MODULE" "$EXT_FILE"; then
    sed -i "1a $MODULE" "$EXT_FILE"
fi
