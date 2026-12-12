; Sightline installer v1 (queue Q9) -- per-user Inno Setup script.
;
; Build through tools/build-installer.ps1, which derives the numeric Inno
; version from package.json (0.2.0-alpha.0 -> 0.2.0.0) and passes it here as
; /DMyAppVersion=... plus /DMyAppDisplayVersion=... . Do not hand-edit the
; version numbers in this file: the #error guards below enforce the derive
; step so the script and package.json can never silently drift apart.
;
; Payload contract (produced by tools/build-installer.ps1 under dist\):
;   dist\publish-fxdep\*     framework-dependent win-x64 publish -> {app}
;   dist\extension-stage\*   staged copy of extension\          -> {localappdata}\Sightline\extension
;   native-host-manifest.json (this directory, template)        -> {app}\native-host-manifest.json
;
; v1 scope notes:
; - Per-user only (PrivilegesRequired=lowest). No elevation, no machine-wide
;   shortcuts, no machine-wide registry keys.
; - The durable mutation journal directory
;   {localappdata}\Sightline\journal is created if missing and is NEVER
;   deleted by install, upgrade, or uninstall. It therefore appears in
;   neither [Files] nor [UninstallDelete] below, and is deliberately not
;   listed in a [Dirs] entry either (Inno may remove tracked empty dirs on
;   uninstall); Pascal code in CurStepChanged creates it untracked instead.
; - Native messaging host registration (IPC v1, ADR-009): the installer ships
;   native-host-manifest.json next to this script into {app} and writes
;   per-user HKCU Chrome/Edge NativeMessagingHosts keys pointing at it (see
;   the [Registry] section). Pairing is a required manual step: the template's
;   placeholders for the installed Sightline.App.exe path and the extension's
;   allowed_origins ID must be replaced after install (documented below);
;   until then Chrome/Edge refuse the connection, which fails closed.

#ifndef MyAppVersion
#error MyAppVersion must be supplied by tools/build-installer.ps1 (/DMyAppVersion=<derived numeric version>). Derive it from package.json; do not hand-edit a version number into this .iss file.
#endif
#ifndef MyAppDisplayVersion
#error MyAppDisplayVersion must be supplied by tools/build-installer.ps1 (/DMyAppDisplayVersion=<package.json version>).
#endif

#define MyAppName "Sightline"
#define MyAppPublisher "DevTunaSoft"
#define MyAppExeName "Sightline.App.exe"
#define MyAppMutex "Sightline.App"

