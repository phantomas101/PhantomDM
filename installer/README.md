# PhantomDM installer

Inno Setup 6 script (`PhantomDM.iss`) that installs PhantomDM to
Program Files, creates Start-menu (and optional desktop) shortcuts,
registers the Native Messaging host with Chrome/Edge/Firefox, and offers
an optional launch after install.

> Status: **not yet compiled or tested** — Inno Setup (`iscc`) is not
> available in the Linux development environment. The script was written
> and reviewed carefully; first compile + install/upgrade/uninstall test
> must happen on Windows.

## 1. Publish the app first

The installer packages a self-contained publish folder. Expected layout
(the two executables **side by side** is required — the extension talks
to `PhantomDM.NativeHost.exe`, which forwards to the app):

```text
publish\win-x64\
├── PhantomDM.exe                 (WPF app)
├── PhantomDM.NativeHost.exe      (Native Messaging host)
└── ... .NET runtime / app files from the self-contained publish ...
```

Publish commands (project names per the solution; adjust if they change):

```powershell
dotnet publish src\PhantomDM.App -c Release -r win-x64 --self-contained true -o publish\win-x64
dotnet publish src\PhantomDM.NativeHost -c Release -r win-x64 --self-contained true -o publish\win-x64
```

Both publishes target the same folder; the second must not delete the
first one's output (plain `dotnet publish -o` does not clean the folder).
If single-file publishing is adopted later, keep the two exes as separate
files with exactly these names — the host registration points at
`PhantomDM.NativeHost.exe` by path.

## 2. Build the installer

Requires [Inno Setup 6](https://jrsoftware.org/isinfo.php) on Windows.

```powershell
cd installer
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" PhantomDM.iss
```

Output: `installer\Output\PhantomDM-Setup-<version>.exe`.

Useful overrides:

```powershell
ISCC.exe /DMyAppVersion=0.2.0 PhantomDM.iss
ISCC.exe /DPublishDir=..\some\other\publish PhantomDM.iss
ISCC.exe /DChromeExtensionId=<id> /DEdgeExtensionId=<id> PhantomDM.iss
```

The script refuses to compile if `PhantomDM.exe` or
`PhantomDM.NativeHost.exe` is missing from the publish folder, with a
message saying what to do.

## Native host registration — what the installer does

At the end of install, the script writes three host manifests into
`%ProgramFiles%\PhantomDM\native-host\` with the real installed exe path:

| File | Browser | Allow-list |
| --- | --- | --- |
| `com.phantomdm.host.chrome.json` | Chrome | `allowed_origins: ["chrome-extension://<id>/"]` |
| `com.phantomdm.host.edge.json` | Edge | `allowed_origins: ["chrome-extension://<id>/"]` |
| `com.phantomdm.host.firefox.json` | Firefox | `allowed_extensions: ["phantomdm@phantomas101"]` |

and points each browser's per-user registry key at its manifest:

```text
HKCU\Software\Google\Chrome\NativeMessagingHosts\com.phantomdm.host
HKCU\Software\Microsoft\Edge\NativeMessagingHosts\com.phantomdm.host
HKCU\Software\Mozilla\NativeMessagingHosts\com.phantomdm.host
```

**Chrome/Edge extension ID caveat:** until the extension is published to
the Chrome Web Store / Edge Add-ons (which assigns a stable ID), the
installer writes the placeholder `REPLACE_WITH_..._EXTENSION_ID`. For an
unpacked (developer-mode) install, open the extension's options page,
copy the shown Extension ID, and replace the placeholder in the matching
JSON file, then restart the browser. Once store IDs exist, bake them in
via `/DChromeExtensionId=` at compile time (or edit the defaults in the
`.iss`). Firefox needs no such step: its ID is fixed in the manifest.

**Multi-user caveat:** registration is per-user (`HKCU`). With an
elevated install this is the account that launched setup; other Windows
users on the same PC won't have the browser integration until the keys
exist under their `HKCU` too. Options if this matters later: register
under `HKLM` instead (Chrome/Edge/Firefox all honour machine-wide keys),
or have the app re-register for the current user on first run.

## Upgrades and uninstall

- **Upgrade:** same `AppId`, files replaced in place. Settings, the
  SQLite database and history live in `%LocalAppData%\PhantomDM`, outside
  the install folder, so they are preserved untouched.
- **Uninstall:** removes program files, shortcuts, registry keys and the
  host manifests. It then asks whether to **keep** `%LocalAppData%\PhantomDM`
  (settings/history); choosing No deletes it permanently. Silent
  uninstalls always keep user data.
- No `LICENSE` file exists in the repo yet, so the wizard shows no
  licence page; the `.iss` has the `LicenseFile` line ready to uncomment.

## Code signing

The setup exe (and ideally both app exes) should be Authenticode-signed
before public distribution; unsigned installers trigger Windows
SmartScreen warnings. Signing needs a code-signing certificate (or a
service such as Azure Trusted Signing) and is done outside this script:
sign `PhantomDM.exe`/`PhantomDM.NativeHost.exe` before compiling the
installer, then sign `PhantomDM-Setup-<version>.exe` afterwards, e.g.
with `signtool sign /fd SHA256 /tr <timestamp-url> /td SHA256 <file>`.
No certificate exists yet — this is a release-time step, noted here so it
is not forgotten.
