Every release is built by the repository's release workflow on GitHub Actions, from a version tag on `main`. As it
builds, it records *build provenance* for what it publishes: an attestation, signed through Sigstore with a certificate
GitHub Actions issues to that workflow run, saying which repository, workflow, commit and tag produced a file with a
given SHA-256 digest. This page shows how to check a download against it.

You need the [GitHub CLI](https://cli.github.com/) 2.49 or later, which has `gh attestation`, signed in with
`gh auth login`.

## What a pass means

`gh attestation verify` passes when the file's digest is in an attestation whose signature and certificate check out,
and the certificate was issued to a workflow in `kevbite/Kevsoft.MigrateMongo.Tool`. With `--signer-workflow` it must
also be the release workflow. The output names the workflow run's commit and tag.

So a pass means the file is exactly what that workflow built from that commit. It doesn't mean the code is free of bugs
or vulnerabilities, and it doesn't check that the tag is the version you meant to get: compare the tag in the output with
the one you asked for.

## The standalone binary

The archives on [GitHub Releases](https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/releases) are what the
[install scripts](./Installation.md#without-net) download:

```bash
gh release download v1.2.0 -R kevbite/Kevsoft.MigrateMongo.Tool -p migrate-mongo-linux-x64.tar.gz
gh attestation verify migrate-mongo-linux-x64.tar.gz -R kevbite/Kevsoft.MigrateMongo.Tool \
  --signer-workflow kevbite/Kevsoft.MigrateMongo.Tool/.github/workflows/release.yml
```

The install scripts check the archive against `SHA256SUMS`, which they download from the same place. That catches a
damaged download, not a tampered release: someone who could change the archive could change `SHA256SUMS` too. The
scripts only use HTTPS, with TLS 1.2 or later, redirects included.

To check an install script before you run it (releases after 1.1.0):

```bash
curl --proto '=https' --tlsv1.2 -fsSLO https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/releases/latest/download/install.sh
gh attestation verify install.sh -R kevbite/Kevsoft.MigrateMongo.Tool \
  --signer-workflow kevbite/Kevsoft.MigrateMongo.Tool/.github/workflows/release.yml
sh install.sh
```

`install.ps1` and `SHA256SUMS` are attested the same way.

## Docker images

Each image is attested by the digest of its image index, and the attestation is stored next to it in the registry.
A tag can be moved, even between two commands, but a digest can't. So resolve the tag to its digest first, verify that
digest, and deploy that same digest:

```bash
digest="$(docker buildx imagetools inspect ghcr.io/kevbite/migrate-mongo:1.2.0 --format '{{json .Manifest.Digest}}' | tr -d '"')"
gh attestation verify "oci://ghcr.io/kevbite/migrate-mongo@$digest" -R kevbite/Kevsoft.MigrateMongo.Tool \
  --signer-workflow kevbite/Kevsoft.MigrateMongo.Tool/.github/workflows/release.yml
docker run --rm "ghcr.io/kevbite/migrate-mongo@$digest" version
```

The bundle image (`1.2.0-bundle`) is checked the same way. Use the image by that digest
(`ghcr.io/kevbite/migrate-mongo@sha256:…`) wherever you deploy it, so you keep running what you checked; verifying the
tag and then looking up its digest separately could give you an image that was never verified.

## NuGet packages

nuget.org adds its own repository signature to every package it serves, which changes the file, so the copy you get
from nuget.org has a digest no attestation covers. The packages as they were built, `.nupkg` and `.snupkg`, are
attached to each GitHub release (releases after 1.1.0), and those can be checked:

```bash
gh release download v1.2.0 -R kevbite/Kevsoft.MigrateMongo.Tool -p 'Kevsoft.MigrateMongo.Runner.1.2.0.nupkg'
gh attestation verify Kevsoft.MigrateMongo.Runner.1.2.0.nupkg -R kevbite/Kevsoft.MigrateMongo.Tool \
  --signer-workflow kevbite/Kevsoft.MigrateMongo.Tool/.github/workflows/release.yml
```

`dotnet nuget verify --all <package>` checks something else: that a package from nuget.org carries nuget.org's
signature, so it hasn't changed since nuget.org received it.

## npm packages

The npm packages are published with npm's trusted publishing, which records their provenance with npm. In a project
that has installed `@kevsoft/migrate-mongo`:

```bash
npm audit signatures
```

It checks the registry's signatures and the provenance attestations of the installed packages, and lists any that
don't have them.

## See also

- [Installation](./Installation.md)
- [Docker](../guides/Docker.md)
- [Security policy](https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/security/policy)
