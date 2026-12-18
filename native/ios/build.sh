#!/bin/sh
# Builds SubfayStoreKit.xcframework (device + simulator) from SubfayStoreKit.swift.
# Needs macOS with Xcode. Output: native/ios/build/SubfayStoreKit.xcframework
set -eu

HERE="$(cd "$(dirname "$0")" && pwd)"
OUT="$HERE/build"
NAME=SubfayStoreKit
MIN_IOS=15.0

rm -rf "$OUT"
mkdir -p "$OUT"

make_framework() {
  # $1 = sdk (iphoneos | iphonesimulator), $2.. = architectures
  sdk="$1"; shift
  sdk_path="$(xcrun --sdk "$sdk" --show-sdk-path)"
  fw="$OUT/$sdk/$NAME.framework"
  mkdir -p "$fw/Headers" "$fw/Modules"
  slices=""
  for arch in "$@"; do
    if [ "$sdk" = "iphonesimulator" ]; then target="$arch-apple-ios$MIN_IOS-simulator"; else target="$arch-apple-ios$MIN_IOS"; fi
    xcrun --sdk "$sdk" swiftc \
      -module-name "$NAME" \
      -target "$target" \
      -sdk "$sdk_path" \
      -swift-version 5 \
      -O -whole-module-optimization \
      -emit-library \
      -emit-objc-header -emit-objc-header-path "$fw/Headers/$NAME-Swift.h" \
      -Xlinker -install_name -Xlinker "@rpath/$NAME.framework/$NAME" \
      -o "$OUT/$sdk/$NAME-$arch" \
      "$HERE/$NAME.swift"
    slices="$slices $OUT/$sdk/$NAME-$arch"
  done
  # shellcheck disable=SC2086
  xcrun lipo -create $slices -output "$fw/$NAME"

  if [ "$sdk" = "iphonesimulator" ]; then platform=iPhoneSimulator; else platform=iPhoneOS; fi
  cat > "$fw/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleDevelopmentRegion</key><string>en</string>
  <key>CFBundleExecutable</key><string>$NAME</string>
  <key>CFBundleIdentifier</key><string>com.subfay.storekit</string>
  <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
  <key>CFBundleName</key><string>$NAME</string>
  <key>CFBundlePackageType</key><string>FMWK</string>
  <key>CFBundleShortVersionString</key><string>1.0</string>
  <key>CFBundleVersion</key><string>1</string>
  <key>CFBundleSupportedPlatforms</key><array><string>$platform</string></array>
  <key>MinimumOSVersion</key><string>$MIN_IOS</string>
</dict>
</plist>
PLIST
  cat > "$fw/Modules/module.modulemap" <<MAP
framework module $NAME {
  header "$NAME-Swift.h"
  export *
}
MAP
}

make_framework iphoneos arm64
make_framework iphonesimulator arm64 x86_64

xcodebuild -create-xcframework \
  -framework "$OUT/iphoneos/$NAME.framework" \
  -framework "$OUT/iphonesimulator/$NAME.framework" \
  -output "$OUT/$NAME.xcframework"

echo "Built $OUT/$NAME.xcframework"
