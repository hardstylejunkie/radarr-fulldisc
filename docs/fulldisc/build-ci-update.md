ROOT = `/volume1/.@plugins/AppCentral/entware/opt/tmp/claude-1000/-volume1-projects-homelab/d751d8ee-1cc9-4b4f-9291-9539dcc70d01/scratchpad/radarr-src` (git: branch `develop`, HEAD `c3f0654`). All paths below are ROOT-relative; prepend ROOT for absolute.

# 1. build.sh, SDK, node/yarn

`build.sh` flags (`build.sh:307-362`): `--backend`, `--frontend`, `--packages`, `--installer`, `--lint`, `--all`, `-r|--runtime <RID>`, `-f|--framework <TFM>`, `--enable-extra-platforms[-in-sdk]` (freebsd only). No args → BACKEND+FRONTEND+PACKAGES+LINT all YES (`build.sh:296-305`).

- Folders (`build.sh:4-6`): `_output`, `_tests`, `_artifacts`. MSBuild redirects: `src/Directory.Build.props:45-52` — intermediates → `_temp/`, Radarr projects → `_output/`, tests → `_tests/`, updater → `_output/Radarr.Update/`. Webpack UI → `_output/UI` (`frontend/build/webpack.config.js:18,67`).
- Backend (`build.sh:62-88`): `dotnet msbuild -restore src/Radarr.sln -p:SelfContained=True -p:Configuration=Release -p:Platform=Posix -t:PublishAllRids`; **`-p:RuntimeIdentifiers=$RID` when `-r` given** (`build.sh:84`) — this is the single-RID escape hatch. Self-contained, so no .NET runtime needed in the image.
- Packaging (`build.sh:104-146`): `PackageFiles` copies `_output/$framework/$runtime/publish/*` → `_artifacts/$runtime/$framework/Radarr/`, plus `_output/Radarr.Update/.../publish` → `Radarr/Radarr.Update`, plus `_output/UI`, plus `LICENSE`. `PackageLinux` then deletes `ServiceInstall/Uninstall*` and `Radarr.Windows.*` and copies `Radarr.Mono.*`, `Mono.Posix.NETStandard.*`, `libMonoPosixHelper.*` into `Radarr.Update`.
- RIDs: declared `src/Directory.Build.props:11` (`win-x64;win-x86;osx-x64;osx-arm64;linux-x64;linux-musl-x64;linux-arm;linux-musl-arm;linux-arm64;linux-musl-arm64`); packaged loop `build.sh:415-424`. TFM is `net8.0` everywhere.
- **build.sh never makes a tarball.** Tarballs are Azure `ArchiveFiles@2` tasks: `azure-pipelines.yml:305-311` produces `Radarr.$(buildName).linux-core-x64.tar.gz` from `_artifacts/linux-x64/net8.0` (musl variant at `:313-319`). Fork must do `tar czf` itself — equivalent one-liner: `tar -czf Radarr.<ver>.linux-core-x64.tar.gz -C _artifacts/linux-x64/net8.0 Radarr` (tarball root dir is `Radarr/`, which is why hotio/LSIO use `--strip-components=1`).
- Version injection (`build.sh:18-26`): if env `RADARRVERSION` set, `sed` rewrites `<AssemblyVersion>` and sets `<AssemblyConfiguration>` from env `BUILD_SOURCEBRANCHNAME`. Called at `build.sh:372` and `:411`. **`AssemblyConfiguration` becomes `BuildInfo.Branch` at runtime** (`src/NzbDrone.Common/EnvironmentInfo/BuildInfo.cs:18-26`).
- Executable bits are set post-package in CI, not by build.sh (`azure-pipelines.yml:~253`: `find . -name "Radarr" -exec chmod a+x {}`). Your Dockerfile must chmod.
- SDK: `global.json` → `8.0.421`; same pin at `azure-pipelines.yml:18`. Node/Yarn: `package.json:156-159` volta pin `node 20.11.1`, `yarn 1.22.19`; CI uses `nodeVersion: '20.X'` (`azure-pipelines.yml:19`). Yarn install is `--frozen-lockfile` (`build.sh:93`). Devcontainer confirms dotnet 8.0 + node 20 (`.devcontainer/devcontainer.json`).

# 2. CI

`.github/workflows/` contains **only** repo-hygiene bots: `close_invalid_issues.yml`, `label-actions.yml`, `labeler.yml`, `lock.yml`. **There is no upstream GitHub Actions build path — nothing reusable.** All real CI is Azure DevOps (`azure-pipelines.yml`, 1251 lines): stages Setup (`:44`), Build_Backend (`:69`, 3-OS matrix), Build_Frontend (`:~155`), Installer, Packages (`:~230` — downloads `WindowsBackend`+`WindowsFrontend` artifacts into `_output`, runs `./build.sh --packages`), Unit_Test, plus Sentry sourcemap upload (`:360-395`). Version = `majorVersion 6.4.2` + Azure counter (`azure-pipelines.yml:12-15`). A fork must write its Actions workflow from scratch (sketch in §6) — trivial, since `build.sh --backend -r linux-x64 -f net8.0` + `--frontend` + `--packages -r linux-x64 -f net8.0` is the whole build.

