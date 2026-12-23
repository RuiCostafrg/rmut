#!/usr/bin/env bash
# Run from the repository root with pdd-kit 0.0.14 on PATH.
set -euo pipefail

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
[[ $(pdd-kit --version) == 'pdd-kit 0.0.14' ]] || { echo 'Expected pdd-kit 0.0.14' >&2; exit 1; }
# Build the engine with the project's own Rust before switching to Verus's.
cargo build --locked --manifest-path src/Rmut.Native/Cargo.toml --target-dir "$work/target"

# The installer checks the archive SHA-256 pins shipped with this kit.
pdd-kit tool verus install
case $(uname -m) in
  x86_64) arch=x86 ;;
  aarch64) arch=arm64 ;;
  *) echo 'Use Linux x86_64 or aarch64.' >&2; exit 1 ;;
esac
tools=${PDD_KIT_TOOLS_HOME:-$HOME/.pdd-kit/tools}
bundle="$tools/verus/0.2026.11.29.f823b28/.verus/verus-$arch-linux"
# PRoot redirects hard links through /.l2s, breaking sibling lookup in Verus.
if [[ -d /.l2s ]]; then
  cp -R "$bundle" "$work/verus"
  bundle="$work/verus"
fi

python3 -B verification/extract.py > "$work/gate.rs"
RUSTUP_HOME="$tools/rust/1.100.0/rustup" RUSTUP_TOOLCHAIN=1.100.0 \
  PATH="$tools/rust/1.100.0/bin:$PATH" "$bundle/verus" --crate-type lib "$work/gate.rs" | tee "$work/verdict"
grep -Fxq 'verification results:: 5 verified, 0 errors' "$work/verdict"

python3 -B verification/replay.py "$work/target/debug/rmut-native"
