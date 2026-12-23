# Building PhantomDM

## Requirements

- .NET 10 SDK (the project targets `net10.0`; `global.json` pins the
  10.0.405 feature band with roll-forward to newer 10.0.x SDKs).
- Phase 1 (engine, CLI, tests) builds and runs on Windows, Linux, and macOS.
- The Phase 2 WPF UI will require Windows to run, and Windows (or
  `EnableWindowsTargeting`) to build.

## Build

```bash
dotnet build PhantomDM.sln
```

## Test

```bash
dotnet test PhantomDM.sln
```

The test suite runs against an in-process HTTP simulation
(`SimulatedHttpServer`, an `HttpMessageHandler` in the test project) and
needs no sockets and no external network. It covers
single/multi-segment downloads verified by SHA-256,
no-Range fallback, pause + resume with a fresh engine instance, changed-file
rejection on resume, retry after HTTP 503, HTTP 404 handling, Arabic file
names, chunked responses without Content-Length, SHA-256 mismatch handling,
redirect probing, and repository seeding/settings.

## Run the Phase 1 CLI

```bash
dotnet run --project src/PhantomDM.Cli -- download <url> --out <dir> --connections 8
dotnet run --project src/PhantomDM.Cli -- list
dotnet run --project src/PhantomDM.Cli -- resume <download-id>
```

The SQLite database defaults to
`%LOCALAPPDATA%\PhantomDM\phantomdm.db` on Windows and
`~/.local/share/PhantomDM/phantomdm.db` on Linux; override with `--db <path>`.

## Publish (later phases)

Self-contained Windows publishing and the installer are Phase 6 work. The
intended command shape is:

```bash
dotnet publish src/PhantomDM.App -c Release -r win-x64 --self-contained true
```

That project does not exist until Phase 2, so do not run this yet.