# 3. Update mechanism (the critical fork hazard)

- Endpoint base: `src/NzbDrone.Common/Cloud/RadarrCloudRequestBuilder.cs:16` → `https://radarr.servarr.com/v1/`. `UpdatePackageProvider` hits `/update/{branch}` and `/update/{branch}/changes` (`src/NzbDrone.Core/Update/UpdatePackageProvider.cs:38,67`), passing os/arch/runtime/dbType, and `active=true|false` **only if analytics enabled** (`:48-52`, `:80-84`).
- Branch comes from config, not from the built assembly: `src/NzbDrone.Core/Update/UpdateCheckService.cs:25` → `_configFileProvider.Branch`, default `"master"` (`src/NzbDrone.Core/Configuration/ConfigFileProvider.cs:245`). So **a fork left on `BuiltIn` will happily download upstream Radarr `master`/`develop` tarballs and overwrite itself.** This is the #1 risk.
- Scheduled every 6h: `src/NzbDrone.Core/Jobs/TaskManager.cs:74-78` (`ApplicationCheckUpdateCommand`). Install path: `src/NzbDrone.Core/Update/InstallUpdateService.cs` (sandbox extract `:109-153`, exec `Radarr.Update` `:172`).
- **The clean neuter is the `package_info` file** — no code change needed. `src/NzbDrone.Core/Configuration/DeploymentInfoProvider.cs:33,39-56` reads `<StartUpFolder>/../package_info` **only when the binary dir is literally named `bin`**. Keys: `UpdateMethod`, `Branch`, `PackageVersion`, `PackageAuthor`, `PackageGlobalMessage`, `UpdateMethodMessage`. `UpdateMethod=docker` → `PackageUpdateMechanism=Docker` (≥`External`, `:107`), which:
  - forces config `UpdateMechanism` to Docker at startup (`src/NzbDrone.Core/Update/ConfigureUpdateMechanism.cs:39-48`),
  - forces config `Branch` to the `package_info` `Branch` value (`ConfigureUpdateMechanism.cs:50-59`),
  - makes `InstallUpdateService` refuse to install: `InstallUpdateService.cs:258-272` ("Update available, please use Docker to install"), and skips the update-available path at `:331-332`.
  So: install to `/app/radarr/bin/`, write `/app/radarr/package_info` with `UpdateMethod=docker` + `Branch=disc` + `PackageAuthor=...`. Self-update is then structurally impossible and the UI shows Docker as the mechanism (`frontend/src/Settings/General/UpdateSettings.js:36-47`).
- Belt-and-braces (still recommended, since the 6h *check* still fires and leaks a version ping): change `RadarrCloudRequestBuilder.cs:16` `Services` base URL to your own (or an unroutable host), or return a hardcoded `null` from `CheckUpdateService.AvailableUpdate()` (`UpdateCheckService.cs:23-26`). Note `Services` is used **only** by the update provider — grep shows no other consumer — so redirecting it is safe and does not touch TMDB (`:19`) or `api.radarr.video` metadata (`:23`), both of which you want to keep working.
- Env/config override (no rebuild): config XML `<Branch>` / `<UpdateMechanism>`, or env vars via `.AddEnvironmentVariables()` bound to section `Radarr:Update` (`src/NzbDrone.Host/Bootstrap.cs:113,259`; `src/NzbDrone.Common/Options/UpdateOptions.cs`) → **`Radarr__Update__Branch=disc`, `Radarr__Update__Mechanism=Docker`, `Radarr__Update__Automatically=false`** set in docker-compose. Also `Radarr__Log__AnalyticsEnabled=false`.
- Telemetry: (a) analytics flag `AnalyticsEnabled` default **true** (`ConfigFileProvider.cs:243`), consumed by `src/NzbDrone.Core/Analytics/AnalyticsService.cs:27` and only ever adds the `active` query param to the two update calls; (b) **Sentry crash reporting, hardcoded DSNs** `src/NzbDrone.Common/Instrumentation/NzbDroneLogger.cs:75,80-81` (`sentry.servarr.com/9|10|11`), gated at runtime by `src/NzbDrone.Core/Instrumentation/ReconfigureLogging.cs:110` = `RuntimeInfo.IsProduction && AnalyticsEnabled`. **A fork must disable this or it will spam upstream's Sentry with fork stack traces** — set `AnalyticsEnabled=false` (config/env) and/or blank the DSNs. Sentry MSBuild symbol upload is inert (empty org/token, `src/Directory.Build.props:103-122`).

