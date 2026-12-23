; PhantomDM installer — Inno Setup 6 script.
;
; Build: publish the app first (see README.md in this folder for the exact
; expected layout), then compile this script with Inno Setup 6:
;   ISCC.exe PhantomDM.iss
; Overrides:  ISCC.exe /DMyAppVersion=0.2.0 /DPublishDir=..\publish\win-x64 PhantomDM.iss
;
; Status: written and reviewed, but NOT yet compiled/tested — Inno Setup
; was not available in the Linux development environment. First compile
; and install/uninstall/upgrade test must happen on Windows.

#define MyAppName "PhantomDM"
#ifndef MyAppVersion
  #define MyAppVersion "0.1.0"
#endif
#define MyAppPublisher "Ahmed Ali"
#define MyAppExeName "PhantomDM.exe"
#define NativeHostExeName "PhantomDM.NativeHost.exe"
#define NativeHostName "com.phantomdm.host"
; Firefox extension ID is fixed in the extension manifest
; (browser_specific_settings.gecko.id), so it can be baked in here.
#define FirefoxExtensionId "phantomdm@phantomas101"
; Chrome/Edge extension IDs are only stable once the extension is
; published to the Chrome Web Store / Edge Add-ons. Until then these are
; placeholders: after loading the unpacked extension, replace them with
; the real IDs shown on the extension options page (or pass
; /DChromeExtensionId=<id> /DEdgeExtensionId=<id> when compiling).
#ifndef ChromeExtensionId
  #define ChromeExtensionId "REPLACE_WITH_CHROME_EXTENSION_ID"
#endif
#ifndef EdgeExtensionId
  #define EdgeExtensionId "REPLACE_WITH_EDGE_EXTENSION_ID"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish\win-x64"
#endif

; Fail the compile early with a clear message if the publish output is
; not where the script expects it, instead of producing a broken setup.
#if !FileExists(AddBackslash(SourcePath) + PublishDir + "\" + MyAppExeName)
  #error Publish output not found. Publish PhantomDM first (see installer\README.md) or pass /DPublishDir=<folder containing PhantomDM.exe>.
#endif
#if !FileExists(AddBackslash(SourcePath) + PublishDir + "\" + NativeHostExeName)
  #error PhantomDM.NativeHost.exe not found in the publish folder. It must sit next to PhantomDM.exe.
#endif

[Setup]
; Keep this AppId stable forever so upgrades replace the old install.
AppId={{7E4B1C2A-9D3F-4A5B-8C6D-1E2F3A4B5C6D}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputDir=Output
OutputBaseFilename=PhantomDM-Setup-{#MyAppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
; No LICENSE file exists in the repo yet, so no licence page is shown.
; When one is added, uncomment the next line (path relative to this script):
;LicenseFile=..\LICENSE
; SetupIconFile=..\assets\Icons\PhantomDM.ico   ; enable once an .ico exists

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
; Arabic wizard translation ships with Inno Setup 6 as Arabic.isl in some
; distributions; enable if present in your Inno Setup Languages folder:
;Name: "arabic"; MessagesFile: "compiler:Languages\Arabic.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; Everything from the self-contained publish folder: PhantomDM.exe,
; PhantomDM.NativeHost.exe side by side, plus runtime files.
; User data/settings live in %LocalAppData%\PhantomDM (never in {app}),
; so upgrades replacing these files preserve settings automatically.
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Native Messaging host registration (per-user). Each browser reads the
; default value of its key as the path to the host manifest JSON, which
; [Code] below writes with the real installed exe path.
; Note: with an elevated (admin) install, HKCU refers to the account that
; launched setup. Other Windows users on the same PC would need the keys
; under their own HKCU (re-run setup, or the app can re-register on first
; run — coordinator decision). Chrome/Edge also honour the same keys
; under HKLM if a machine-wide registration is preferred later.
Root: HKCU; Subkey: "Software\Google\Chrome\NativeMessagingHosts\{#NativeHostName}"; ValueType: string; ValueName: ""; ValueData: "{app}\native-host\{#NativeHostName}.chrome.json"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Microsoft\Edge\NativeMessagingHosts\{#NativeHostName}"; ValueType: string; ValueName: ""; ValueData: "{app}\native-host\{#NativeHostName}.edge.json"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Mozilla\NativeMessagingHosts\{#NativeHostName}"; ValueType: string; ValueName: ""; ValueData: "{app}\native-host\{#NativeHostName}.firefox.json"; Flags: uninsdeletekey

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent unchecked

[UninstallDelete]
; Host manifests are written by [Code], so the uninstaller does not track
; them as installed files; remove them explicitly.
Type: filesandordirs; Name: "{app}\native-host"

[Code]
function JsonEscapePath(Path: String): String;
begin
  Result := Path;
  StringChangeEx(Result, '\', '\\', True);
end;

procedure WriteHostManifest(FileName, AllowedKey, AllowedValue: String);
var
  ManifestDir, ExePath, Content: String;
begin
  ManifestDir := ExpandConstant('{app}\native-host');
  ForceDirectories(ManifestDir);
  ExePath := ExpandConstant('{app}\{#NativeHostExeName}');
  Content :=
    '{' + #13#10 +
    '  "name": "{#NativeHostName}",' + #13#10 +
    '  "description": "PhantomDM native messaging host",' + #13#10 +
    '  "path": "' + JsonEscapePath(ExePath) + '",' + #13#10 +
    '  "type": "stdio",' + #13#10 +
    '  "' + AllowedKey + '": ["' + AllowedValue + '"]' + #13#10 +
    '}' + #13#10;
  SaveStringToFile(ManifestDir + '\' + FileName, Content, False);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    { Chrome/Edge use allowed_origins with the extension ID;
      Firefox uses allowed_extensions with the fixed gecko ID. }
    WriteHostManifest('{#NativeHostName}.chrome.json',
      'allowed_origins', 'chrome-extension://{#ChromeExtensionId}/');
    WriteHostManifest('{#NativeHostName}.edge.json',
      'allowed_origins', 'chrome-extension://{#EdgeExtensionId}/');
    WriteHostManifest('{#NativeHostName}.firefox.json',
      'allowed_extensions', '{#FirefoxExtensionId}');
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    DataDir := ExpandConstant('{localappdata}\PhantomDM');
    if DirExists(DataDir) and not UninstallSilent then
    begin
      { Keep-user-data choice: settings, database and download history in
        %LocalAppData%\PhantomDM survive unless the user says otherwise.
        Silent uninstalls always keep the data. }
      if MsgBox('Keep your PhantomDM settings, download list and history?' + #13#10 +
                '(' + DataDir + ')' + #13#10#13#10 +
                'Choose No to delete them permanently.',
                mbConfirmation, MB_YESNO or MB_DEFBUTTON1) = IDNO then
        DelTree(DataDir, True, True, True);
    end;
  end;
end;
