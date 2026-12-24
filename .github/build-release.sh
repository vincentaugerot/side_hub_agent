#!/usr/bin/env bash
# Builds the agent and sidehub-cli for one platform, for the release workflow: publish/ and publish-cli/, made anew each
# time, then dist/sidehub-agent-<rid>.tar.gz. Windows stops before the archive: its files are signed first, by the workflow.
# Usage: VERSION=1.0.0 .github/build-release.sh <rid>
set -euo pipefail

rid="$1"
rm -rf publish publish-cli
options=(-c Release -r "$rid" --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true "-p:Version=$VERSION")
dotnet publish SideHub.Agent "${options[@]}" -o ./publish
dotnet publish SideHub.Cli "${options[@]}" -o ./publish-cli

# node_modules ships in the archive so installs never resolve packages from the registry.
# npm ci installs exactly the lockfile (integrity-checked); --ignore-scripts skips node-pty's
# install scripts, which are only needed to compile from source: every target has a prebuild.
(
  cd publish/pty-helper
  npm ci --omit=dev --ignore-scripts
  case "$rid" in
    osx-*) platform=darwin ;;
    win-*) platform=win32 ;;
    *) platform=linux ;;
  esac
  prebuild="$platform-${rid##*-}"
  test -d "node_modules/node-pty/prebuilds/$prebuild"
  # Only this platform's native prebuild is needed
  find node_modules/node-pty/prebuilds -mindepth 1 -maxdepth 1 ! -name "$prebuild" -exec rm -rf {} +
)

case "$rid" in win-*) exit 0 ;; esac

package=publish/package
mkdir -p "$package" dist
mv publish/sidehub-agent publish-cli/sidehub-cli "$package/"
cp -r publish/pty-helper publish/cli-wrappers contrib "$package/"
(cd "$package" && tar -czf "../../dist/sidehub-agent-$rid.tar.gz" *)