# 4. Version / branding (minimal, API-safe)

- `BuildInfo.AppName = "Radarr"` (`src/NzbDrone.Common/EnvironmentInfo/BuildInfo.cs:29`) — surfaces in `/api/v3/system/status` `appName` (`src/Radarr.Api.V3/System/SystemResource.cs:11`) and as the default `InstanceName` (`src/NzbDrone.Core/Configuration/ConfigFileProvider.cs:295-302`). **Do not change `AppName`** — Prowlarr app-sync and other integrations key off it, and `ConfigFileProvider.cs:297` does a `Contains(BuildInfo.AppName)` check on instance name.
- Safe rebrand surface, all cosmetic: `<Product>`/`<Company>`/`<Copyright>` at `src/Directory.Build.props:72-74`; `InstanceName` via env `Radarr__App__InstanceName` or config (renders in UI title/notifications); frontend `frontend/src/index.ejs` + `frontend/src/login.html`; logos under `Logo/`. Version: set env `RADARRVERSION` before `./build.sh` (`build.sh:20-25`) — keep the upstream `6.4.x` major so Prowlarr/qBit version sniffing behaves; encode fork-ness in the 4th field or in `BUILD_SOURCEBRANCHNAME=disc` which lands in `BuildInfo.Branch`/`Release` and in `/system/status` `branch`. Also set `package_info` `PackageVersion=<fork ver>` + `PackageAuthor=hardstylejunkie` — those render in the UI and in `SystemResource.PackageVersion/PackageAuthor` (`SystemResource.cs:38`).
- API version stays `v3` (`src/Radarr.Api.V3/`) — do not touch; qBittorrent hook and Prowlarr both depend on it. Same DB schema/migrations means your existing `radarr.db` upgrades in place — but any *new* migration you add is one-way, so back up `/config` before first run.

# 5. How tarballs become images (verified)

**hotio** (`hotio/radarr/release/linux-amd64.Dockerfile`): `ARG UPSTREAM_IMAGE`/`UPSTREAM_TAG_SHA` (alpine base), `apk add libintl sqlite-libs icu-libs`, curl the tarball straight from `https://radarr.servarr.com/v1/update/${VERSION_BRANCH}/updatefile?version=…&os=linuxmusl&runtime=netcore&arch=x64`, extract to `${APP_DIR}/bin` with `--strip-components=1`, **delete `Radarr.Update`**, write `package_info` (PackageVersion / PackageAuthor / `UpdateMethod=docker` / Branch), `COPY` s6-overlay `run` scripts + `chmod +x`, `chmod -R u=rwX,go=rX`, `EXPOSE 7878`, `WEBUI_PORTS=7878/tcp`. User/volume/entrypoint inherited from the hotio base image (s6-overlay, PUID/PGID, `/config`).

**linuxserver** (`linuxserver/docker-radarr/master/Dockerfile`): `FROM ghcr.io/linuxserver/baseimage-alpine:3.24`, `ARG RADARR_RELEASE`, same `curl … os=linuxmusl&arch=x64` → `mkdir -p /app/radarr/bin` → `tar xzf … -C /app/radarr/bin --strip-components=1`, writes `package_info` with exactly `UpdateMethod=docker / Branch=${RADARR_BRANCH} / PackageVersion=${VERSION} / PackageAuthor=[linuxserver.io]`, `COPY root/ /` (s6 v3 service defs), `VOLUME /config`, `EXPOSE 7878`.

Key takeaways for the fork: **musl base ⇒ you must build the `linux-musl-x64` RID**; if you prefer a glibc base (`mcr.microsoft.com/dotnet/runtime-deps:8.0-jammy` or `debian:bookworm-slim` + `libicu`/`libsqlite3`/`libssl`), build `linux-x64`. Binaries are self-contained so no dotnet runtime layer is needed. `/app/radarr/bin/Radarr -nobrowser -data=/config` is the run command; the `bin` dir name is **load-bearing** for `package_info` detection.

# 6. Sketch: GitHub Actions → GHCR

