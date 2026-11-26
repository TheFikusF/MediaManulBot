#!/bin/sh
set -eu

cd -- "$(dirname -- "$0")"
exec dotnet publish MediaManulBot.csproj -c Release -p:PublishProfile=LinuxX64Aot "$@"
