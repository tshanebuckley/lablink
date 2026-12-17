#!/bin/sh
# Build the core and put it where the wrappers look for it. Needs Rust (https://rustup.rs).
#   ./build.sh            this machine
#   ./build.sh android    also the phone's libraries (needs: cargo install cargo-ndk; an Android NDK;
#                         rustup target add aarch64-linux-android x86_64-linux-android)
set -e
cd "$(dirname "$0")/core"
cargo test
cargo build --release
for f in target/release/liblablink.so target/release/liblablink.dylib target/release/lablink.dll; do
  [ -f "$f" ] && cp "$f" ../bindings/python/lablink/
done
if [ "$1" = "android" ]; then
  cargo ndk -t arm64-v8a -t x86_64 --platform 26 -o ../android build --release
  for pair in arm64-v8a:android-arm64 x86_64:android-x64; do
    d="../bindings/dotnet/LabLink/natives/${pair#*:}/native"; mkdir -p "$d"; cp "../android/${pair%%:*}/liblablink.so" "$d/"
  done
fi
echo "built."
