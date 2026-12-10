# Packaging

Use this guide to identify the managed and RID-specific packages a consumer needs, understand how
Core and Imaging assets reach publish output, and find the package-only resolution gates.

`OpenUsd.Mcp.Tool` is a framework-dependent net10.0 .NET tool package that installs the
`openusd-mcp` command. It contains the managed MCP host but not Core, Imaging, hdSilk, OpenUSD
plugin assets, or the separately distributed Viewer. Its local self-contained RID bundle script
stages the MCP app with matching Core/Imaging assets. Complete native/plugin preflight and
validated sibling-directory replacement preserve an existing RID bundle when staging fails;
synthetic package tests execute the failure and replacement cases. See
[OpenUSD MCP server](mcp.md#install-the-net-tool) and
[RID bundles](mcp.md#publish-a-local-rid-bundle).

**On this page:** [Package resolution](#package-resolution) ·
[MCP distribution](#mcp-tool-package-and-rid-bundles) ·
[Physics packages](#physics-packages) ·
[Package layout](#package-layout) ·
[Resolver plugins](#third-party-resolver-plugin-contract) ·
[Pack](#pack) · [Release SBOM](#release-sbom) ·
[Publish](#publish) · [Symbols](#symbol-packages-for-nugetorg) ·
[Core execution](#package-only-execution-gate) ·
[Imaging execution](#package-only-imaging-execution-gate) ·
[Required mode](#required-execution-mode) · [Related documentation](#related-documentation)

## MCP tool package and RID bundles

- **`OpenUsd.Mcp.Tool`:** contains the managed MCP host and `openusd-mcp` command. It requires .NET
  10 and a separately staged native runtime for scene operations. Use it when Copilot setup should
  follow normal .NET tool install, update, and version-pinning workflows.
- **Self-contained RID bundle:** contains the managed host, .NET runtime, matching
  Core/Imaging/hdSilk assets, and plugin tree. Use it when one validated, supported-RID archive
  should run without a separately installed .NET runtime.

The tool package is portable at the managed layer but does not make native OpenUSD portable or
self-contained. Its user must configure the source/output/plugin/Viewer roots and platform loader
path. The bundle is larger and RID-specific, but its native runtime and managed host are staged and
validated together. Neither distribution embeds the separate Viewer application.

## Package resolution

```mermaid
flowchart LR
    app["Consumer references"] --> managed["Managed API"]
    app --> backend["Managed backend"]
    app --> physics["Managed physics"]
    managed -->|"pair with RID"| core["Core RID package"]
    backend -->|"pair with RID"| imaging["Imaging RID package"]
    physics -->|"win-x64 and linux-x64 only"| physicsRid["Physics RID package"]
    imaging -->|"exact dependency"| core
    physicsRid -->|"exact dependency"| core
    core --> coreAssets["Core native + usd resources"]
    imaging --> imagingAssets["Hydra + hdSilk + plugin resources"]
    physicsRid --> physicsAssets["PhysX solver shim"]
    userGpu["User-supplied NVIDIA GPU modules"] -.->|"not redistributed"| output["Published app"]
    coreAssets --> resolve["RID and buildTransitive resolution"]
    imagingAssets --> resolve
    physicsAssets --> resolve
    managed --> output
    backend --> output
    physics --> output
    resolve --> output
```

Data-only consumers pair the managed API with `OpenUsd.Runtime.Core`. Rendering consumers add a
managed backend and `OpenUsd.Runtime.Imaging`, whose RID-specific dependencies also bring Core.
Simulation consumers add `OpenUsd.Physics`, whose RID-specific dependencies also bring Core.
Exact simulation recording consumers can add `OpenUsd.Rendering.Physics`. This optional managed
bridge depends on `OpenUsd.Rendering` and `OpenUsd.Physics`, carries all three target frameworks,
and embeds no native assets or render backend. Ordinary renderer-neutral consumers do not acquire
the simulation runtime. A host supplies the recording capture adapter and retains renderer ownership.
The Core, Imaging, and Physics metapackages depend on the published runtime packages, letting NuGet
select the native asset group for the consuming app's `RuntimeIdentifier`. Core, Imaging, and
Cesium cover `win-x64`, `linux-x64`, and `osx-arm64`; Physics covers `win-x64` and `linux-x64`,
because the pinned simulation SDK has no macOS build.

RID-less build, run, and publish are supported only when the SDK host RID is one of those three
RIDs. In that case the buildTransitive targets copy only the matching host resources and native
libraries into the output. Cross-publishing and unsupported hosts such as `linux-arm64` must set
`RuntimeIdentifier` explicitly so NuGet resolves a single runtime asset group.

Projects that need explicit per-RID control can reference the RID packages directly:

- `win-x64`: `OpenUsd.Runtime.Core.win-x64`, `OpenUsd.Runtime.Imaging.win-x64`,
  `OpenUsd.Runtime.Cesium.win-x64`, and `OpenUsd.Runtime.Physics.win-x64`.
- `linux-x64`: `OpenUsd.Runtime.Core.linux-x64`,
  `OpenUsd.Runtime.Imaging.linux-x64`, `OpenUsd.Runtime.Cesium.linux-x64`, and
  `OpenUsd.Runtime.Physics.linux-x64`.
- `osx-arm64`: `OpenUsd.Runtime.Core.osx-arm64`,
  `OpenUsd.Runtime.Imaging.osx-arm64`, and `OpenUsd.Runtime.Cesium.osx-arm64`. There is no
  `osx-arm64` physics package.

Managed libraries target .NET 8, 9, and 10. Native assets are split into two extensible runtime
packages for each supported RID:

- `OpenUsd.Runtime.Core.<rid>` contains the monolithic OpenUSD runtime, its load-time native
  dependencies, the `openusd_dotnet` C ABI shim, and the nested `lib/usd` data plugin tree. The
  Windows package also carries the locked `vulkan-1.dll` required by `usd_ms.dll`.
- `OpenUsd.Runtime.Imaging.<rid>` depends on the exact matching Core package and adds the
  `openusd_hydra` and `openusd_hdsilk` C ABI shims, renderer plugins, and the hdSilk plugin tree.
  Windows includes `openusd_storm_child.dll`; Linux includes the exact ABI-9 Storm child SONAME link
  chain; macOS includes exactly one `libopenusd_storm_child.dylib`.
- `OpenUsd.Runtime.Cesium.<rid>` contains only the optional `openusd_cesium` C ABI shim.
  Consumers opt in by referencing `OpenUsd.Cesium`, which depends on the RID-agnostic
  `OpenUsd.Runtime.Cesium` metapackage.
- `OpenUsd.Runtime.Physics.<rid>` contains only the optional `openusd_physx` C ABI shim and depends
  on the exact matching Core package, because the shim links the OpenUSD monolith. It exists for
  `win-x64` and `linux-x64` only. Consumers opt in by referencing `OpenUsd.Physics`, which depends
  on the RID-agnostic `OpenUsd.Runtime.Physics` metapackage.

There is deliberately **no** MDL package, and there will not be one for the MDL SDK runtime. Two
optional adapters are built only on request -- `openusd_mdl` with `-DOPENUSD_WITH_MDL=ON` (presets
`win-x64-mdl`, `linux-x64-mdl`, `osx-arm64-mdl`; only `win-x64` is gated by a workflow), and the
SDK-backed `openusd_mdl_sdk` additionally with `-DOPENUSD_MDL_SDK_ROOT=<sdk>`. Neither is published:
no base or optional package carries either, and no package carries an NVIDIA MDL SDK binary.
`eng/fetch-mdl-sdk.ps1` acquires the pinned SDK for developers and CI only, verifying the archive
against the SHA-256 already recorded in `eng/mdl.lock.json` -- release 2026.0.2, tag commit
`1b9592c1b086b691b44d1a30eee4827d1ff55b8c`, BSD-3-Clause -- and extracting only the headers, the
runtime and the licence and third-party notices. Redistribution is recorded as **not supported**:
BSD-3-Clause would permit it with the notices attached, but shipping ~100 MiB of NVIDIA-built
binaries with their own third-party notice set would put an NVIDIA binary into an OpenUsd package
for the first time, so the adapter loads a user-supplied runtime through `OPENUSD_MDL_SDK_RUNTIME`
instead. The SDK-backed adapter links no MDL SDK either: `neuraylib` is header-only, so the target
compiles against the headers and opens the runtime at run time.

The packaging targets name each shim library explicitly rather than globbing the shim prefix, and
`RuntimePackageTests.WindowsBasePackagesExcludeABuiltMdlAdapter` proves that by staging a built
adapter, its SDK-backed sibling, and an NVIDIA MDL SDK runtime with its plugins into the prefix the
Windows Core and Imaging packages pack from, then requiring both packages to carry none of them
while still carrying the shims they exist for. The adapter's own `install(TARGETS)` rule writes it
to the same `bin/` directory those packages read, so this is the layout an MDL-enabled install
actually produces rather than an invented one.
`MdlAdapterIsolationTests` additionally requires the release SBOM to carry no MDL or NVIDIA
component, every acquirable SDK asset to carry a digest recorded before the download, and neither
adapter to link an MDL SDK. Deploying an adapter is therefore an explicit operator act: build it,
then place it beside the hdSilk library or point `OPENUSD_MDL_ADAPTER_PATH` at its absolute path.
The loader accepts no relative path and never loads by bare library name. Without an adapter, an
MDL-only material is reported with `OPENUSD_SILK_MATERIAL_MDL_UNAVAILABLE` against its own prim path
rather than shaded.

The package set requires project-owned data ABI version 26 and native capabilities `0x3FFFFFFFFF`.
Package-only execution prints and verifies both values before exercising stage operations.
The physics packages additionally require retained physics world ABI version 8 and physics
extraction page ABI version 2, both recorded in `eng/openusd.lock.json` and embedded in each
physics package as `build/<package id>.native-abi.json`.

The first package matrix covers `win-x64`, `linux-x64`, and `osx-arm64`. Package projects consume
immutable native installs from:

```text
native/install/<rid>
native/install/shim/<rid>
native/install/shim/<rid>-cesium
native/install/shim/<rid>-physx
native/install/physx/<rid>
```

Packing fails with a direct diagnostic when either install or a required library/plugin tree is
missing. It never creates an empty runtime package.

## Physics packages

Physics ships for `win-x64` and `linux-x64` and for no other RID. The pinned vcpkg PhysX port
declares:

```text
(windows & x64 & !mingw & !uwp) | (linux & x64) | (linux & arm64)
```

There is no `arm64-osx` build of the simulation SDK, so `OpenUsd.Runtime.Physics.osx-arm64` does
not exist. macOS applications are unaffected in every other respect: the Viewer, Core, Imaging, and
Cesium packages are unchanged, and a macOS host that references `OpenUsd.Physics` resolves the
managed library, finds no native solver, and reports an unavailable backend with the
`OPENUSD_PHYSICS_BACKEND_UNAVAILABLE` diagnostic instead of failing. Physics capability on macOS is
unavailable, not degraded.

The PhysX SDK is linked statically, including `PhysXVehicle2`, so `openusd_physx` is the whole CPU
solver and the physics packages have no PhysX runtime dependency beyond it. The pinned port's CMake
config appends `PhysXVehicle2` to its aggregate SDK target only on Windows, while these sources use
`physx::vehicle2` unconditionally, so `native/openusd_physx/CMakeLists.txt` locates and links that
library explicitly everywhere else and fails configure when it is absent. A Linux CI step runs the
end-to-end vehicle probe, which is the evidence behind the vehicle capability the Linux package
advertises.

### GPU modules are not redistributed

PhysX GPU acceleration needs two modules that the vcpkg port downloads from NVIDIA rather than
building from the BSD-3-Clause sources:

```text
win-x64:   PhysXGpu_64.dll, PhysXDevice64.dll
linux-x64: libPhysXGpu_64.so
```

These are packman binaries under NVIDIA proprietary terms. This project has no redistribution
agreement for them, so **no OpenUsd package contains one**, and there is no
`OpenUsd.Runtime.Physics.Cuda` package. Packing refuses a physics package whose payload matches
`PhysX(Gpu|Device)` regardless of anything else, and `eng/sbom/openusd-release.cdx.json` records
both modules as `LicenseRef-NvidiaProprietary` build inputs with `openusd:redistributed = false`.

GPU domains still work when a user supplies the modules. The solver late-loads them by name from
the directory it lives in, which is the application root once `runtimes/<rid>/native/**` is
published, so a licensed user copies their own `PhysXGpu_64.dll` (and `PhysXDevice64.dll` on
Windows) beside `openusd_physx.dll` there. Nothing else changes. Without them
`PxCreateCudaContextManager` fails, the runtime records why, and the reported capability set omits
`Cuda`, so every GPU-only object is skipped with a diagnostic instead of aborting the session.

### The physics shim prefix holds more than it ships

The physics CMake preset configures the whole native project, so
`native/install/shim/<rid>-physx` also contains a rebuilt copy of `openusd_dotnet`,
`openusd_hydra`, `openusd_hdsilk`, and `openusd_storm_child`, plus the staged GPU modules. The core
and imaging duplicates are Core and Imaging payload, and a duplicate at an application root is
loaded instead of the archive-verified binary rather than ignored beside it. The physics package
therefore names the single asset it publishes, and packing fails when the packed set is not exactly
that. Nothing globs that directory.

Each physics package embeds its ABI evidence at `build/<package id>.native-abi.json`, recording the
package id, the RID, both physics ABI generations read from the native headers and checked against
`eng/openusd.lock.json`, `cudaModulesIncluded: false`, and the size and SHA-256 of the one native
asset the archive carries.

Physics packages carry the OpenUSD notices as `THIRD-PARTY-NOTICES.md` and the PhysX notices as
`THIRD-PARTY-PHYSX.md`. The PhysX notice names what is redistributed under BSD-3-Clause and what is
not redistributed at all, so no reader can infer that the GPU modules travel under the same terms.

Build the physics inputs for a RID with:

```shell
./eng/build-physx-native.ps1 -Rid win-x64
./eng/build-physx-shim.ps1 -Rid win-x64
```

## Package layout

Cesium has no OpenUSD plugin resource tree to merge; the package-only gate publishes a clean
consumer, loads `openusd_cesium`, and reads a real `tileset.json` through `CesiumTileset`.

Native libraries use NuGet's RID layout:

```text
runtimes/<rid>/native/*
```

OpenUSD resources are kept outside the native asset group so NuGet cannot flatten files with
repeated names such as `plugInfo.json`. Package-specific `buildTransitive` targets copy them into
published applications while retaining their source layout:

```text
runtimes/<rid>/resources/usd/**
runtimes/<rid>/resources/plugin/usd/**
```

The resulting application contains `usd/**` for built-in USD metadata and `plugin/usd/**` for
renderer metadata. `openusd_hdsilk` is published exactly once as a normal NuGet native asset at the
application root, where managed `LibraryImport` resolves it. During packing, the installed hdSilk
metadata is copied to the package intermediate directory and its `LibraryPath` is changed to the
matching root library:

```text
win-x64:   ../../../openusd_hdsilk.dll
linux-x64: ../../../libopenusd_hdsilk.so
osx-arm64: ../../../libopenusd_hdsilk.dylib
```

The immutable `native/install/shim/<rid>/plugin/usd/hdSilk/resources/plugInfo.json` file is never
modified. This avoids loading physically distinct root and `bin`/`lib` copies of hdSilk, which
would register its OpenUSD types twice.

`OpenUsd.Runtime.Imaging.win-x64` publishes exactly one
`openusd_storm_child.dll` at the application root. It comes from
`native/install/shim/win-x64/bin`, while the existing `plugin/usd/hdStorm/**`
resource tree supplies Storm renderer metadata.

`OpenUsd.Runtime.Imaging.linux-x64` requires ELF `DT_SONAME` to be exactly
`libopenusd_storm_child.so.9`. CMake uses `SOVERSION 9` and `VERSION 9.0.0`, so
its native asset set is exactly
`libopenusd_storm_child.so -> libopenusd_storm_child.so.9 ->
libopenusd_storm_child.so.9.0.0`, with only `.so.9.0.0` a regular ELF. Missing
links, regular duplicate copies, unversioned or arbitrary SONAMEs, absolute
link targets, and extra `.so.*` entries fail packing. The nupkg records links using Unix ZIP
symlink metadata and link-target payloads; its Linux build target rehydrates
those links after NuGet extraction. They are never flattened into resources.
Packing validates the source header as ABI v9, requires the ABI-query, v2/v3 frame,
pick, packed-selection, navigation-input, framebuffer-capture and owned AOV-capture exports, and parses
`readelf --dynamic --wide` output for
the Storm child, Hydra, and hdSilk.
Linux additionally requires `openusd_storm_child_initialize_linux`; Windows and
macOS intentionally omit that platform-only export.
The child AOV export is present on macOS but explicitly refuses the unimplemented Metal Hgi route;
an exported symbol is not an execution-support claim. Native install metadata includes the shared
child AOV command/ownership helper's source hash as well as the child header, source and binary hashes.
The exact allowed dynamic-loader policy is one `DT_RUNPATH` entry containing
only `$ORIGIN`. Legacy `DT_RPATH`, absolute paths, source/build/install paths,
empty or duplicate entries, additional relative directories, and missing or
multiple `DT_RUNPATH` tags fail packing. The build helper configures the Linux
shim install with `CMAKE_INSTALL_RPATH=$ORIGIN`; packaging fails instead of
patching an ELF binary when that contract is not met.

`OpenUsd.Runtime.Imaging.osx-arm64` publishes
`runtimes/osx-arm64/native/libopenusd_storm_child.dylib` exactly once. Packing
uses `nm` to require every current Storm child header export, including ABI
query and framebuffer capture, and uses `otool` to require
`@rpath/<library>.dylib` install names and the exact LC_RPATH allowlist
`[@loader_path]` for Storm child, Hydra, and hdSilk. Rooted paths, duplicates,
extra relative paths, and any source, build, or install path are rejected.
Dependencies are limited to system libraries and safe `@rpath` or
`@loader_path` names without traversal. The validation evidence is stored in
the package under `build/`.

Each Imaging package has an exact dependency on its matching Core version, for example
`[0.14.0-alpha]`. Its dependency includes build assets, so Core native files and `buildTransitive`
resource staging arrive when a consumer references only Imaging.

### Third-party resolver plugin contract

A third-party asset resolver is an OpenUSD plugin, not a managed extension point. The runtime never
invokes a managed callback from a native asset path, so a vendor resolver ships as its own native
plugin tree and is discovered through `PlugRegistry` exactly as OpenUSD discovers its own plugins.

A vendor tree is self-contained and lives beside the packaged trees rather than inside them:

```text
<publish>/vendor-plugins/<pluginName>/<library>
<publish>/vendor-plugins/<pluginName>/resources/plugInfo.json
```

The `plugInfo.json` keeps `"Root": ".."`, `"ResourcePath": "resources"`, and a `LibraryPath`
relative to that root, exactly as the vendor authored it. `UsdPluginRegistry.Register` takes that
file (or a directory containing one) and returns the number of newly registered plugins; the tree is
read where it lies. Nothing is copied into `usd/**` or `plugin/usd/**`, and neither packaged
`plugInfo.json` is rewritten, so the packaged layout stays byte-identical to what was packed and the
vendor plugin keeps resolving its resources from its own directory.

Order matters, and it is a single-threaded ordering. OpenUSD selects and constructs its one primary
resolver the first time the process resolves an asset, and upstream documents resolver discovery as
unsafe concurrently with that construction. Register every tree, then touch resolution once from a
single thread, before the process goes concurrent; the shim serializes its own calls but cannot
serialize a first use that comes from a plain `UsdStage.Open` or any other upstream code.
`UsdResolver.PrimaryTypeName`, `GetRegisteredUriSchemes`, and
`UsdPluginRegistry.GetRegisteredPlugins` report what was actually selected, which is what a
deployment check should assert. Do not assert on `GetAvailableResolverTypeNames` for a URI
resolver: that list holds primary-resolver candidates, and a resolver declaring URI/IRI schemes is
never one.

The contract is proved at both ends. `native/tests/resolver_plugin` builds a real out-of-tree
`ArResolver` with its own unflattened `plugInfo.json`, is never linked into the shim and never
installed, and the CTest native probe registers that tree and resolves through its URI scheme. That
gate covers executable resolver behaviour. The NativeAOT package-only gate below covers the
packaging half: it stages a vendor tree next to the packaged trees, registers it, and asserts it is
discovered with its own resource path while the packaged `plugInfo.json` is unchanged. The staged
tree is a *resource* plugin rather than a second `ArResolver`, because a package consumer cannot
compile a native plugin, and the layout contract being proved there is identical either way. See
[Asset resolution and plugin trees](data-api.md#asset-resolution-and-plugin-trees) for the
managed API.

## Pack

Build the locked native inputs first, then pack the runtime projects for the current RID:

```shell
./eng/pack-packages.ps1 -Scope runtime -Rid win-x64 -OutputPath artifacts/packages
```

Use `linux-x64` or `osx-arm64` for the platform job that produced that native install. The Linux
and macOS RID packages are ready to consume the same locked layout, but require native installs
produced on those platforms. The RID-agnostic metapackages (`OpenUsd.Runtime.Core`,
`OpenUsd.Runtime.Imaging`, `OpenUsd.Runtime.Cesium`, and `OpenUsd.Runtime.Physics`) are packed with
the managed package scope because they contain no native files; they depend on the RID packages so
a consumer can keep one unconditional `PackageReference`.

Runtime package validation invokes PowerShell 7 through the `OpenUsdPowerShellHost` MSBuild property.
It defaults to `pwsh`. A build environment that does not expose `pwsh` on `PATH` can set the property
to an absolute PowerShell executable path without changing package contents or the validation
commands.

The runtime scope packs `OpenUsd.Runtime.Physics.<rid>` for `win-x64` and `linux-x64` only. The
macOS runtime job is never asked for a physics package, because none exists rather than because the
job filters one out.

Generated hdSilk plugin metadata and native-validation reports follow the selected intermediate
directory, including absolute SDK artifact paths (`UseArtifactsOutput=true` with `ArtifactsPath`).
Packing does not rewrite the installed plugin manifests. Package-test consumers keep their own
build intermediates and NuGet caches rather than reusing the parent build's artifact graph.

Package archives include repository documentation such as `README.md`, so their
byte sizes and SHA-256 digests change with packaged inputs. Inspect the current
build instead of copying a historical list into this guide:

```powershell
Get-ChildItem artifacts/packages -File |
  Where-Object { $_.Extension -in '.nupkg', '.snupkg' } |
  Sort-Object Name |
  ForEach-Object {
    [pscustomobject]@{
      Artifact = $_.FullName
      Bytes = $_.Length
      Sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    }
  }
```

Canonical evidence is generated with the build it describes:

- `native/install/<rid>/.openusd-install-metadata.json` binds the current native
  sources, headers, installed libraries, and their hashes. Verify it with
  `./eng/native-install-metadata.ps1 -Operation Verify -Rid <rid>`.
- `eng/sbom/openusd-release.cdx.json` is the checked CycloneDX 1.6 SBOM generated from
  `eng/openusd.install.lock.json`, `eng/cesium.lock.json`, `eng/physx.lock.json`,
  `eng/shaders/toolchain.lock.json`, `Directory.Packages.props`, `global.json`, the Viewer publish
  script, the published package list in `eng/pack-packages.ps1`, and the committed resolved vcpkg
  data in `eng/sbom/cesium-vcpkg-components.lock.json`. The check path is hermetic and performs no
  network I/O; after intentionally changing the Cesium vcpkg pin, refresh that data with
  `python eng/generate-sbom.py --refresh-vcpkg`, then regenerate and validate the SBOM with
  `./eng/check-sbom.ps1 -Update`. CI runs `./eng/check-sbom.ps1` so dependency lock changes cannot
  leave the checked SBOM stale. Release runs regenerate the same SBOM after stamping the tag version
  and upload it as
  `openusd-release.cdx.json`.
- `artifacts/package-linux-storm-child/package-evidence.json` records the Linux
  nupkg and validation-manifest hashes, exact ABI-9 SONAME topology, RUNPATH
  policy, package-only ABI output, and loaded-library confinement.
- `artifacts/package-macos-storm-child/package-evidence.json` records the macOS
  nupkg and validation-manifest hashes, install names, RPATH policy, package-only
  ABI output, dyld confinement, and signing verification.
- The Linux and macOS Imaging nupkgs embed their platform validation manifest
  under `build/` as `OpenUsd.Runtime.Imaging.<rid>.native-validation.json`.
- Every physics nupkg embeds its ABI evidence under `build/` as
  `<package id>.native-abi.json`, produced by
  `src/OpenUsd.Runtime.Packaging/Validate-PhysicsNativePackage.ps1` during packing.

## Release SBOM

The checked release SBOM is `eng/sbom/openusd-release.cdx.json`. It is CycloneDX 1.6; the checked
artifact is the source of truth for its component inventory. `eng/generate-sbom.py` builds it from
repository pins rather than from a restored machine state: `eng/openusd.install.lock.json`,
`eng/cesium.lock.json`,
`eng/physx.lock.json`, `eng/shaders/toolchain.lock.json`, `Directory.Packages.props`,
`global.json`, the published package list, and the Viewer publish script
are hashed into the metadata. Cesium's transitive vcpkg component resolution is committed in
`eng/sbom/cesium-vcpkg-components.lock.json`, so the normal check path does not fetch port manifests
from the network. Refreshing that committed vcpkg data is an explicit operation:

```powershell
python eng/generate-sbom.py --refresh-vcpkg
```

Managed production, analyzer, benchmark, and test dependencies share `Directory.Packages.props`.
Update related package families together, retain the .NET 8, 9, and 10 library targets, and regenerate
the SBOM after changing a pin. Use listed stable packages in the supported release channel rather than
the numerically highest flat-container entry: DXC uses the official `1.9.2609.5` release; the higher
`101.7.2207.25` package is unlisted and is not a newer production release.

The published baseline is `0.17.0-alpha`. It retains Vulkan host-readback presentation and
rendered-batch acknowledgment. Changes made after the release are not part of the published packages
until the next release passes qualification and feed-promotion gates.
The complete managed and native package family ships at the same version, including Metal and
all runtime RIDs; publishing only the modified packages is not a supported release.

`eng/check-sbom.ps1` regenerates to a temporary comparison, reports stale output when the pinned
inputs move, then validates the checked file. CI runs it on Linux. Release packing also regenerates
and validates the SBOM after the tag stamps the package version, uploads it as the
`openusd-release-sbom` workflow artifact, and attaches `openusd-release.cdx.json` to the GitHub
release for tag builds.

The SBOM does not replace `THIRD-PARTY-NOTICES.md` in the runtime packages. Notices are attribution
files carried with the packages; the SBOM lists components, versions, hashes, sources, and dependency
relationships for release audit tooling. Both are expected.

One entry is intentionally unresolved: `Microsoft.NETCore.App` has no `version` field. Its
`openusd:unresolved` property says the exact runtime-pack patch is selected by the pinned .NET SDK at
restore time and is not recorded in the repository. That is more accurate than inventing a patch
version that the checked inputs do not prove.

The expanded native profile adds Ptex, OpenVDB, Alembic, Draco, and Blosc. On the local `win-x64`
build, the Core package grew from 27.50 MiB to 33.45 MiB compressed and from 78.67 MiB to
110.87 MiB uncompressed; the Imaging package grew from 0.17 MiB to 0.35 MiB compressed and from
0.40 MiB to 0.98 MiB uncompressed. OpenVDB is the dominant payload: `openvdb.dll` contributes
23.65 MiB uncompressed before ZIP compression. Linux and macOS package deltas must be measured by
the hosted native/package pipeline for the same lock.

The package workflow uploads the platform evidence directory with the nupkg and
native-source metadata. Run `./eng/validate-linux-package-evidence.ps1` or
`./eng/validate-macos-package-evidence.ps1` on its matching platform to
recompute and validate the current artifact hashes.

Package layout tests create isolated synthetic installs under
`artifacts/package-tests`, inspect the nupkgs as zip archives, verify the
Core-to-Imaging dependency, and restore or publish clean consumers from the
generated local feed. After a Release build, run them with:

```powershell
./eng/run-managed-tests.ps1 `
  -Project tests/OpenUsd.Package.Tests/OpenUsd.Package.Tests.csproj `
  -Framework net10.0 `
  -Configuration Release
```

## Publish

The published `0.17.0-alpha` set contains 32 packages. `eng/pack-packages.ps1` is the single source
of truth for the published set; release and promotion workflows derive their expected IDs from
`-ListPublished` rather than restating the list. The script packs projects explicitly instead of
packing the solution, then asserts that the produced set matches exactly. Adding a project cannot
silently ship it, and missing native input fails the run instead of publishing a partial release.

`OpenUsd.LiveAuthoring` moved from `samples/` to `src/OpenUsd.LiveAuthoring` once its data-model and
admission/observability contracts were productized (see [Live authoring](live-authoring.md)). It
joins the published set in `0.14.0-alpha`, bringing the earlier 27-package set to twenty-eight.

`OpenUsd.Bridge.Protocol` and `OpenUsd.Bridge.Grpc` join the published set with the same release,
bringing it to thirty. They are optional and additive: nothing else in the repository references
them, `OpenUsd.LiveAuthoring` keeps no networking dependency, and a package-only test asserts that
neither package carries an NVIDIA component. The wire model depends only on `Google.Protobuf`; the
gRPC dependency exists solely in the adapter package. See
[Omniverse bridge](omniverse-bridge.md).

`OpenUsd.Viewer.Bridge.Grpc` joins with the same release, bringing the published set to thirty-one.
It is the only assembly in the repository that references both `OpenUsd.Viewer` and
`OpenUsd.Bridge.Grpc`, and the reference direction is one-way by design: the Viewer package keeps no
gRPC, protobuf, or NVIDIA-adjacent dependency, so a host that installs `OpenUsd.Viewer` alone gets a
shell with no bridge surface at all rather than a disabled one. `ViewerBridgePackageTests` asserts
the Viewer project references no bridge project, that no project references the integration package
back, that the integration package packs `net8.0`, `net9.0`, and `net10.0` with no `omni`- or
`nvidia`-named entry, and that it carries no `IsApplicationProject` opt-out, so the production-library
trim, NativeAOT, and public-API gates apply to it exactly as they do to the other published
libraries. That Release pack is itself the executed multi-framework and analyzer evidence, because
it builds all three frameworks with warnings as errors and the trim/AOT/single-file analyzers
enabled. There is no NativeAOT consumer publish for this package, unlike the transport-only bridge
packages: it references the Avalonia Viewer shell, which is an application assembly the product does
not publish NativeAOT. See [Bridge connections](viewer.md#bridge-connections).

`OpenUsd.Rendering.Physics` joined the published set in `0.17.0-alpha`, bringing it to 32 packages.
It connects simulation recording to renderer capture adapters without embedding a render backend or
native assets.

`OpenUsd.Viewer` stays classified as an application project so the strict production-library gates
are not applied to its Avalonia UI code, but it opts back into packing because hosts embed the
viewport on a stage they own. `OpenUsd.Viewer.App` is the desktop entry point and is not published.
Projects outside `src/` are never packable regardless of their name.

Publishing runs from `.github/workflows/release.yml` and only for a `v*` tag. The tag is
authoritative: it is stamped into `version.json` before packing. Packing is split across a `pack`
matrix, one job per RID, because no single host can produce every package without changing what is
published: the Metal package embeds the macOS-only `mesh.metallib`, and the Linux and macOS Imaging
packages run ELF and Mach-O validation that only their own platform can perform and whose evidence
is embedded in the package. Each job stages its RID from the native archive of the same run, so the
published bytes are the bytes the gates verified. The platform-neutral libraries are packed once, on
Linux. A `publish` job then downloads every packed set, requires every package from
`eng/pack-packages.ps1 -ListPublished` to be present, and pushes.

Packing depends on `ci`, `shaders`, `native` and `packages`, with `packages` running the
package-only consumer gates on all three platforms. Publication also depends on the release
aggregate, which requires successful `ci`, `shaders`, `native`, `performance`, `packages` and
`render` jobs. A render or performance failure therefore prevents the package push.

The release uses two package feeds and a retained artifact:

- The GitHub Packages feed at `https://nuget.pkg.github.com/marcschier/index.json`, authenticated
  with the auto-issued `GITHUB_TOKEN`, receives every `.nupkg` from `release.yml`. The push uses
  `--no-symbols` because `dotnet nuget push` uploads an adjacent `.snupkg` automatically and the
  GitHub feed rejects symbol packages.
- The `openusd-published-nupkgs` release artifact keeps the packed `.nupkg` and `.snupkg` files
  together for 90 days. The artifact is the symbol source for nuget.org promotion because the GitHub
  feed cannot store `.snupkg` files.
- `nuget.org` promotion is performed by `.github/workflows/nuget.yml` using NuGet trusted publishing
  (OIDC), not by `release.yml`. The trusted-publishing policy is bound to this repository, the
  `nuget.yml` workflow file, and the `release` environment, plus a `NUGET_USER` secret holding the
  nuget.org username.

`.github/workflows/nuget.yml` remains the manual promotion path for the tagged release bytes.
It downloads the complete `.nupkg` set from the GitHub feed and the matching
`openusd-published-nupkgs` release artifact, then stages each selected `.snupkg` beside its
`.nupkg`. Before requesting a publishing token, `eng/verify-nuget-promotion.py` compares every
package and symbol SHA-256 with that artifact and checks each nuspec's ID, version and source
commit. It also requires all six release gates and verifies the repository, resolved tag commit,
release workflow and successful run attempt. A missing output or mismatch stops promotion.
The same checks run with `dry_run=true`, without requesting a token or uploading packages.

The nuget.org push omits `--no-symbols`, so `dotnet nuget push` uploads adjacent symbol packages.
Both feeds use `--skip-duplicate`; a retry must reuse the verified inputs rather than rebuild
different bytes under an existing version. A version pushed to nuget.org can be unlisted but
never withdrawn or replaced. NuGet repository signing can change the public archive bytes, so
promotion also downloads any existing public packages and compares their file contents and
extraction attributes with the release. The comparison excludes the root repository-signature entry
and ZIP metadata unrelated to extraction, such as timestamps and compression. It preserves the
file types and permissions needed for the Linux symbolic-link chain. An existing package with
different content or extraction attributes stops the retry before a publishing token is requested.
Final public-feed verification downloads every package and selected symbol again and uses the same
comparison with the complete set required. It retries missing and temporarily unavailable outputs
within a 20-minute verification window, then fails the workflow and names any outputs it could not
verify. If the push fails, the workflow makes one fresh pass over the public feeds and records the
verified subset. An output missing from that pass may still be awaiting indexing. A failed push or
verification can leave some packages published; repeat promotion with the same tagged release
inputs. The workflow retains the observed subset, release evidence and any successful verification
result as an artifact. Dry runs do not upload packages or run this post-publication check.

## Symbol packages for nuget.org

SourceLink is enabled through `Microsoft.SourceLink.GitHub`, `PublishRepositoryUrl`, and
`EmbedUntrackedSources` in `Directory.Build.props`. Production library packs inherit
`IncludeSymbols=true`, `SymbolPackageFormat=snupkg`, and portable PDBs, so managed library packages
produce `.snupkg` files beside their `.nupkg` files. Runtime asset packages deliberately set
`IncludeSymbols=false`, and the embeddable Viewer does not inherit the production-library symbol
properties because it is classified as an application project.

The release workflow still pushes GitHub Packages with `--no-symbols`. That is intentional: NuGet's
client uploads adjacent `.snupkg` files automatically, and the GitHub Packages feed rejects symbol
packages. The tagged release artifact `openusd-published-nupkgs` keeps the packed `.nupkg` and
`.snupkg` files together so nuget.org promotion has a symbol source that the GitHub feed cannot
provide. For the source-bearing managed packages that produce symbols, consumers can step from a
NuGet package into the OpenUsd repository sources under a debugger.

`eng/pack-packages.ps1 -ListSymbolPublished` determines the required symbol subset.
Runtime and Viewer packages do not require symbols; `OpenUsd.Mcp.Tool` opts into them
explicitly. Promotion stops if a selected symbol package is absent from the release artifact.
The byte and source checks described above also apply to every selected symbol package.

A pushed symbol package is served from NuGet's symbol CDN at:

```text
https://globalcdn.nuget.org/symbol-packages/<lowercase-id>.<lowercase-version>.snupkg
```

For example, the managed package `OpenUsd 0.14.0-alpha` should appear as
`https://globalcdn.nuget.org/symbol-packages/openusd.0.14.0-alpha.snupkg` after a successful
nuget.org promotion. The promotion workflow verifies the complete source package and symbol sets
before minting the short-lived publishing token and checks the public sets after upload.

## Package-only execution gate

When the locked native and shim install for the current host is present,
`OpenUsd.Package.Tests` performs a NativeAOT execution gate for `win-x64`,
`linux-x64`, or `osx-arm64`:

1. Pack `OpenUsd.Interop`, `OpenUsd`, `OpenUsd.Runtime.Core`, and the matching
   `OpenUsd.Runtime.Core.<rid>` into an isolated local feed.
2. Generate a temporary consumer containing only `PackageReference` items.
3. Restore into an isolated global-packages folder with source mapping that resolves every
   `OpenUsd*` ID from the local feed.
4. Publish the consumer as NativeAOT for the current RID.
5. Create a small USDA input in the publish directory and launch the executable with a sanitized
   `PATH`.
6. Register the staged `usd` plugin tree, open the input stage, create and save a second stage, then
   reopen it and verify an authored value.
7. Register a third-party resolver tree staged at `vendor-plugins/openusdVendorResolver`, then bulk
   resolve a context-only asset under `assets/`, a missing asset, and the round-trip asset through a
   `UsdResolverContext`, and confirm a scoped binding stops resolving once it is disposed.

The test asserts that all three OpenUsd dependencies have `package` entries in
`project.assets.json`, no project dependency exists, the process runs with the publish directory as
its working directory, and successful output contains:

```text
PACKAGE_EXECUTION_OK
ABI=26
CAPABILITIES=0x3FFFFFFFFF
INPUT_OPENED=true
CAMERA_STATE_QUERY=true
ROUNDTRIP_SAVED=true
ROUNDTRIP_VALUE=42.5
RESOLVER_PRIMARY=ArDefaultResolver
RESOLVER_BULK=true
RESOLVER_SCOPED=true
VENDOR_PLUGINS=1
VENDOR_PLUGIN_TREE=true
PACKAGED_PLUGIN_TREE_INTACT=true
CWD_IS_PUBLISH=true
```

The vendor assertions are layout assertions, not just API assertions: the registered plugin has to
report a resource path inside its own tree and not inside `usd/**`, and the packaged
`usd/plugInfo.json` has to be byte-identical before and after registration and must never mention
the vendor plugin.

The process output and generated consumer project must not contain repository source paths,
`ProjectReference`, or `native/install`.
A separate clean-feed managed consumer loads only `OpenUsd.Interop` from its
nupkg and invokes the compatibility validator. Data ABI 25 with the complete
v26 mask and Data ABI 26 with the `0xFFFFFFFFF` mask must both throw the typed
`OpenUsdNativeException`.

## Package-only Imaging execution gate

The Imaging consumer has exactly two direct package references:

| RID | Managed backend | Runtime package | GPU gate |
| --- | --- | --- | --- |
| `win-x64` | `OpenUsd.Rendering.Silk.D3D12` | `OpenUsd.Runtime.Imaging` | D3D12 WARP |
| `linux-x64` | `OpenUsd.Rendering.Silk.Vulkan` | `OpenUsd.Runtime.Imaging` | Hash-locked Vulkan SwiftShader |
| `osx-arm64` | `OpenUsd.Rendering.Silk.Metal` | `OpenUsd.Runtime.Imaging` | Metal |

The RID-specific Imaging package IDs are still published and can be referenced directly when a
project deliberately wants a fixed asset package.

The backend brings `OpenUsd.Rendering.Silk`, `OpenUsd.Rendering`, `OpenUsd`,
and `OpenUsd.Interop` transitively. Imaging brings the exact matching Core
runtime package and both runtime packages' targets. The Windows package test
also compiles all three clean-feed consumer sources without executing foreign
RID binaries.

The packaged `minimal.usda` stage is opened through `plugin/usd`. The first
hdSilk page must contain one frame and at least one mesh upsert; the mesh is
retained and incrementally uploaded through the platform backend. The steady
page must contain one frame and no repeated mesh changes, after which the
device waits idle.

Linux execution sets `VK_ICD_FILENAMES` and `VK_DRIVER_FILES` to the
`vk_swiftshader_icd.json` staged at the publish root by the backend NuGet
package. `LD_LIBRARY_PATH` is restricted to that publish root, which also
contains the packaged `libvulkan.so` and `libvk_swiftshader.so`; `LD_PRELOAD`
points at that packaged loader so OpenUSD and the managed backend share it.
macOS launches with `DYLD_LIBRARY_PATH` removed. The packaged Mach-O install
names and loader-relative rpaths must resolve from the publish root without a
host SDK or repository native install.

Linux also runs a dedicated package-only NativeAOT Storm child consumer with
only `OpenUsd.Runtime.Imaging.linux-x64` directly referenced. It queries ABI v9
and calls invalid-handle navigation-input and framebuffer-capture exports,
requiring status 1, the typed invalid-child message, and a fully reset navigation
snapshot with `LD_LIBRARY_PATH` removed, then reads `/proc/self/maps`. Every
mapped `libopenusd_*.so*` and
`libusd_*.so*` must resolve under the package publish root; Storm child and
`libusd_ms.so` must both be present, and repository `native/install`, build,
source, or system copies fail the process. Its project, output, and evidence
must not contain source paths. Synthetic tests cover clean-feed compilation,
exact Core dependency versioning, real ELF hashes, ZIP symlink targets, exact
ABI-9 SONAME topology, no flattened or duplicate Storm child copies, and
negative topology/parser cases for missing/wrong links, arbitrary `.so.*`,
RPATH, absolute/source paths, missing RUNPATH, empty, duplicate, and unexpected
entries.

macOS runs the equivalent package-only NativeAOT consumer with direct package
references to Imaging and the managed Metal backend. The latter supplies the
validated `mesh.metallib` and schema-v4 sidecar. The test verifies their hashes,
queries Storm child ABI v9, performs invalid-handle navigation and capture
checks, loads the packaged core and Storm dylibs plus the system Metal framework,
and enumerates dyld
images through `_dyld_image_count` and `_dyld_get_image_name`. Every project
dylib is canonicalized with `realpath` and must be under
`AppContext.BaseDirectory`; global, source, build, and `native/install` copies
fail. Every published dylib is signed first and the self-contained executable
last. Each file independently runs `codesign --verify --strict --verbose=4`
and hardened-runtime flag inspection; all failures are aggregated. Package
bytes are compared with the installed input before signing. Evidence derives
the install name from the `otool` validation manifest, derives each
`underAppBase` value from canonical dyld paths, and records a separate
post-sign SHA-256 with each file's signature result.

Successful output includes the following. The `STORM_CHILD_*` lines apply to Windows and macOS;
Linux runs the separate Storm child consumer described above.

```text
PACKAGE_IMAGING_EXECUTION_OK
FIRST_PAGE_FRAMES=1
FIRST_PAGE_UPSERTS=<positive count>
FIRST_PAGE_REMOVALS=0
STEADY_PAGE_FRAMES=1
STEADY_PAGE_UPSERTS=0
STEADY_PAGE_REMOVALS=0
<platform upload marker>=true
GPU_BACKEND=<D3D12_WARP|VULKAN_SWIFTSHADER|METAL>
INCREMENTAL_GPU_UPLOAD=true
WAIT_IDLE=true
PLUGIN_LAYOUT=true
STORM_CHILD_ABI=9
STORM_CHILD_DLLIMPORT=true
STORM_CHILD_CAPTURE_STATUS=1
STORM_CHILD_CAPTURE_ERROR=A valid Storm native child is required.
STORM_CHILD_CAPTURE_DLLIMPORT=true
STORM_CHILD_NAVIGATION_STATUS=1
STORM_CHILD_NAVIGATION_ERROR=A valid Storm native child is required.
STORM_CHILD_NAVIGATION_RESET=true
STORM_CHILD_NAVIGATION_DLLIMPORT=true
STORM_CHILD_INITIALIZE_LINUX_EXPORT=false
CWD_IS_PUBLISH=true
```

The gate verifies the renderer plugin tree and exactly one root hdSilk library:

```text
win-x64:   openusd_hdsilk.dll
linux-x64: libopenusd_hdsilk.so
osx-arm64: libopenusd_hdsilk.dylib
```

It parses the published `plugin/usd/hdSilk/resources/plugInfo.json` and checks
the RID-specific root-relative `LibraryPath`. Core native files, USD resources,
and `OpenUsd.Runtime.Core.<rid>.targets` must arrive transitively.
On Windows it also calls `openusd_storm_child_get_abi_version` and
`openusd_storm_child_capture_framebuffer` through `DllImport`, without creating
a window. The capture call must return the explicit invalid-child status and
message before any frame is rendered, proving the ABI v9 entry point and
marshalling path. The gate verifies the single published DLL byte-for-byte
against the validated shim install.

## Required execution mode

On machines without the locked native install matching the current host,
ordinary test runs report `PACKAGE_EXECUTION_PREREQUISITES_ABSENT` and continue
to run synthetic package-layout tests. Setting:

```text
OPENUSD_PACKAGE_EXECUTION_REQUIRED=true
```

turns an unsupported host or missing OpenUSD, shim, or Windows Vulkan
prerequisite into a test failure.

`.github/workflows/package.yml` runs a required-mode matrix. It is reusable from `release.yml`,
runs after successful `native artifact pipeline` completions on `main`, and also runs on pushes or
pull requests that touch packaging paths, package tests, runtime package projects, Cesium inputs,
or native hdSilk/package-validation inputs.


| Runner | RID | Native/GPU prerequisites |
| --- | --- | --- |
| `windows-latest` | `win-x64` | MSVC x64, D3D12 WARP |
| `ubuntu-latest` | `linux-x64` | clang, Ninja, X11/Wayland/OpenGL headers, locked SwiftShader from NuGet |
| `macos-15` | `osx-arm64` | Apple Silicon, Xcode 16.4, CMake, Ninja, Metal |

Each job restores or builds its locked native install, verifies install
metadata, builds the package tests, and directly runs all tests with required
execution enabled. A successful job therefore proves both Core and Imaging
package-only NativeAOT execution for that RID. The Linux job additionally
requires evidence schema 3; recomputes the nupkg, native-validation, Storm link
payloads, and real ELF hash; requires
`DT_SONAME=libopenusd_storm_child.so.9` with the exact symlink chain; enforces
exact `DT_RUNPATH=[$ORIGIN]`; and requires ABI 9,
invalid-handle navigation/capture status 1, a reset navigation snapshot,
`LD_LIBRARY_PATH_PRESENT=false`, and confined `/proc/self/maps` results.
The macOS job requires evidence schema 2, the
`@rpath/libopenusd_storm_child.dylib` package entry, exact
`LC_RPATH=[@loader_path]`, ABI/navigation/capture output,
`DYLD_LIBRARY_PATH_PRESENT=false`, canonical confined dyld image paths, and
strict/hardened verification for every dylib and the executable. The render
workflow repeats these gates for both source-build and archive inputs.
Linux archive dispatch requires an HTTPS URL and full SHA-256, extracts only
the validated `native/install/linux-x64` and shim subtrees, runs the dedicated
package-only NativeAOT consumer, validates source metadata as `archive`, and
uploads the package evidence. Missing or malformed evidence fails both
`package.yml` and the render workflow. Source-build mode remains the default.
macOS package dispatch similarly supports pinned HTTPS archive mode with a full
SHA-256 and requires archive source metadata before accepting package evidence.

The native cache key hashes the OpenUSD lock, relevant native fetch/build/prepare
scripts, CMake files and presets, plugin resource templates, and checked-in
native source and header files. Generated `native/build`, `native/install`,
`native/downloads`, `native/src`, and `native/.cache` trees are excluded.

Every completed native build writes
`native/install/<rid>/.openusd-install-metadata.json`. Before package tests run,
the workflow verifies its RID, OpenUSD commit, lock-file SHA-256, Data ABI 26 and
capabilities `0x3FFFFFFFFF`, Storm ABI 9, hdSilk session/page ABI 7/35, and Storm child
ABI 9. Metadata schema 3 records camera-state and EXR request version 1, Storm-child navigation
input version 2, exact data-shim and Storm-child source SHA-256 values, plus
SHA-256 for the installed data, Hydra, hdSilk, and Storm-child libraries, their
exact source-matching headers, the version-1 public EXR and Storm AOV headers, and the shared render-camera,
render-lighting, and render-pick headers. A post-build
source change therefore invalidates metadata even if an installed binary is
still present. The session version is pinned by `abi.silkSession` in `eng/openusd.lock.json`;
the managed loader also requires both version-query exports before session creation. The
package-only NativeAOT imaging consumer executes the public scene-ingestion request through
authored product jobs, including real full/preview/legacy pixels and ordered HDR/depth outputs.
The Windows gate also requires the locked Vulkan loader.
Missing or mismatched metadata fails clearly and requires rebuilding the native
install, preventing a stale cache from reaching package tests. Linux and macOS
execution remains CI-gated when their native installs and hardware APIs are
unavailable on a developer machine.

These current source contracts do not relabel published `0.14.0-alpha` assets, which retain
data ABI 17 and direct Storm ABI 9. The new `OpenUsd.Rendering.Storm` AOV API requires its matching
ABI 9 Imaging runtime. The installed `openusd_storm_aov.h` hash and view version participate in
current install verification, so an old or changed AOV header cannot accompany a newly stamped bundle.

The current Windows Core package additionally requires the existing OpenEXR, Iex, IlmThread,
Imath and zlib codec closure for [raw half EXR output](image-exr-output.md). Missing codec
assets fail packing explicitly; Windows NTDLL remains a system dependency, never a redistributed
asset. `OPENUSD_EXR_EXECUTION_REQUIRED=1` requires the Core-only clean-feed NativeAOT EXR
case, including independent half-bit decoding, byte ceilings and cancellation/ownership.

On a Windows host with a working modern Storm OpenGL context, set
`OPENUSD_STORM_AOV_EXECUTION_REQUIRED=1` and run
`RuntimePackageTests.StormPackagesExecuteBoundedAovsFromCleanNativeAotFeed` through the managed-test
runner. This opt-in gate packs the current six-package graph and executes an isolated NativeAOT
consumer, including the million-pixel AOV/identity case, detached conversion to disk-job images,
two-frame PNG/raw color/depth jobs and independently decoded EXR half-bit equality. It also
requires selected native color to refuse pre-selection HDR rather than silently changing selection.
Other hosts report an explicit skip; that skip is not native rendering evidence.

## Related documentation

- [Native build](native-build.md) covers the immutable per-RID installs consumed by package projects.
- [Rendering](rendering.md) covers backend activation and the hdSilk command-page path.
- [Shader pipeline](shader-pipeline.md) covers checked backend shader assets.
- [Testing](testing.md) covers package-only and release evidence gates.
