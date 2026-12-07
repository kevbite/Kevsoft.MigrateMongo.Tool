# Security policy

## Reporting a vulnerability

Please don't report a vulnerability in a public issue, pull request or discussion. Report it privately through GitHub
instead: on the repository's **Security** tab choose **Report a vulnerability**, or go straight to
<https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/security/advisories/new>. Only you and the maintainers can see the
report. If the button isn't there, open an issue that only asks for a private way to report, with no details.

A useful report says:

- the version and how you got it: the .NET tool, the standalone binary, a Docker image, the npm package, or one of the
  libraries;
- what someone can do and what they need first: control of a migration script, the config, the network between the tool
  and the database, a shell on the same machine;
- how to reproduce it, as small as you can make it;
- any logs or output, with real connection strings, passwords and keys removed.

## What happens next

The maintainers will reply to say the report has arrived, look into it, and tell you whether they treat it as a
vulnerability and why. A fix is worked on privately and released, and then a GitHub security advisory is published, with
credit to you if you want it. Please keep the details private until then. This is a project maintained in spare time,
so there are no promised response or fix times, but every report is answered.

## Supported versions

Only the latest release gets security fixes, in a new release. Upgrade to it to get them.

## Scope

How far the tool trusts migrations is set out in the
[trust model](wiki/concepts/JavaScript-Runtime.md#trust-model). In short:

**Vulnerabilities**, for example:

- a JavaScript or TypeScript migration getting past the script sandbox: reading or writing a file outside its scripts
  folder, opening a network connection of its own, starting a process, reading environment variables or reaching .NET;
- a password, key or token from the config ending up in the tool's output, its logs, its error messages or the history
  it stores in the database;
- a way to change a published binary, package, image or install script that the checks in
  [Verifying Downloads](wiki/getting-started/Verifying-Downloads.md) don't catch.

**Not vulnerabilities**:

- a migration doing what its database connection allows, such as dropping a collection or reading every document:
  migrations run with the connection's rights, so give the tool a database user with only the roles it needs;
- anything a C# migrations project does: it's ordinary .NET code that runs with your rights
  ([C# migrations](wiki/concepts/JavaScript-Runtime.md#c-migrations));
- anything that first needs someone to change your migrations, config, project or the installed tool, who could run
  their own code already;
- a migration using a lot of time or memory: there are no limits by design, and cancelling the run stops it;
- a vulnerability in a dependency that this project's code can't reach. Report those to the dependency; tell us if
  you think we're affected.

## Checking what you download

Releases carry build provenance for the binaries, install scripts, NuGet packages and Docker images.
[Verifying Downloads](wiki/getting-started/Verifying-Downloads.md) has the commands and what a pass means.
