#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

required_version="10.0.100"
while IFS='=' read -r key value; do
  key="${key//$'\r'/}"
  value="${value//$'\r'/}"
  if [ "$key" = "DOTNET_VERSION" ] && [ -n "$value" ]; then
    required_version="$value"
  fi
done < "$SCRIPT_DIR/build.config"

version_ge() {
  # True when $1 >= $2, using version sort.
  [ "$(printf '%s\n%s\n' "$2" "$1" | sort -V | head -n1)" = "$2" ]
}

dotnet_version="$(dotnet --version 2>/dev/null | head -n1 || true)"
if [ -z "$dotnet_version" ] || ! version_ge "$dotnet_version" "$required_version"; then
  echo "Installing .NET SDK $required_version into $SCRIPT_DIR/.dotnet ..."
  install_dir="$SCRIPT_DIR/.dotnet"
  mkdir -p "$install_dir"
  installer="$install_dir/dotnet-install.sh"
  if [ ! -f "$installer" ]; then
    curl --proto '=https' --tlsv1.2 -Lsfo "$installer" https://dot.net/v1/dotnet-install.sh
  fi
  bash "$installer" --version "$required_version" --install-dir "$install_dir" --no-path
  export DOTNET_ROOT="$install_dir"
  export PATH="$install_dir:$PATH"
fi

export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

dotnet tool restore
dotnet tool run dotnet-cake -- ./build.cake --bootstrap
dotnet tool run dotnet-cake -- ./build.cake "$@"
