# Windows family compatibility experiment

FST ships a Release x64 build of the source under `native/BetterSteamTools`,
based on upstream PR #11 at the immutable commit recorded in
`native/loader-source.json`. No game-specific AppIDs are compiled into FST.
The upstream experiment is not a new Steam license or a guaranteed fix for
every game. Presence, playtime and networking features can behave differently.

## User behavior

On a fresh Windows install, or an upgrade of untouched FST-managed loader DLLs,
FST installs its bundled loader without downloading DLLs at runtime. SHA-256
is checked against metadata embedded in the same assembly. The native loader's
self-updater is compiled out so it cannot silently replace this experiment.

The default configuration enables the experiment for loaded Lua AppIDs only:

```toml
[family_sharing]
experimental_presence_filter = true
all_lua_apps = true
all_family_apps = false
appids = []
```

Adding/removing Lua dynamically changes eligibility. An ordinary family game
without Lua is outside this default scope. Existing explicit settings, including
disabled mode and manual lists, are preserved. Other TOML sections and comments
are retained. Invalid TOML stops preparation instead of being overwritten.
Configuration edits create backups under the FST data directory's `backups`.
Loader upgrades also preserve the previous DLLs, loader state and configuration
under `backups/loader-*` for manual recovery.

The Windows settings switch disables/enables the experiment for the managed
loader. Restart Steam with affected games closed after changing it. It is not
an uninstall/downgrade of the native loader. Foreign or user-modified loaders
are retained; the switch is unavailable for those installations.

## Building

Windows needs .NET 9 SDK, CMake 3.20+ with support for the installed Visual Studio,
and the Visual Studio C++ x64 toolchain/Windows SDK. Run:

```powershell
powershell -NoProfile -File tools/Build-Setup.ps1
```

This builds the native Release loader with `OST_ENABLE_UPDATER=OFF`, runs its
19 packet and 10 configuration scenarios, generates the bundle and its hash,
then builds the application and installer. `tools/Build-Loader.ps1` can also be
run separately. The checked-in bundle lets .NET-only builds and Linux CI run
without a Windows compiler; the Windows installer pipeline rebuilds it from source.

`packaging/windows/loader/bundle.json` identifies the compiled source commit,
version, configuration and archive hash. Commit this metadata together with
`OpenSteamTool.zip` when rebuilding the bundle. Dependency recipe changes must
also be recorded in `native/loader-source.json`.

## Source and notices

BetterSteamTools is GPLv3. Windows release assets include its license and
`BetterSteamTools-source.tar.gz`, containing the vendored source, build script,
source metadata and the actual dependency source trees used by that build.
To rebuild from that archive, run `tools/Build-Loader.ps1 -DependencyCache .`
from its extracted root. Build notices are also in the bundled ZIP and extracted
to the FST data directory's `loader-licenses` when the loader is prepared.

## Validation boundaries

Offline native tests verify filtering/selection and configuration parsing;
FST regression tests verify bundle identity, installation, config preservation,
scope defaults and disabling. They do not prove live Steam server behavior.
Before publishing, test concurrent play on multiple Lua-added games with family
sharing enabled, then test disabling the switch and an unrelated family game.
Linux continues to use SLSsteam/lumalinux; this experiment is Windows-only.
