# Building PhantomDM

## Requirements

- .NET 10 SDK (the project targets `net10.0`; `global.json` pins the
  10.0.405 feature band with roll-forward to newer 10.0.x SDKs).
- Engine, CLI, media, native host, and tests build and run on Windows,
  Linux, and macOS.
- The WPF UI requires Windows to run; it cross-builds on Linux with
  `EnableWindowsTargeting` (already set in the project).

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

## Publish (self-contained Windows build)

```bash
dotnet publish src/PhantomDM.App -c Release -r win-x64 --self-contained true -o publish
dotnet publish src/PhantomDM.BrowserIntegration -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish-host
```

Copy `PhantomDM.NativeHost.exe` (plus `manifests/` and the install scripts)
next to `PhantomDM.exe`. The result runs on Windows 10/11 x64 with no .NET
installation. GitHub Actions does the same publish and uploads it as the
`PhantomDM-win-x64` artifact on every push.

## Installer

`installer/PhantomDM.iss` (Inno Setup 6) packages the publish folder,
registers the Native Messaging host for Chrome/Edge/Firefox, and offers a
keep-user-data option on uninstall. See `installer/README.md` for the exact
layout, extension-ID placeholders, and signing notes. The script has not
been compiled in the Linux dev environment (no `iscc` there).
