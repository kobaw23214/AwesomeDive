#!/bin/sh
# Run on a build host with MinGW-w64, Rust/wasm-bindgen, Node, Python and .NET 10.
set -eu
cd "$(dirname "$0")"
root="$PWD"
if test -d "$root/windows-client";then pogo="$root";else pogo="$root/../pogo";fi
out="$1"
mkdir -p "$out"
out=$(cd "$out" && pwd)
stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
export CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$root/target}"
target=x86_64-pc-windows-gnu
bin="$CARGO_TARGET_DIR/$target/release"

# Avoid embedding the build machine's account and checkout in Rust panic
# locations. CARGO_ENCODED_RUSTFLAGS also handles paths containing spaces.
sep=$(printf '\037')
remap() {
  CARGO_ENCODED_RUSTFLAGS="${CARGO_ENCODED_RUSTFLAGS:+$CARGO_ENCODED_RUSTFLAGS$sep}--remap-path-prefix=$1=$2"
}
if [ -z "${CARGO_ENCODED_RUSTFLAGS:-}" ] && [ -n "${RUSTFLAGS:-}" ]; then
  CARGO_ENCODED_RUSTFLAGS=$(printf '%s' "$RUSTFLAGS" | tr ' ' "$sep")
fi
remap "$HOME" /build
remap "${CARGO_HOME:-$HOME/.cargo}" /cargo
remap "$root" /src
remap "$CARGO_TARGET_DIR" /target
export CARGO_ENCODED_RUSTFLAGS
mkdir -p "$stage/worker/dive-asr"
if test -n "${AWESOMEDIVE_ASR_DIR:-}";then
  cp -R "$AWESOMEDIVE_ASR_DIR/v2.0.4" "$stage/worker/dive-asr/"
fi
python3 "$pogo/scripts/dive-asr.py" "$stage/worker/dive-asr"
cp host/check.wav "$stage/worker/dive-asr/"
sh ui/build.sh
for crate in engine voice host; do
 (cd "$crate"; cargo test --locked)
done
(cd voice; cargo build --locked --release --target "$target")
(cd host; cargo build --locked --release --target "$target")
cp "$bin/PogoDive.exe" "$bin/PogoConnect.exe" "$bin/WebView2Loader.dll" "$stage/"
cp "$bin/awesomedive-voice.exe" "$stage/worker"
cp host/icons/icon.ico "$stage/PogoDive.ico"
dotnet publish "$pogo/windows-client/Pogo.WindowsClient.csproj" -c Release -r win-x64 --self-contained true -p:AwesomeDiveHost="$stage/PogoDive.exe" -p:DebugType=None -p:DebugSymbols=false "-p:PathMap=$root=/src" -o "$stage/worker"
sh "$pogo/connect/native-desktop/build.sh" "$stage/worker"
python3 package.py "$stage" "$out"
