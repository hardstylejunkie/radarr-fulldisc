# Dev notes (building on the NAS)

All builds run in containers. Two flags are load-bearing on this box:

- `--network host` — dockerd runs with `--iptables=false`, so default-bridge containers
  have **no outbound network**; NuGet restore fails with NU1301 without it.
- `-p:SolutionDir=/src/src/` — `Directory.Build.props` references `$(SolutionDir)stylecop.json`;
  without it ~500 bogus SA1200 errors flood from every project.

```sh
SRC=/volume1/projects/radarr-fulldisc
NUGET=<some persistent dir>   # cache mount, or restores take ~10 min each run

# Unit tests (full suite ~80s once cached)
docker run --rm --network host -v $SRC:/src -w /src -v $NUGET:/root/.nuget \
  mcr.microsoft.com/dotnet/sdk:8.0 \
  dotnet test src/NzbDrone.Core.Test/Radarr.Core.Test.csproj -p:SolutionDir=/src/src/ \
  --logger "console;verbosity=minimal"    # add --filter FullyQualifiedName~Disc for the disc subset

# Frontend
docker run --rm --network host -v $SRC:/src -w /src node:20.11.1 \
  sh -c "yarn install --frozen-lockfile && yarn lint && yarn build"

# Full package + local image (ORDER MATTERS: --backend cleans _output,
# so the frontend build must come after it, before --packages)
docker run --rm --network host -v $SRC:/src -w /src -v $NUGET:/root/.nuget \
  -e RADARRVERSION=6.4.2.0 -e BUILD_SOURCEBRANCHNAME=fulldisc \
  mcr.microsoft.com/dotnet/sdk:8.0 ./build.sh --backend -f net8.0 -r linux-musl-x64
docker run --rm --network host -v $SRC:/src -w /src node:20.11.1 yarn build
docker run --rm -v $SRC:/src -w /src -v $NUGET:/root/.nuget \
  -e RADARRVERSION=6.4.2.0 -e BUILD_SOURCEBRANCHNAME=fulldisc \
  mcr.microsoft.com/dotnet/sdk:8.0 bash -c \
  "./build.sh --packages -f net8.0 -r linux-musl-x64 && \
   find _artifacts -name Radarr -type f -exec chmod a+x {} \; && \
   mkdir -p artifacts && \
   tar -czf artifacts/Radarr.6.4.2.0.linux-musl-core-x64.tar.gz -C _artifacts/linux-musl-x64/net8.0 Radarr"
docker build -t radarr-fulldisc:smoke --build-arg VERSION=6.4.2.0 .

# build.sh version-stamps Directory.Build.props and the osx Info.plist in place -
# restore them before committing: git checkout -- src/Directory.Build.props distribution/
```

Sandboxed smoke instance (config copied from prod, media read-only, cannot grab):

```sh
docker run -d --name radarr-fulldisc-test --network media --ip 172.18.0.99 -p 7879:7878 \
  -e PUID=1000 -e PGID=1000 -e TZ=America/New_York \
  -e Radarr__Update__Mechanism=Docker -e Radarr__Update__Branch=fulldisc \
  -e Radarr__Update__Automatically=false -e Radarr__Log__AnalyticsEnabled=false \
  -v /volume1/docker/radarr-fulldisc-test:/config -v /volume1/data:/data:ro \
  radarr-fulldisc:smoke
# then IMMEDIATELY disable all indexers + download clients via the API before RSS fires
```
