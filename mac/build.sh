#!/usr/bin/env bash
# Construit AV1 Encod pour macOS (aucune installation de .NET nécessaire pour l'utiliser) :
#   ./mac/build.sh                → dist/mac/AV1Encod-mac-arm64.dmg (Apple Silicon) et AV1Encod-mac-x64.dmg (Intel)
#   ./mac/build.sh 1.7.0          → version précise (comme le tag v1.7.0)
#   ./mac/build.sh 1.7.0 arm64    → une seule architecture
#
# Signature : sans réglage, l'appli est signée « ad hoc » (macOS demande alors une confirmation au premier lancement :
# Réglages Système → Confidentialité et sécurité → « Ouvrir quand même »). Avec un certificat Apple Developer ID :
#   MAC_SIGN_IDENTITY="Developer ID Application: Nom (TEAMID)"   → signature + « hardened runtime »
#   MAC_NOTARY_PROFILE=profil   (créé par « xcrun notarytool store-credentials ») → notarisation, plus aucun avertissement
set -euo pipefail

VERSION="${1:-1.0.0}"
ARCHS="${2:-arm64 x64}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$ROOT/dist/mac"
APP_NAME="AV1 Encod"

if [[ ! "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then echo "Version inattendue : $VERSION (attendu : 1.2.3)" >&2; exit 1; fi
command -v dotnet >/dev/null || { echo "dotnet introuvable (brew install dotnet@10)" >&2; exit 1; }

rm -rf "$OUT"
mkdir -p "$OUT"

# icône : AV1Encod.icns à partir de l'icône de l'appli (256 px)
ICONSET="$OUT/AV1Encod.iconset"
mkdir -p "$ICONSET"
for s in 16 32 128 256 512; do
    sips -z $s $s "$ROOT/mac/Assets/app.png" --out "$ICONSET/icon_${s}x${s}.png" >/dev/null
    d=$((s * 2))
    [ $d -le 512 ] && sips -z $d $d "$ROOT/mac/Assets/app.png" --out "$ICONSET/icon_${s}x${s}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$OUT/AV1Encod.icns"
rm -rf "$ICONSET"

for ARCH in $ARCHS; do
    echo "== macOS $ARCH, version $VERSION"
    PUB="$OUT/publish-$ARCH"
    dotnet publish "$ROOT/mac/AV1Encod.Mac.csproj" -c Release -r "osx-$ARCH" --self-contained true \
        -p:Version="$VERSION" -p:DebugType=none -p:UseAppHost=true -o "$PUB" -nologo

    APP="$OUT/$ARCH/$APP_NAME.app"
    mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
    cp -R "$PUB/." "$APP/Contents/MacOS/"
    sed "s/__VERSION__/$VERSION/g" "$ROOT/mac/Info.plist" > "$APP/Contents/Info.plist"
    cp "$OUT/AV1Encod.icns" "$APP/Contents/Resources/"
    printf 'APPL????' > "$APP/Contents/PkgInfo"
    rm -rf "$PUB"

    if [ -n "${MAC_SIGN_IDENTITY:-}" ]; then
        # chaque bibliothèque, puis le paquet : obligatoire pour la notarisation
        find "$APP/Contents/MacOS" -type f \( -name '*.dylib' -o -perm -u+x \) -print0 |
            xargs -0 codesign --force --timestamp --options runtime --entitlements "$ROOT/mac/entitlements.plist" --sign "$MAC_SIGN_IDENTITY"
        codesign --force --timestamp --options runtime --entitlements "$ROOT/mac/entitlements.plist" --sign "$MAC_SIGN_IDENTITY" "$APP"
    else
        codesign --force --deep --sign - "$APP"
    fi
    codesign --verify --deep --strict "$APP"

    # image disque : l'appli + un raccourci vers Applications (glisser-déposer pour installer)
    STAGE="$OUT/dmg-$ARCH"
    mkdir -p "$STAGE"
    cp -R "$APP" "$STAGE/"
    ln -s /Applications "$STAGE/Applications"
    DMG="$OUT/AV1Encod-mac-$ARCH.dmg"
    hdiutil create -volname "$APP_NAME" -srcfolder "$STAGE" -ov -format UDZO "$DMG" >/dev/null
    rm -rf "$STAGE"

    if [ -n "${MAC_SIGN_IDENTITY:-}" ]; then codesign --force --timestamp --sign "$MAC_SIGN_IDENTITY" "$DMG"; fi
    if [ -n "${MAC_NOTARY_PROFILE:-}" ]; then
        xcrun notarytool submit "$DMG" --keychain-profile "$MAC_NOTARY_PROFILE" --wait
        xcrun stapler staple "$DMG"
    fi
    echo "$DMG  ($(du -h "$DMG" | cut -f1))"
done
rm -f "$OUT/AV1Encod.icns"