[Setup]
; AppId is a frozen GUID: it identifies this application to Inno across all
; versions and upgrades. Never regenerate or change it after first release.
AppId={{CE45A9A1-B8C2-41B5-BAA5-1188421B14BF}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL=https://github.com/DevTunaSoft/Sightline
VersionInfoVersion={#MyAppVersion}
VersionInfoDescription=Sightline {#MyAppDisplayVersion} (win-x64)
DefaultDirName={localappdata}\Programs\Sightline
DefaultGroupName=Sightline
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.14393
OutputDir=..\..\dist
OutputBaseFilename=Sightline-{#MyAppVersion}-win-x64-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
AppMutex={#MyAppMutex}
UninstallDisplayName=Sightline
UninstallDisplayIcon={app}\{#MyAppExeName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; Framework-dependent publish payload. *.pdb symbol files are excluded from
; the shipped payload (the publish folder on disk may still contain them).
Source: "..\..\dist\publish-fxdep\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs
; Staged browser extension copy, loaded unpacked by the user. This is a
; disposable program copy: the uninstaller removes the tracked files (and
; the [UninstallDelete] entry below removes the leftover directory).
Source: "..\..\dist\extension-stage\*"; DestDir: "{localappdata}\Sightline\extension"; Flags: ignoreversion recursesubdirs createallsubdirs
; Native messaging host manifest TEMPLATE (IPC v1, ADR-009). Shipped verbatim
; into {app}; its "__SIGHTLINE_APP_EXE__" path and
; "__SIGHTLINE_EXTENSION_ID__" allowed_origins placeholders are the user's
; post-install pairing step (see the [Registry] comment below). The installer
; never pretends the placeholders are real values.
Source: "native-host-manifest.json"; DestDir: "{app}"; Flags: ignoreversion
; NOTE: {localappdata}\Sightline\journal is intentionally absent from
; [Files]. The installer creates that directory (Pascal code only) and must
; never overwrite or delete any pending-mutation journal inside it.

[Icons]
; Per-user shortcuts only ({autoprograms} / {autodesktop}). No common
; (all-users) Start Menu or desktop entries are ever created in v1.
Name: "{autoprograms}\Sightline"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Comment: "Sightline visual assistant"
Name: "{autodesktop}\Sightline"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon; Comment: "Sightline visual assistant"

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch Sightline"; Flags: nowait postinstall skipifsilent unchecked

; ---------------------------------------------------------------------------
; Native messaging host registration (IPC v1, ADR-009) -- ENABLED.
;
; Per-user HKCU keys only (no elevation), one per browser, named after the
; host manifest "name" (sightline.windows; the extension connects with
; chrome.runtime.connectNative("sightline.windows")). Both keys point at the
; shipped template {app}\native-host-manifest.json and are removed on
; uninstall (uninsdeletekey). A key for a browser that is not installed is
; inert, so both are written unconditionally.
;
; PAIRING (required, manual, post-install): the shipped manifest is a
; template. Before Chrome/Edge will connect, the user must:
;   1. Set "path" to the installed Sightline.App.exe (absolute path with
;      JSON-escaped backslashes, e.g. the {app} directory above).
;   2. Set "allowed_origins" to "chrome-extension://<ID>/" using the ID of
;      the installed Sightline extension (shown on chrome://extensions or
;      edge://extensions for the copy loaded from
;      {localappdata}\Sightline\extension). The installer cannot know that
;      ID: an unpacked extension's ID is derived from its staged path, and
;      there is no silent CRX install in v1. Do NOT invent one.
; The "path" value is the executable alone: no arguments, wrapper or shim.
; The host detects a browser launch itself (piped stdin with the browser's
; origin argument; see IsNativeHostMode in Program.cs), so no
; --native-host argument can or need be supplied through the manifest.
; Until both placeholders are replaced, the browsers refuse the connection
; and the extension client fails closed -- the honest v1 posture.
; ---------------------------------------------------------------------------

[Registry]
Root: HKCU; Subkey: "Software\Google\Chrome\NativeMessagingHosts\sightline.windows"; ValueType: string; ValueName: ""; ValueData: "{app}\native-host-manifest.json"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Microsoft\Edge\NativeMessagingHosts\sightline.windows"; ValueType: string; ValueName: ""; ValueData: "{app}\native-host-manifest.json"; Flags: uninsdeletekey

[UninstallDelete]
; Disposable extension copy only. The journal directory
; ({localappdata}\Sightline\journal) must NEVER be added here: uninstall
; leaves it, and any pending-mutation.txt inside it, untouched.
Type: filesandordirs; Name: "{localappdata}\Sightline\extension"

[Code]

function PendingJournalPath: String;
begin
  Result := ExpandConstant('{localappdata}\Sightline\journal\pending-mutation.txt');
end;

function HasPendingJournal: Boolean;
begin
  Result := FileExists(PendingJournalPath);
end;

{ Silent-mode detection for both engines. WizardSilent is setup-only and
  UninstallSilent is uninstaller-only: calling WizardSilent during
  Uninstall raises a runtime error dialog (live-verified), so branch on
  IsUninstaller and only ever call the function valid in this engine. }
function IsSilentMode: Boolean;
begin
  if IsUninstaller then
    Result := UninstallSilent
  else
    Result := WizardSilent;
end;

{ Show the pending-journal warning. Returns False only when the user picks
  Cancel, so install/uninstall can abort before anything changes. The
  journal file itself is only ever read (FileExists) here -- never written,
  moved, truncated, or deleted by installer code on any path.
  Silent mode (/VERYSILENT /SUPPRESSMSGBOXES): MsgBox would still block
  waiting for a click nobody can give, so no dialog is shown; the finding
  is written to the install log and execution continues exactly as the
  interactive OK path does (the journal stays untouched either way). }
function WarnAboutPendingJournal(Context: String): Boolean;
begin
  Result := True;
  if HasPendingJournal then
  begin
    if IsSilentMode then
    begin
      Log('Sightline: pending mutation journal found at ' + PendingJournalPath + ' during ' + Context + '; preserved untouched, continuing without prompting (silent mode).');
    end
    else if MsgBox('Warning: ' + Context + ' found a pending Sightline mutation journal at:' + #13#10 + PendingJournalPath + #13#10 + #13#10 + 'This record describes an action whose effect could not be verified. It will be preserved untouched: this installer will not modify or delete it.' + #13#10 + 'Before relying on Sightline actions again, resolve it in Sightline by re-inspecting the target. An unknown effect is not a retry authorization.' + #13#10 + #13#10 + 'Choose OK to continue, or Cancel to abort.', mbInformation, MB_OKCANCEL) = idCancel then
      Result := False;
  end;
end;

{ .NET Desktop Runtime 8 (x64) detection, fail-fast before install.
  Two independent probes, because the registry layout is not a single
  "8.0.0" subkey:
  1) Registry values named after the full patch version (e.g. "8.0.34")
     under ...\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App.
     depending on which installer bits wrote them they live in the 64-bit
     registry view or the 32-bit (WOW6432Node) view, so both HKLM64 and
     HKLM32 are enumerated and any value starting "8.0." counts.
  2) The standard on-disk shared-framework folder
     ProgramFiles\dotnet\shared\Microsoft.WindowsDesktop.App\8.*\WindowsBase.dll
     present under a default x64 runtime install. }
function DotNetDesktop8InRegistryView(RootKey: Integer): Boolean;
var
  ValueNames: TArrayOfString;
  I: Integer;
begin
  Result := False;
  if RegGetValueNames(RootKey, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App', ValueNames) then
  begin
    for I := 0 to GetArrayLength(ValueNames) - 1 do
    begin
      if Copy(ValueNames[I], 1, 4) = '8.0.' then
        Result := True;
    end;
  end;
end;

function IsDotNetDesktopRuntime8X64Installed: Boolean;
var
  FindRec: TFindRec;
begin
  Result := DotNetDesktop8InRegistryView(HKLM64) or DotNetDesktop8InRegistryView(HKLM32);
  if not Result then
  begin
    Result := FindFirst(ExpandConstant('{commonpf}\dotnet\shared\Microsoft.WindowsDesktop.App\8.*\WindowsBase.dll'), FindRec);
    if Result then
      FindClose(FindRec);
  end;
end;

function InitializeSetup: Boolean;
begin
  Result := True;
  if not IsDotNetDesktopRuntime8X64Installed then
  begin
    { Silent mode must not block on a dialog nobody can click: log the
      instructions and abort (same False outcome as the interactive path). }
    if IsSilentMode then
    begin
      Log('Sightline: Microsoft .NET Desktop Runtime 8.0 (x64) was not detected; aborting install without prompting (silent mode). Install the Windows Desktop Runtime x64 from https://dotnet.microsoft.com/download/dotnet/8.0/runtime (not the ASP.NET Core Runtime, not x86/ARM64), then re-run this installer.');
    end
    else
    begin
      MsgBox('Sightline requires the Microsoft .NET Desktop Runtime 8.0 (x64) and it was not detected on this computer.' + #13#10 + #13#10 + 'Please install it, then run this installer again:' + #13#10 + '1. Open https://dotnet.microsoft.com/download/dotnet/8.0/runtime' + #13#10 + '2. Download the Windows Desktop Runtime, x64 installer (not the ASP.NET Core Runtime and not x86/ARM64).' + #13#10 + '3. Run the downloaded installer, accept its license, and keep the default install location.' + #13#10 + #13#10 + 'Sightline v1 is a framework-dependent build and does not bundle the runtime.', mbError, MB_OK);
    end;
    Result := False;
  end
  else
    Result := WarnAboutPendingJournal('this installer');
end;

function InitializeUninstall: Boolean;
begin
  { Warning only: proceeding uninstalls tracked program files but leaves
    the journal directory under LocalAppData\Sightline\journal and any
    pending-mutation.txt inside it completely untouched for later
    reconciliation after reinstall. }
  Result := WarnAboutPendingJournal('the uninstaller');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    { Create the journal directory if missing. Pascal CreateDir is used
      here instead of a tracked Dirs entry or an UninstallDelete entry,
      so the uninstaller does not track or remove this directory: on
      upgrade and uninstall the directory, and any journal inside it,
      is preserved. }
    CreateDir(ExpandConstant('{localappdata}\Sightline\journal'));
    if not WizardSilent then
    begin
      MsgBox('Sightline {#MyAppDisplayVersion} is installed.' + #13#10 + #13#10 + 'Next steps:' + #13#10 + '- Start Sightline from the Start menu (or the desktop icon if you created one).' + #13#10 + '- Load the browser extension unpacked: open chrome://extensions or edge://extensions, enable Developer mode, choose "Load unpacked", and select ' + ExpandConstant('{localappdata}\Sightline\extension') + '.' + #13#10 + '- Pair the native host (one-time): edit ' + ExpandConstant('{app}\native-host-manifest.json') + ' -- set "path" to the installed Sightline.App.exe and "allowed_origins" to chrome-extension://<ID shown for the extension on chrome://extensions or edge://extensions>/ . Until then the browser refuses native-host connections.' + #13#10 + '- Sightline v1 needs the Microsoft .NET Desktop Runtime 8.0 (x64), which this installer has checked.' + #13#10 + '- A pending mutation journal, if one exists, was preserved untouched. Uninstall never deletes the journal directory.' + #13#10 + '- This is an unsigned alpha build: verify the installer SHA-256 against the published SHA256SUMS.txt. Windows SmartScreen may warn about an unsigned app.', mbInformation, MB_OK);
    end;
  end;
end;
