# Images for ghcr.io/kevbite/migrate-mongo, built from the prebuilt Native AOT binaries so no step runs under
# emulation. The build context needs bin/<amd64|arm64>/migrate-mongo (see .github/actions/docker-images, which CI and
# the release both build them with).
#
#   tool   (default)   the .NET 11 SDK plus the .NET 10 runtime: builds your migrations project on any supported
#                      target framework (net10.0 the floor, net11.0) and runs it.
#   bundle             no .NET and no shell (Ubuntu chiseled): drives a bundle (`up --runner ./bundle/Migrations`), or
#                      runs JavaScript migrations itself, on a machine without .NET.
#
# Every base image is pinned by tag and by the digest of its image index (the multi-platform manifest list), so a
# build always starts from the same bytes on both platforms. Dependabot (.github/dependabot.yml) proposes a new digest
# when Microsoft republishes a tag. To update one by hand, take the index digest of the same tag:
#
#   docker buildx imagetools inspect mcr.microsoft.com/dotnet/sdk:11.0-resolute --format '{{json .Manifest.Digest}}'
#
# Both images run as app (UID 1654), the non-root user Microsoft's images define, and set HOME to /tmp: that's
# writable by every user, so the .NET CLI home and the NuGet packages folder (both under HOME) work for app and for
# any UID given with --user, which has no home of its own. See wiki/guides/Docker.md for mounted folders.

# The .NET 10 runtime the tool image adds, as a stage of its own so it's pinned and updated like the others.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-resolute@sha256:22a5d2276b92021c21595dd32bd5de18c95e5f5046478e40d1b4badca060370f AS dotnet10

# chiseled-extra rather than chiseled for ICU and time zones, which a bundle (a self-contained .NET app) uses.
FROM mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled-extra@sha256:511cb28cc66a44f7dcc6a12e9d49e6d4373f9a6ad29720074d4ab2be06a693ed AS bundle
ARG TARGETARCH
COPY --chmod=755 bin/${TARGETARCH}/migrate-mongo /usr/local/bin/migrate-mongo
ENV HOME=/tmp
WORKDIR /src
# Numeric, so a platform that refuses root (Kubernetes' runAsNonRoot) can check it.
USER 1654
ENTRYPOINT ["migrate-mongo"]

FROM mcr.microsoft.com/dotnet/sdk:11.0-resolute@sha256:df45bb838cf806ad4436aac1bf2246187824dd6b87c7c6d08b35238a33a57112 AS tool
# The 11 SDK can build any supported target, but ships only the 11 runtime. Add the 10 runtime (the floor) so the
# image also runs net10.0 output. Both images are resolute (Ubuntu 26.04) so the copied runtime matches the SDK's glibc.
COPY --from=dotnet10 /usr/share/dotnet/shared /usr/share/dotnet/shared
ARG TARGETARCH
COPY --chmod=755 bin/${TARGETARCH}/migrate-mongo /usr/local/bin/migrate-mongo
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    HOME=/tmp
WORKDIR /src
USER 1654
ENTRYPOINT ["migrate-mongo"]
