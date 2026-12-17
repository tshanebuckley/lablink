# Build the core on Windows and put it where the wrappers look for it. Needs Rust (https://rustup.rs).
#   .\build.ps1            this PC
#   .\build.ps1 android    also the phone's libraries (needs: cargo install cargo-ndk; an Android NDK;
#                          rustup target add aarch64-linux-android x86_64-linux-android)
$ErrorActionPreference = "Stop"
Push-Location "$PSScriptRoot\core"
try {
    cargo test; if ($LASTEXITCODE) { throw "the core's tests failed" }
    cargo build --release; if ($LASTEXITCODE) { throw "the core did not build" }
    Copy-Item target\release\lablink_core.dll ..\bindings\python\lablink\ -Force
    if ($args[0] -eq "android") {
        cargo ndk -t arm64-v8a -t x86_64 --platform 26 -o ..\android build --release
        if ($LASTEXITCODE) { throw "the Android libraries did not build" }
        foreach ($pair in @(@('arm64-v8a', 'android-arm64'), @('x86_64', 'android-x64'))) {
            $d = "..\bindings\dotnet\LabLink\natives\$($pair[1])\native"
            New-Item -ItemType Directory -Force $d | Out-Null
            Copy-Item "..\android\$($pair[0])\liblablink_core.so" $d -Force
        }
    }
    "built."
} finally { Pop-Location }
