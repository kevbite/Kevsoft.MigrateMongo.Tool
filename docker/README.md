# Run Kevsoft.MigrateMongo in Docker

The `ghcr.io/kevbite/migrate-mongo` image lets you run MongoDB migrations without installing the tool on the host.
It has two variants:

| Image | Includes | Use it when |
|---|---|---|
| `ghcr.io/kevbite/migrate-mongo:<tag>` | .NET 11 SDK and .NET 10 runtime | You want the container to build and run your migrations project. |
| `ghcr.io/kevbite/migrate-mongo:<tag>-bundle` | The tool on Ubuntu chiseled: no .NET, shell or package manager | You have JavaScript or TypeScript migrations, or a prebuilt Linux bundle, and don't need an SDK in the image. |

Both variants support `linux/amd64` and `linux/arm64`. Releases publish version tags, such as `1.0.1`, and a moving
`latest` tag (or `latest-bundle`). Pin a version tag in deployment pipelines to control upgrades.

## Run a migrations project

Mount your repository at `/src`. The image starts in that directory, so `migrate-mongo.yaml` and the project path in
its `project` setting should be relative to your repository root. For example:

```yaml
project: src/MyApp.Migrations
mongodb:
  url: ${MONGODB_URL}
  databaseName: myapp
```

Set `MONGODB_URL` in the host environment or your CI secret store, then run:

```bash
docker run --rm \
  --mount "type=bind,source=$PWD,target=/src" \
  --user "$(id -u):$(id -g)" \
  --env MONGODB_URL \
  ghcr.io/kevbite/migrate-mongo:latest \
  up
```

On Linux `--user` is needed: the image builds your project and writes `bin` and `obj` into the mounted folder (see
[Users and mounted folders](#users-and-mounted-folders)). In PowerShell, use:

```powershell
docker run --rm `
  --mount "type=bind,source=$($PWD.Path),target=/src" `
  --env MONGODB_URL `
  ghcr.io/kevbite/migrate-mongo:latest `
  up
```

The SDK image contains .NET 11 and the .NET 10 runtime. It can build projects targeting supported frameworks, but a
`global.json` that pins an SDK not in the image will prevent the build.

## Run JavaScript or TypeScript migrations

A project whose `migrate-mongo.yaml` has `scripts` runs in the `-bundle` image, with no .NET, Node.js or
`npm install`. TypeScript runs as it is, without compiling:

```yaml
scripts: .   # holds migrations/ and collections/
mongodb:
  url: ${MONGODB_URL}
  databaseName: myapp
```

```bash
docker run --rm \
  --mount "type=bind,source=$PWD,target=/src" \
  --env MONGODB_URL \
  ghcr.io/kevbite/migrate-mongo:latest-bundle \
  up
```

To ship the migrations as an image, for a Kubernetes Job or similar, copy them in:

```dockerfile
FROM ghcr.io/kevbite/migrate-mongo:latest-bundle
COPY migrate-mongo.yaml ./
COPY migrations/ migrations/
COPY collections/ collections/
```

See the [Docker guide](https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/wiki/Docker#javascript-and-typescript-projects)
for `init` and `create` in the container and Docker Compose.

## Run a bundle

Build a bundle for the container's architecture on a machine with the tool and a .NET SDK:

```bash
migrate-mongo bundle -r linux-x64 -o out
```

Use `linux-arm64` when deploying on an ARM64 host. Mount the repository and pass the bundle to the `-bundle` image:

```bash
docker run --rm \
  --mount "type=bind,source=$PWD,target=/src" \
  --env MONGODB_URL \
  ghcr.io/kevbite/migrate-mongo:latest-bundle \
  up --env prod --runner ./out/MyApp.Migrations
```

Replace `MyApp.Migrations` with the executable name produced by your project. The config file can be in the working
directory or next to the bundle. This image cannot build a project; `up` needs the `--runner` bundle path.

## Users and mounted folders

Both images run as the non-root user `app` (UID 1654). `HOME` is `/tmp`, so the .NET CLI and NuGet can write there
whichever user the container runs as.

On Linux a mounted folder keeps its host owner and permissions, so `app` can read your repository but not write to it.
Run as yourself, with `--user "$(id -u):$(id -g)"`, whenever the container writes to the mount: builds in the SDK
image, and `init` and `create`. What it writes is then yours. Commands that only read, such as `up` in the `-bundle`
image, work as `app`. Docker Desktop on macOS, and on Windows for a folder on a Windows drive, lets the container write
to the mount whatever its user.

To run as root, pass `--user root`, or set `USER root` in an image built from these. The `-bundle` image has no shell or
package manager.

## Connect to MongoDB

`localhost` inside the container refers to the container, not the host. If MongoDB runs on the host, use
`host.docker.internal` in the connection string on Docker Desktop. On Linux, add
`--add-host host.docker.internal:host-gateway` to `docker run`, or use host networking. If MongoDB runs in Docker
Compose, connect to its service name on the shared network instead.

For the full command reference and migration project setup, see the
[project README](https://github.com/kevbite/Kevsoft.MigrateMongo.Tool#readme) and
[Docker guide](https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/wiki/Docker).
