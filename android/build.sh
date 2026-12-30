#!/bin/bash
# Builds the signed APK on Ubuntu/Debian. Needs: apt install openjdk-21-jdk aapt apksigner zipalign dalvik-exchange android-sdk-platform-23
# Usage: KEYSTORE=/path/to/key.jks KEYPASS_FILE=/path/to/password.txt ./build.sh     (never commit the key or its password)
set -euo pipefail
cd "$(dirname "$0")"
SDK=${ANDROID_JAR:-/usr/lib/android-sdk/platforms/android-23/android.jar}
OUT=../dist/android; rm -rf "$OUT"; mkdir -p "$OUT/gen" "$OUT/classes"
aapt package -f -m -J "$OUT/gen" -M AndroidManifest.xml -S res -A assets -I "$SDK" -0 arsc -F "$OUT/app.apk"
javac -nowarn -source 8 -target 8 -bootclasspath "$SDK" -d "$OUT/classes" $(find src "$OUT/gen" -name '*.java')
dalvik-exchange --dex --min-sdk-version=23 --output="$OUT/classes.dex" "$OUT/classes"
(cd "$OUT" && aapt add app.apk classes.dex >/dev/null)
zipalign -f 4 "$OUT/app.apk" "$OUT/aligned.apk"
apksigner sign --ks "$KEYSTORE" --ks-pass "file:$KEYPASS_FILE" --out "$OUT/DesyncKiller.apk" "$OUT/aligned.apk"
echo "Built dist/android/DesyncKiller.apk"
