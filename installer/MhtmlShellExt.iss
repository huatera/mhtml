; MHTML Shell Extension Setup
; 提供 .mht/.mhtml 文件的资源管理器预览窗格 + 缩略图
#define MyAppName "MHTML Shell Extension"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "MhtmlShellExt"
#define MyAppExeName "MhtmlShellHelper.exe"
#define MyShimDll "MhtmlPreviewShim.dll"

#define ThumbClsid "{{12908858-3F96-45DD-8D3E-C3D43B3897D1}"
#define PreviewClsid "{{D8D3B567-1C2A-4F90-B32D-A1090EC92EE0}"
#define PreviewAppId "{{6d2b5079-2f0b-48dd-ab7f-97cec514d30b}"
#define ThumbCategory "{{e357fccd-a995-4576-b01f-234630154e96}"
#define PreviewCategory "{{8895b1c6-b41f-4c1c-a562-0d564250836f}"

; --- WebView2 payload selection ---
; Default: bundle the small Microsoft bootstrapper (~2 MB); it downloads the runtime
;          only when the target machine does not have WebView2 yet.
; Offline build: compile with  iscc /DOFFLINE=1  to bundle the full runtime installer.
#ifdef OFFLINE
#define WebView2Payload "MicrosoftEdgeWebView2RuntimeInstallerX64.exe"
#define BuildSuffix "-offline"
#else
#define WebView2Payload "MicrosoftEdgeWebView2Setup.exe"
#define BuildSuffix ""
#endif

