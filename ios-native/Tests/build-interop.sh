#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/../.."
out="$PWD/ios-native/build/interop"
mkdir -p "$out"
xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library -emit-module -emit-library -static \
    -module-name ClipboardSyncCore mac-native/Sources/ClipboardSyncCore/*.swift \
    -emit-module-path "$out/ClipboardSyncCore.swiftmodule" -o "$out/libClipboardSyncCore.a"
xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library -I "$out" -L "$out" -lClipboardSyncCore \
    ios-native/Shared/MobileHub.swift ios-native/Tests/Interop.swift -o "$out/Interop"
