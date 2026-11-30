#!/usr/bin/env bash
set -euo pipefail

CHANNEL="${1:-10.0}"
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
INSTALL_DIR="${REPO_ROOT}/.dotnet"
SCRIPT_PATH="${REPO_ROOT}/dotnet-install.sh"

cleanup() {
  rm -f "${SCRIPT_PATH}"
}
trap cleanup EXIT

curl -fsSL https://dot.net/v1/dotnet-install.sh -o "${SCRIPT_PATH}"
chmod +x "${SCRIPT_PATH}"
"${SCRIPT_PATH}" --channel "${CHANNEL}" --install-dir "${INSTALL_DIR}" --no-path
echo "Installed .NET SDK into ${INSTALL_DIR}"
