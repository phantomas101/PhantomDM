# PhantomDM Native Messaging host

`PhantomDM.NativeHost.exe` is the bridge between the PhantomDM browser
extensions (Chrome / Edge / Firefox) and the PhantomDM app.

## How it works

- The browser launches the host and speaks Native Messaging over
  stdin/stdout: 4-byte little-endian length-prefixed UTF-8 JSON.
- Messages in: `ping`, `download-request`, `media-detected`, `link-grabber`.
- The host validates each message (http/https URLs only, size/list caps,
  `Cookie`/`Authorization` headers stripped and never stored or logged),
  then forwards it to the running app over the named pipe
  `PhantomDM.MediaInbox` (newline-delimited JSON, one message per line).
- If the app is not running, messages are spooled as `*.json` files in
  `%LocalAppData%\PhantomDM\inbox\` for the app to pick up on next start,
  and the extension is told `{ok:true, queued:true}`.
- Every message gets a reply: `{ok:true, ...}` or `{ok:false, error:"..."}`.
  Malformed input gets an error reply; the host does not crash-loop.

## Install (Windows)

From the folder containing `PhantomDM.NativeHost.exe`, the `manifests\`
folder, and these scripts:

```bat
install-native-host.bat <extension-id>
```

or in PowerShell:

```powershell
.\install-native-host.ps1 -ExtensionId <extension-id>
```

`<extension-id>` is the Chrome/Edge extension id (32 letters, from
`chrome://extensions`) or the Firefox add-on id. The script writes the host
manifests to `%LocalAppData%\PhantomDM\nativehost\` and registers them under
HKCU (current user only — no admin rights needed):

- Chrome: `HKCU\Software\Google\Chrome\NativeMessagingHosts\com.phantomdm.nativehost`
- Edge: `HKCU\Software\Microsoft\Edge\NativeMessagingHosts\com.phantomdm.nativehost`
- Firefox: `HKCU\Software\Mozilla\NativeMessagingHosts\com.phantomdm.nativehost`

Each registry key's default value points at the generated manifest JSON.
Use `-ChromeOnly` / `-EdgeOnly` / `-FirefoxOnly` to register one browser,
`-HostPath` if the exe lives elsewhere, and `-Uninstall` to remove the keys.
Restart the browser after registering.

## Manual registration

1. Copy `manifests\com.phantomdm.nativehost.<browser>.json` somewhere stable.
2. Replace `__HOST_PATH__` with the full path to `PhantomDM.NativeHost.exe`
   (escape backslashes as `\\` in JSON) and `__EXTENSION_ID__` with the
   extension id.
3. Create the registry key above for your browser and set its default value
   to the full path of that manifest file.
4. Restart the browser.

## Notes

- The host never downloads anything itself and never stores credentials.
- Spool files in `%LocalAppData%\PhantomDM\inbox\` are plain JSON; the app
  deletes each file after importing it.
