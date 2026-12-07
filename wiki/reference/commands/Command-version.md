Prints the tool's version, platform and runtime, and the MongoDB.Driver it carries. Tool only.

```
$ migrate-mongo version
migrate-mongo/0.2.0 (linux-x64; aot) MongoDB.Driver/3.14.1
```

`aot` means the Native AOT build, which needs no .NET runtime. A framework-dependent build shows the .NET runtime it's
running on instead, e.g. `migrate-mongo/0.2.0 (win-x86; .NET 10.0.12) MongoDB.Driver/3.14.1`.

The tool runs JavaScript and TypeScript migrations itself, with the MongoDB.Driver shown here: a recent release, newer
than the oldest one the libraries support. It's also the version `migrate-mongo init` puts in a new C# project.

The versions of the library, driver and runtime in your migrations project are printed on the `Runner:` line when any
other command builds and runs it.