```yaml
name: build
on: { push: { branches: [main] }, workflow_dispatch: }
env: { VERSION: 6.4.2.${{ github.run_number }}, IMAGE: ghcr.io/hardstylejunkie/radarr-disc }
jobs:
  build:
    runs-on: ubuntu-24.04
    permissions: { contents: read, packages: write }
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4   # reads global.json -> 8.0.421
        with: { global-json-file: global.json }
      - uses: actions/setup-node@v4
        with: { node-version: '20.11.1', cache: yarn }
      - run: yarn install --frozen-lockfile --network-timeout 120000
      - env: { RADARRVERSION: "${{ env.VERSION }}", BUILD_SOURCEBRANCHNAME: disc }
        run: |
          ./build.sh --backend  -f net8.0 -r linux-musl-x64
          ./build.sh --frontend
          ./build.sh --packages -f net8.0 -r linux-musl-x64
          find _artifacts -name Radarr -o -name Radarr.Update -o -name ffprobe | xargs -r chmod a+x
          tar -czf Radarr.disc.${VERSION}.linux-musl-core-x64.tar.gz -C _artifacts/linux-musl-x64/net8.0 Radarr
      - uses: docker/setup-buildx-action@v3
      - uses: docker/login-action@v3
        with: { registry: ghcr.io, username: ${{ github.actor }}, password: ${{ secrets.GITHUB_TOKEN }} }
      - uses: docker/build-push-action@v6
        with:
          context: .
          platforms: linux/amd64
          push: true
          build-args: VERSION=${{ env.VERSION }}
          tags: ${{ env.IMAGE }}:latest,${{ env.IMAGE }}:${{ env.VERSION }}
```

Dockerfile (repo root, consumes the tarball from build context — skip `--lint`, it costs ~2 min and upstream lint already passes):

```dockerfile
FROM ghcr.io/linuxserver/baseimage-alpine:3.22
ARG VERSION
RUN apk add --no-cache icu-libs sqlite-libs libintl
COPY Radarr.disc.*.linux-musl-core-x64.tar.gz /tmp/r.tgz
RUN mkdir -p /app/radarr/bin && tar xzf /tmp/r.tgz -C /app/radarr/bin --strip-components=1 \
 && rm -rf /tmp/r.tgz /app/radarr/bin/Radarr.Update \
 && printf 'PackageVersion=%s\nPackageAuthor=hardstylejunkie\nUpdateMethod=docker\nBranch=disc\n' "$VERSION" > /app/radarr/package_info \
 && chmod -R u=rwX,go=rX /app/radarr
COPY root/ /            # s6-rc.d svc-radarr/run -> exec /app/radarr/bin/Radarr -nobrowser -data=/config
VOLUME /config
EXPOSE 7878
```

`root/etc/s6-overlay/s6-rc.d/svc-radarr/run` = `#!/usr/bin/with-contenv bash` + `exec s6-setuidgid abc /app/radarr/bin/Radarr -nobrowser -data=/config` (LSIO base supplies PUID/PGID/`abc`, `/config` perms, and init). Copy LSIO's `root/` verbatim as the starting point.

# Recommendation (single x86_64 NAS, docker compose + watchtower)

1. **Build in GitHub Actions, one RID only** (`linux-musl-x64` if LSIO/alpine base, `linux-x64` if you prefer glibc). Skip `--lint`, skip Windows/macOS/arm/freebsd, skip unit-test packaging — cuts build from ~40 min to ~5.
2. **Neuter self-update via `package_info` `UpdateMethod=docker` + `Branch=disc`** (`DeploymentInfoProvider.cs:39-56` → `ConfigureUpdateMechanism.cs:39-59` → `InstallUpdateService.cs:258-272`). Belt-and-braces: point `RadarrCloudRequestBuilder.Services` (`RadarrCloudRequestBuilder.cs:16`) at a dead host so the 6h check can't reach upstream at all, and set `Radarr__Log__AnalyticsEnabled=false` + `Radarr__Update__Automatically=false` in compose to kill Sentry (`ReconfigureLogging.cs:110`).
3. **Rebrand minimally**: `<Product>Radarr Disc Edition</Product>` (`Directory.Build.props:72`), `Radarr__App__InstanceName=Radarr Disc`, `PackageAuthor` in `package_info`. Leave `BuildInfo.AppName`, api `v3`, port 7878, and the `6.4.2.x` version scheme untouched so Prowlarr and the qBittorrent hook keep working.
4. **Watchtower on `ghcr.io/hardstylejunkie/radarr-disc:latest`** is the update mechanism — it matches `UpdateMethod=docker` semantically, so the in-app updater stays correctly disabled. Tag both `:latest` and `:6.4.2.<run_number>` so you can pin/roll back; keep the version monotonic or watchtower's digest compare is your only signal.
5. **Volumes**: `/config` (existing radarr.db — back it up before first run of a fork that adds migrations), plus the media and download paths mounted **identically to the current container** so btrfs reflink import stays intra-filesystem (a cross-mount layout silently degrades your reflink to a full copy of a 40 GB disc folder).
6. Keep upstream `develop` as a git remote; rebase the disc feature branch periodically. Since the only files you must touch outside new code are `Directory.Build.props:72-74`, `RadarrCloudRequestBuilder.cs:16`, and `NzbDroneLogger.cs:75-81`, rebase conflicts stay near-zero.
