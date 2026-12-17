#!/usr/bin/env bash
# Empaqueta el simulador en dist/ con la versión indicada. Lo llama
# semantic-release (paso "prepare") con ${nextRelease.version}.
set -euo pipefail

VERSION="${1:?uso: package.sh <semver>}"
VERSION="${VERSION#v}"
NAME="mcxn947-visual-sim-v${VERSION}"

cd "$(dirname "${BASH_SOURCE[0]}")/.."
rm -rf dist
mkdir -p "dist/${NAME}"
cp -r renode panel README.md "dist/${NAME}/"
echo "$VERSION" > "dist/${NAME}/VERSION"
find dist -name __pycache__ -prune -exec rm -rf {} +
tar -czf "dist/${NAME}.tar.gz" -C dist "$NAME"
rm -rf "dist/${NAME:?}"
ls -l dist
