`ghcr.io/kevbite/migrate-mongo` runs the tool without installing anything but Docker. Images are `linux/amd64` and
`linux/arm64`, tagged with the version (`0.2.0`, `0.2`, `0`) and `latest`, and the same with `-bundle` on the end
(`0.2.0-bundle`, `latest-bundle`). Pin a version in real pipelines.

## Which image

| Image | Contains | Use it to |
|---|---|---|
| `ghcr.io/kevbite/migrate-mongo:<version>` | The tool on the .NET 11 SDK. | Build and run your migrations project, like the installed tool. A `global.json` that pins an older SDK won't work in it. |
| `ghcr.io/kevbite/migrate-mongo:<version>-bundle` | The tool on Ubuntu chiseled: no .NET, no shell and no package manager. | Run [bundles](./Bundles.md) with `--runner`, or [JavaScript migrations](./JavaScript-Migrations.md#running-in-docker). It can't build a project, so with a `project` and without `--runner` it stops and asks for one. |

## Running it

The working directory is `/src`, so mount your repository there. Pass connection variables with `-e`.

### With the SDK image

The SDK image builds your project in the mount, so on Linux run it as yourself (see
[users and mounted folders](#users-and-mounted-folders)):

```bash
docker run --rm -v "$PWD:/src" --user "$(id -u):$(id -g)" \
  -e PROD_MONGODB_URL ghcr.io/kevbite/migrate-mongo:0.2.0 up --env prod
```

### With JavaScript or TypeScript migrations

Use the `-bundle` image: the tool runs [JavaScript and TypeScript migrations](#javascript-and-typescript-projects)
itself, so it needs neither .NET nor Node.js.

```bash
docker run --rm -v "$PWD:/src" -e PROD_MONGODB_URL \
  ghcr.io/kevbite/migrate-mongo:0.2.0-bundle up --env prod
```

### With a bundle

```bash
docker run --rm -v "$PWD:/src" -e PROD_MONGODB_URL \
  ghcr.io/kevbite/migrate-mongo:0.2.0-bundle up --env prod --runner ./out/MyApp.Migrations
```

The bundle must be built for Linux (`-r linux-x64` or `-r linux-arm64`).

## Users and mounted folders

Both images run as `app` (UID 1654), not root. `HOME` is `/tmp`, so the .NET CLI and NuGet have somewhere to write
whichever user the container runs as, including a UID the image doesn't know.

On Linux, a mounted folder keeps the owner and permissions it has on the host, so `app` can read your repository but
can't write to it. Run the container as yourself with `--user "$(id -u):$(id -g)"` for anything that writes there:

- the SDK image, which builds your project and writes `bin` and `obj` next to it;
- `init` and `create`, which write files.

What they write is then owned by you. Commands that only read, such as `up` with JavaScript migrations or a bundle in the
`-bundle` image, work as `app` with no `--user`. Docker Desktop on macOS, and on Windows for a folder on a Windows drive,
lets the container write to a mounted folder whatever its user, so `--user` isn't needed there.

To run as root, as the images did before, pass `--user root`, or put `USER root` in an image built `FROM` one of them.
The `-bundle` image has no shell or package manager, so nothing can be installed in it; if you need more tools, build
your own image on another base and copy the `migrate-mongo` binary in.

## JavaScript and TypeScript projects

A project with [`scripts`](../reference/Configuration.md#project-and-connection) in its config runs entirely in the
`-bundle` image. `npm install` isn't needed: the `@kevsoft/migrate-mongo` package is only the tool and its types, and
TypeScript is run as it is, without compiling. Mount the folder holding `migrate-mongo.yaml` at `/src`:

```bash
alias migrate-mongo='docker run --rm -v "$PWD:/src" --user "$(id -u):$(id -g)" -e MONGODB_URL \
  ghcr.io/kevbite/migrate-mongo:0.2.0-bundle'

migrate-mongo status
migrate-mongo plan
migrate-mongo up
migrate-mongo down
```

`--user` lets `init` and `create` write to the folder on Linux, and leaves what they write owned by you; it can be left
out for commands that only read, such as `up` (see [users and mounted folders](#users-and-mounted-folders)).

### Setting up without Node.js

`init --js` and `init --ts` work in the image too:

```bash
migrate-mongo init --ts
migrate-mongo create AddEmailIndexToUsers
```

The database is named after the folder `init` runs in, which in the container is `src`, so set `databaseName` in
`migrate-mongo.yaml` afterwards. Type checking (`npm run typecheck`) and editor completion need the npm package, so
run `npm install` on a machine with Node.js for those.

### Docker Compose

```yaml
services:
  mongo:
    image: mongodb/mongodb-atlas-local:8.0
    ports: ["27017:27017"]
  migrate:
    image: ghcr.io/kevbite/migrate-mongo:0.2.0-bundle
    command: up
    volumes: [".:/src"]
    environment:
      MONGODB_URL: mongodb://mongo:27017/?directConnection=true
    depends_on:
      mongo:
        condition: service_healthy
```

`docker compose run --rm migrate` applies the migrations once MongoDB is up, and
`docker compose run --rm migrate status` runs any other command.

### An image with your migrations in it

For a Kubernetes Job, an ECS task or anything else that runs an image rather than mounting a folder, copy the scripts
into the `-bundle` image:

```dockerfile
FROM ghcr.io/kevbite/migrate-mongo:0.2.0-bundle
COPY migrate-mongo.yaml ./
COPY migrations/ migrations/
COPY collections/ collections/
# and any folders of shared helpers, e.g. COPY lib/ lib/
```

```bash
docker build -t myapp-migrations .
docker run --rm -e PROD_MONGODB_URL myapp-migrations up --env prod
```

The paths are for a config with `scripts: .`; copy the scripts folder to the same place relative to the config.

## Connecting to a database on your machine

Inside a container, `localhost` is the container itself. Use `host.docker.internal` (Docker Desktop), or
`--network host` on Linux.

## See also

- [Installation](../getting-started/Installation.md#docker)
- [Bundles](./Bundles.md)
- [JavaScript Migrations](./JavaScript-Migrations.md) and [TypeScript Migrations](./TypeScript-Migrations.md)
