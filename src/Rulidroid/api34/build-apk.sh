#!/usr/bin/env bash
# Compatibility entry point for older checkouts and local scripts.
set -euo pipefail
exec bash "$(dirname "$0")/../apps/build.sh" "$@"
