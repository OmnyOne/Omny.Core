#!/bin/sh
# Builds the sample API host in both images. The trimmed one must produce the same binary as the full one.
# Usage: verify.sh <arm64|x64> <reference image> <trimmed image>
# An ARM64 host compiles for ARM64 without the cross-compiler settings.
set -eu
architecture=$1
repository=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
dotnet_root=$(dirname "$(readlink -f "$(command -v dotnet)")")
packages=${NUGET_PACKAGES:-$HOME/.nuget/packages}
work=$repository/artifacts/native-cross/$architecture
project=$repository/samples/ApiHost/Omny.Sample.ApiHost.csproj
case $(uname -m) in
  x86_64) platform=linux/amd64; cross="-p:SysRoot=/crossrootfs/$architecture -p:LinkerFlavor=lld -p:ObjCopyName=llvm-objcopy" ;;
  *) platform=linux/arm64; cross= ;;
esac
settings="--runtime linux-$architecture -p:SelfContained=true -p:PublishAot=true -p:InvariantGlobalization=true"

build() {
  rm -rf "$work/build" "$work/output"
  dotnet restore "$project" $settings -p:Configuration=Release --artifacts-path "$work/build"
  docker run --rm --platform "$platform" --network none --user "$(id -u):$(id -g)" \
    --volume "$repository:$repository" --volume "$packages:$packages" --volume "$dotnet_root:$dotnet_root:ro" \
    --workdir "$repository" --env DOTNET_CLI_HOME=/tmp/dotnet-cli --env HOME=/tmp --env "NUGET_PACKAGES=$packages" \
    "$1" "$dotnet_root/dotnet" publish "$project" --no-restore --configuration Release $settings \
    -p:StripSymbols=true $cross \
    --output "$work/output" --artifacts-path "$work/build"
  cp "$work/output/Omny.Sample.ApiHost" "$2"
}

mkdir -p "$work"
build "$2" "$work/full"
build "$3" "$work/trimmed"
cmp "$work/full" "$work/trimmed"
echo "PASS the trimmed $architecture image builds the same binary"