[Setup]
AppId={{D7000D65-3894-451F-8C75-7917698BA4A1}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\MhtmlShellExt
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
DisableDirPage=no
OutputDir=output
OutputBaseFilename=MhtmlShellExt-Setup-{#MyAppVersion}{#BuildSuffix}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesInstallIn64BitMode=x64
ArchitecturesAllowed=x64
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
MinVersion=10.0.17763
SetupIconFile=..\MhtmlShellHelper\app.ico
VersionInfoVersion=1.0.0.0
VersionInfoDescription=MHTML Shell Extension Setup
VersionInfoProductName=MHTML Shell Extension
VersionInfoProductVersion=1.0.0
VersionInfoCompany=MhtmlShellExt

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
[Files]
; C++ shim DLL
Source: "..\MhtmlPreviewShim\{#MyShimDll}"; DestDir: "{app}"; Flags: ignoreversion restartreplace uninsrestartdelete
; C# helper 全套 (self-contained .NET 8 runtime + WebView2 依赖)
Source: "..\publish\MhtmlShellHelper\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs restartreplace uninsrestartdelete
; WebView2 payload (installed only if the helper self-test reports the runtime missing)
Source: "redist\{#WebView2Payload}"; DestDir: "{tmp}"; Flags: deleteafterinstall

[Registry]
; --- Thumbnail Provider CLSID ---
Root: HKLM; Subkey: "Software\Classes\CLSID\{#ThumbClsid}"; ValueType: string; ValueName: ""; ValueData: "MHTML Thumbnail Provider"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\CLSID\{#ThumbClsid}\InprocServer32"; ValueType: string; ValueName: ""; ValueData: "{app}\{#MyShimDll}"
Root: HKLM; Subkey: "Software\Classes\CLSID\{#ThumbClsid}\InprocServer32"; ValueType: string; ValueName: "ThreadingModel"; ValueData: "Apartment"
Root: HKLM; Subkey: "Software\Classes\CLSID\{#ThumbClsid}\InprocServer32"; ValueType: dword; ValueName: "DisableProcessIsolation"; ValueData: "0"

; --- Preview Handler CLSID ---
Root: HKLM; Subkey: "Software\Classes\CLSID\{#PreviewClsid}"; ValueType: string; ValueName: ""; ValueData: "MHTML Preview Handler (native shim)"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\CLSID\{#PreviewClsid}"; ValueType: string; ValueName: "AppID"; ValueData: "{#PreviewAppId}"
Root: HKLM; Subkey: "Software\Classes\CLSID\{#PreviewClsid}"; ValueType: string; ValueName: "DisplayName"; ValueData: "MHTML Preview Handler"
Root: HKLM; Subkey: "Software\Classes\CLSID\{#PreviewClsid}\InprocServer32"; ValueType: string; ValueName: ""; ValueData: "{app}\{#MyShimDll}"
Root: HKLM; Subkey: "Software\Classes\CLSID\{#PreviewClsid}\InprocServer32"; ValueType: string; ValueName: "ThreadingModel"; ValueData: "Apartment"


; --- .mht 关联 ---
Root: HKLM; Subkey: "Software\Classes\.mht\shellex\{#PreviewCategory}"; ValueType: string; ValueName: ""; ValueData: "{#PreviewClsid}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\.mht\shellex\{#ThumbCategory}"; ValueType: string; ValueName: ""; ValueData: "{#ThumbClsid}"; Flags: uninsdeletekey

; --- .mhtml 关联 ---
Root: HKLM; Subkey: "Software\Classes\.mhtml\shellex\{#PreviewCategory}"; ValueType: string; ValueName: ""; ValueData: "{#PreviewClsid}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\.mhtml\shellex\{#ThumbCategory}"; ValueType: string; ValueName: ""; ValueData: "{#ThumbClsid}"; Flags: uninsdeletekey

; --- mhtmlfile ProgID Thumbnail Provider (只加 Thumbnail, Preview 保留系统 Edge handler) ---
Root: HKLM; Subkey: "Software\Classes\mhtmlfile\shellex\{#ThumbCategory}"; ValueType: string; ValueName: ""; ValueData: "{#ThumbClsid}"; Flags: uninsdeletekey

; --- UserChoice fallback: .mht default ProgID is MSEdgeMHT on Edge-installed systems ---
; Without this, Explorer resolves via MSEdgeMHT and never sees our thumbnail provider.
Root: HKLM; Subkey: "Software\Classes\MSEdgeMHT\shellex\{#ThumbCategory}"; ValueType: string; ValueName: ""; ValueData: "{#ThumbClsid}"; Flags: uninsdeletekey


; --- Register in system PreviewHandlers list (per Microsoft docs Step 3) ---
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\PreviewHandlers"; ValueType: string; ValueName: "{#PreviewClsid}"; ValueData: "MHTML Preview Handler"; Flags: uninsdeletevalue

[Run]
; Step 1: self-test - let helper try to init WebView2. Exit 0 = OK, exit 1 = failed (writes flag file).
Filename: "{app}\{#MyAppExeName}"; Parameters: "--selftest"; StatusMsg: "Verifying WebView2 Runtime..."; Flags: runhidden waituntilterminated
; Step 2: only install WebView2 if self-test failed
Filename: "{tmp}\{#WebView2Payload}"; Parameters: "/silent /install"; StatusMsg: "Installing Microsoft Edge WebView2 Runtime..."; Flags: waituntilterminated; Check: WebView2SelfTestFailed
; Step 3: re-run self-test after installing WebView2 to confirm it works
Filename: "{app}\{#MyAppExeName}"; Parameters: "--selftest"; StatusMsg: "Re-verifying WebView2 Runtime..."; Flags: runhidden waituntilterminated; Check: WebView2SelfTestFailed

[UninstallRun]
; 卸载前 kill helper 和 dllhost，避免文件锁
Filename: "{cmd}"; Parameters: "/c taskkill /F /IM {#MyAppExeName} 2>nul & taskkill /F /IM dllhost.exe 2>nul"; Flags: runhidden; RunOnceId: "KillHelperOnUninstall"

[Code]
// Returns True if helper --selftest wrote the failure flag file.
// Single source of truth for "do we need to install WebView2?"
function WebView2SelfTestFailed: Boolean;
var
  FlagPath: String;
begin
  FlagPath := ExpandConstant('{tmp}') + '\mhtml-selftest-failed.flag';
  if not FileExists(FlagPath) then
    FlagPath := ExpandConstant('{%TEMP}') + '\mhtml-selftest-failed.flag';
  Result := FileExists(FlagPath);
end;

// 装前 kill 相关进程，避免 DLL 被锁
procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep = ssInstall then
  begin
    Exec('cmd.exe', '/c taskkill /F /IM MhtmlShellHelper.exe & taskkill /F /IM dllhost.exe & taskkill /F /IM explorer.exe',
         '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(1000);
    // Clean up stale per-user COM CLSID overrides from previous dev/staging installs.
    // These would otherwise shadow the HKLM installed registration and point Explorer
    // at an old DLL location, causing helper launch to fail.
    Exec('cmd.exe', '/c reg delete "HKCU\Software\Classes\CLSID\{#ThumbClsid}" /f & reg delete "HKCU\Software\Classes\CLSID\{#PreviewClsid}" /f',
         '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    // Remove orphaned uninstall entry left by pre-release builds (old AppId).
    Exec('cmd.exe', '/c reg delete "HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall\{B4E1F2A3-8C5D-4E7F-A1B2-9C3D4E5F6A7B}_is1" /f',
         '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    // Remove stale uninstaller files from pre-release installs (old AppId).
    // The new installer creates its own unins000.* in the target directory.
    DeleteFile(ExpandConstant('{app}\unins000.exe'));
    DeleteFile(ExpandConstant('{app}\unins000.dat'));
  end;
  if CurStep = ssPostInstall then
  begin
    // 通知 Shell 刷新
    Exec('cmd.exe', '/c start explorer.exe', '', SW_HIDE, ewNoWait, ResultCode);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    Exec('cmd.exe', '/c taskkill /F /IM MhtmlShellHelper.exe',
         '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(1000);
  end;
  if CurUninstallStep = usPostUninstall then
  begin
    Exec('cmd.exe', '/c start explorer.exe', '', SW_HIDE, ewNoWait, ResultCode);
  end;
end;

// --- Final check: if the runtime is still missing after all steps (e.g. the online
// bootstrapper could not download it), point the user at the manual / offline options ---
procedure DeinitializeSetup();
var
  FlagPath: String;
begin
  FlagPath := ExpandConstant('{tmp}') + '\mhtml-selftest-failed.flag';
  if not FileExists(FlagPath) then
    FlagPath := ExpandConstant('{%TEMP}') + '\mhtml-selftest-failed.flag';
  if FileExists(FlagPath) and (not WizardSilent) then
    MsgBox('WebView2 Runtime is still missing.' + #13#10 + #13#10 +
           'Install it from https://developer.microsoft.com/microsoft-edge/webview2/ ' +
           '(or use the offline installer package), then run this setup again.',
           mbError, MB_OK);
end;


