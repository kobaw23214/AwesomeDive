#!/bin/sh
set -eu
cd "$(dirname "$0")"
target="${CARGO_TARGET_DIR:-target}"
cargo build --locked --target wasm32-unknown-unknown --release
wasm-bindgen --target web --no-typescript --out-dir public/generated --out-name interface "$target/wasm32-unknown-unknown/release/awesomedive_ui.wasm"
npm ci --no-audit --no-fund
npm run check
npm run test
npm run build
