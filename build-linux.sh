#!/usr/bin/env bash
#
# Linux 向けに Avalonia 版をビルドする。
#
# Windows からでも作れる（.NET のクロス発行）。 ※もちろん試してない
# ただし **実行権限は Windows 側で付けられない**ので、
# Linux で chmod +x するか、このシェルスクリプトを Linux で走らせること。
#
#   ./build-linux.sh              登録されているターゲットすべて
#   ./build-linux.sh linux-x64
#
set -euo pipefail

cd "$(dirname "$0")"

# dotnet を探す。
#
# **PATH に無い場合の念の為**
# ./build-linux.sh で
#   ./build-linux.sh: line NN: dotnet: command not found
# で止まらなくする対策。よく使う置き場所を順に見る。
if ! command -v dotnet > /dev/null 2>&1; then
    for candidate in "$HOME/.dotnet" "/usr/share/dotnet" \
            "/opt/dotnet" "/usr/local/dotnet" "/snap/dotnet-sdk/current"; do
        if [ -x "$candidate/dotnet" ]; then
            PATH="$candidate:$PATH"
            export PATH
            break
        fi
    done
fi

if ! command -v dotnet > /dev/null 2>&1; then
    echo "dotnet が見つかりません。" >&2
    echo "パッケージで導入するか、~/.dotnet 等に入れて PATH を通してください。" >&2
    exit 1
fi

targets=("${@:-linux-x64}")
read -r -a targets <<< "${targets[*]}"

# 版は Directory.Build.props の 1 か所で決まっている。
# 「今動かしているのがどのビルドか」を取り違えないための値なので、
# 取れなければ黙って進めずに止める。
version=$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' Directory.Build.props | head -1)
if [ -z "$version" ]; then
    echo "Directory.Build.props から版を読めません。" >&2
    exit 1
fi
echo "版: $version"

for rid in "${targets[@]}"; do
    echo "=== $rid ==="

    dotnet publish src/RetroDumper.Ui -c Release -r "$rid" --nologo -v quiet

    out="dist-avalonia/$rid"

    # 実行権限。Windows 上では無視されるが、POSIX系 で走らせれば効く。
    chmod +x "$out/RetroDumper" 2>/dev/null || true

    printf '  %s\n' "$out/RetroDumper"
done
