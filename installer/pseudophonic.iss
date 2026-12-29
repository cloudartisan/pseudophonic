; Pseudophonic installer script for Inno Setup 6.5 or later (developed against 6.7.1,
; the version preinstalled on GitHub's windows-2022 and windows-2025 runners).
;
; Build with tools\Build-Installer.ps1, or directly:
;   iscc /DAppVersion=1.2.3 /DPublishDir=C:\path\to\publish installer\pseudophonic.iss
;
; Command-line switches understood by the built installer, on top of the
; standard Inno Setup ones (/SILENT, /VERYSILENT, /SUPPRESSMSGBOXES, /NORESTART,
; /LOG=file, ...):
;   /SKIPVBCABLE     Never download or install VB-CABLE and hide its wizard page.
;                    Used by CI.
;   /INSTALLVBCABLE  In a silent install, download and install VB-CABLE if it is
;                    missing. Without this switch a silent install leaves VB-CABLE
;                    alone, because the Windows driver prompt cannot be answered
;                    unattended.

#if Ver < EncodeVer(6, 5, 0)
  #error Inno Setup 6.5.0 or later is required (ArchiveExtraction and ExtractArchive).
#endif

#ifndef AppVersion
  #define AppVersion "0.0.0-dev"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts\installer"
#endif

; Version resources need a purely numeric version, so drop any pre-release
; suffix ("1.2.3-rc.1" becomes "1.2.3").
#define DashPos Pos("-", AppVersion)
#if DashPos > 0
  #define AppNumericVersion Copy(AppVersion, 1, DashPos - 1)
#else
  #define AppNumericVersion AppVersion
#endif

#define AppName "Pseudophonic"
#define AppExeName "Pseudophonic.exe"
#define AppUrl "https://github.com/cloudartisan/pseudophonic"

; VB-CABLE driver pack. This is the official download linked from
; https://vb-audio.com/Cable/ and is fetched from VB-Audio at install time. It is
; never redistributed inside this installer or stored in the repository.
; VB-Audio has re-issued packs under an unchanged file name before. When the hash
; stops matching, download the new pack, inspect it, and update both values.
#define VbCableUrl "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip"
#define VbCableSha256 "bc44e8974191a5a2427d6c979e2dab08dbb09925f3f435dfa2f0ba3e45b6eb90"

[Setup]
; AppId identifies the product for upgrades and uninstall. Never change it.
AppId={{C9070AC4-AE02-4E05-812A-9D5E7C560086}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=Pseudophonic contributors
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}/issues
AppUpdatesURL={#AppUrl}/releases
VersionInfoVersion={#AppNumericVersion}
VersionInfoDescription={#AppName} Setup
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir={#OutputDir}
OutputBaseFilename=Pseudophonic-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExeName}
; Close a running Pseudophonic (it lives in the tray) before replacing its files.
; "force" stops Setup from stalling if the tray application ignores the request.
CloseApplications=force
RestartApplications=no
; Needed for ExtractArchive to unpack the VB-CABLE .zip (the default method
; only understands .7z).
ArchiveExtraction=full
SetupLogging=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "autostart"; Description: "Start Pseudophonic when I sign in"; GroupDescription: "Startup:"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"

[Registry]
; Autostart uses the machine-wide Run key on purpose. Setup runs elevated, and
; when a standard user (a child's account, say) elevates with someone else's
; administrator credentials, HKCU is the administrator's hive, so a per-user
; Run value would silently land in the wrong account.
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; ValueData: """{app}\{#AppExeName}"" --tray"; Flags: uninsdeletevalue; Tasks: autostart
; Unticking the task on a later install removes the entry again.
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "{#AppName}"; Flags: deletevalue dontcreatekey; Tasks: not autostart

[Run]
; Not offered when a restart is pending (Inno Setup hides postinstall entries then).
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; The uninstaller does not use Restart Manager, so stop the tray application first.
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM {#AppExeName}"; Flags: runhidden; RunOnceId: "StopPseudophonic"

[Code]
const
  VbCableUrl = '{#VbCableUrl}';
  VbCableSha256 = '{#VbCableSha256}';
  VbCableZipName = 'VBCABLE_Driver_Pack.zip';
  VbCableSite = 'https://www.vb-cable.com';

var
  SkipVbCable: Boolean;
  VbCableWasPresent: Boolean;
  VbCableDownloaded: Boolean;
  VbCableInstalledNow: Boolean;
  VbCablePageID: Integer;
  VbCableCheckBox: TNewCheckBox;
  DownloadPage: TDownloadWizardPage;

function VbCableManualHelp: String;
begin
  Result :=
    'You can install it yourself at any time: download VB-CABLE from www.vb-cable.com, ' +
    'unzip it, run VBCABLE_Setup_x64.exe as administrator, then restart Windows.';
end;

function CmdLineSwitchPresent(const Name: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), '/' + Name) = 0 then
    begin
      Result := True;
      Exit;
    end;
end;

// Detects the standard VB-CABLE by two registry traces, either of which counts:
//   1. the kernel service the driver .inf registers (ServiceName "VBAudioVACMME");
//   2. the uninstall entry VBCABLE_Setup_x64.exe writes ("VB:VBCABLE {...}").
// Both names were read out of driver pack 46 (the .inf and the strings in the
// setup program). CI checks the service name against a runner with the driver
// installed (tools\ci\Test-VBCableDetection.ps1). A cable that
// was uninstalled without a restart can still be reported as present.
function IsVbCableInstalled: Boolean;
var
  Names: TArrayOfString;
  I: Integer;
begin
  Result := RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\VBAudioVACMME');
  if Result then
    Exit;
  if RegGetSubkeyNames(HKLM64, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', Names) then
    for I := 0 to GetArrayLength(Names) - 1 do
      if Pos('VB:VBCABLE {', Uppercase(Names[I])) = 1 then
      begin
        Result := True;
        Exit;
      end;
end;

// VB-CABLE only lets other programs listen to what it is playing (WASAPI
// loopback, which is how Pseudophonic captures) when this value is set: on a CI
// runner with the Windows 10 driver, the capture was silent with the value absent
// or 0 and worked with 1. Whether VB-Audio's own setup program writes it has not
// been checked, so Setup makes sure. It is written to the 64-bit view, which is
// the one the driver reads, and it is left in place on uninstall: it belongs to
// VB-CABLE and does no harm there.
procedure EnableVbCableLoopback;
begin
  if RegWriteDWordValue(HKLM64, 'SOFTWARE\VB-Audio\Cable', 'VBAudioCableWDM_LoopBack', 1) then
    Log('VB-CABLE: loopback value written.')
  else
    Log('VB-CABLE: the loopback value could not be written.');
end;

function WantVbCable: Boolean;
begin
  if SkipVbCable or VbCableWasPresent then
    Result := False
  else if WizardSilent then
    Result := CmdLineSwitchPresent('INSTALLVBCABLE')
  else
    Result := VbCableCheckBox.Checked;
end;

function BoolText(const Value: Boolean): String;
begin
  if Value then
    Result := 'yes'
  else
    Result := 'no';
end;

procedure VbCableLinkClick(Sender: TObject; const Link: String; LinkType: TSysLinkType);
var
  ErrorCode: Integer;
begin
  ShellExecAsOriginalUser('open', VbCableSite, '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
end;

procedure CreateVbCablePage;
var
  Page: TWizardPage;
  Intro, Details: TNewStaticText;
  Link: TNewLinkLabel;
begin
  Page := CreateCustomPage(wpLicense, 'VB-CABLE virtual audio device',
    'Pseudophonic needs VB-CABLE, a separate product from VB-Audio.');
  VbCablePageID := Page.ID;

  Intro := TNewStaticText.Create(Page);
  Intro.Parent := Page.Surface;
  Intro.AutoSize := False;
  Intro.WordWrap := True;
  Intro.Left := 0;
  Intro.Top := 0;
  Intro.Width := Page.SurfaceWidth;
  Intro.Caption :=
    'Games send their 5.1 sound to VB-CABLE, and Pseudophonic picks it up there and shares ' +
    'it out across your monitors.' + #13#10 + #13#10 +
    'VB-CABLE is made by VB-Audio Software, not by the Pseudophonic project. ' +
    'VB-CABLE is a donationware, all participations are welcome. ' +
    'If you find it useful, please support its authors at:';
  Intro.AdjustHeight;

  Link := TNewLinkLabel.Create(Page);
  Link.Parent := Page.Surface;
  Link.AutoSize := False;
  Link.Left := 0;
  Link.Top := Intro.Top + Intro.Height + ScaleY(6);
  Link.Width := Page.SurfaceWidth;
  Link.Caption := '<a href="' + VbCableSite + '">www.vb-cable.com</a>';
  Link.OnLinkClick := @VbCableLinkClick;
  Link.AdjustHeight;

  Details := TNewStaticText.Create(Page);
  Details.Parent := Page.Surface;
  Details.AutoSize := False;
  Details.WordWrap := True;
  Details.Left := 0;
  Details.Top := Link.Top + Link.Height + ScaleY(14);
  Details.Width := Page.SurfaceWidth;

  VbCableCheckBox := TNewCheckBox.Create(Page);
  VbCableCheckBox.Parent := Page.Surface;
  VbCableCheckBox.Left := 0;
  VbCableCheckBox.Width := Page.SurfaceWidth;
  VbCableCheckBox.Height := ScaleY(17);
  VbCableCheckBox.Caption := 'Download and install VB-CABLE from VB-Audio (recommended)';

  if VbCableWasPresent then
  begin
    Details.Caption :=
      'VB-CABLE is already installed on this computer, so there is nothing more to do here.';
    VbCableCheckBox.Checked := False;
    VbCableCheckBox.Visible := False;
  end
  else
  begin
    Details.Caption :=
      'VB-CABLE was not found on this computer. Setup can download the official, unmodified ' +
      'driver pack from vb-audio.com and start its installer for you.' + #13#10 + #13#10 +
      'Windows will ask whether you want to install device software from VB-Audio: ' +
      'choose Install. You will need to restart Windows afterwards. ' +
      'Removing Pseudophonic later does not remove VB-CABLE.';
    VbCableCheckBox.Checked := True;
  end;
  Details.AdjustHeight;
  VbCableCheckBox.Top := Details.Top + Details.Height + ScaleY(14);
end;

function InitializeSetup: Boolean;
begin
  SkipVbCable := CmdLineSwitchPresent('SKIPVBCABLE');
  VbCableWasPresent := IsVbCableInstalled;
  VbCableDownloaded := False;
  VbCableInstalledNow := False;
  Log('VB-CABLE: skip switch = ' + BoolText(SkipVbCable) +
    ', already installed = ' + BoolText(VbCableWasPresent));
  Result := True;
end;

procedure InitializeWizard;
begin
  CreateVbCablePage;
  DownloadPage := CreateDownloadPage('Downloading VB-CABLE',
    'Setup is downloading the VB-CABLE driver pack from vb-audio.com.', nil);
  DownloadPage.ShowBaseNameInsteadOfUrl := True;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := SkipVbCable and (PageID = VbCablePageID);
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := MemoDirInfo;
  if MemoTasksInfo <> '' then
    Result := Result + NewLine + NewLine + MemoTasksInfo;
  if SkipVbCable then
    Exit;
  Result := Result + NewLine + NewLine + 'VB-CABLE (VB-Audio donationware, www.vb-cable.com):' +
    NewLine + Space;
  if VbCableWasPresent then
    Result := Result + 'Already installed'
  else if WantVbCable then
    Result := Result + 'Download from vb-audio.com and install (restart required)'
  else
    Result := Result + 'Not installed. Pseudophonic cannot capture game audio without it';
end;

// The download happens here, not during the file copy, so that a failed or
// tampered download never stops Pseudophonic itself from installing.
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not WantVbCable then
    Exit;
  DownloadPage.Clear;
  // The pinned SHA-256 is verified by Inno Setup. A mismatch raises an exception.
  DownloadPage.Add(VbCableUrl, VbCableZipName, VbCableSha256);
  DownloadPage.Show;
  try
    try
      DownloadPage.Download;
      VbCableDownloaded := True;
    except
      Log('VB-CABLE download failed: ' + GetExceptionMessage);
      if not DownloadPage.AbortedByUser then
        SuppressibleMsgBox(
          'VB-CABLE could not be downloaded or did not pass its integrity check, so it ' +
          'will not be installed. Pseudophonic itself will still be installed.' + #13#10 + #13#10 +
          VbCableManualHelp + #13#10 + #13#10 +
          'Details: ' + GetExceptionMessage, mbError, MB_OK, IDOK);
    end;
  finally
    DownloadPage.Hide;
  end;
end;

procedure InstallVbCable;
var
  ZipPath, Dir, SetupExe: String;
  ResultCode: Integer;
begin
  ZipPath := ExpandConstant('{tmp}\') + VbCableZipName;
  Dir := ExpandConstant('{tmp}\vbcable');
  SetupExe := Dir + '\VBCABLE_Setup_x64.exe';
  WizardForm.StatusLabel.Caption := 'Installing VB-CABLE (a Windows driver prompt may appear)...';

  try
    // The whole pack is unpacked, unmodified: the setup program needs the driver
    // files beside it.
    ExtractArchive(ZipPath, Dir, '', True, nil);
  except
    Log('VB-CABLE extraction failed: ' + GetExceptionMessage);
  end;

  if FileExists(SetupExe) then
  begin
    // "-i -h" are community-reported switches for an unattended install. They are
    // not documented by VB-Audio. If they do nothing, the fallback below runs the
    // installer normally.
    if Exec(SetupExe, '-i -h', Dir, SW_SHOWNORMAL, ewWaitUntilTerminated, ResultCode) then
      Log(Format('VBCABLE_Setup_x64.exe -i -h exited with code %d', [ResultCode]))
    else
      Log('VBCABLE_Setup_x64.exe could not be started: ' + SysErrorMessage(ResultCode));

    if (not IsVbCableInstalled) and (not WizardSilent) then
    begin
      SuppressibleMsgBox(
        'The VB-CABLE installer will now open. Click "Install Driver", choose Install ' +
        'when Windows asks about device software from VB-Audio, then close the VB-CABLE ' +
        'installer to carry on.', mbInformation, MB_OK, IDOK);
      if Exec(SetupExe, '', Dir, SW_SHOWNORMAL, ewWaitUntilTerminated, ResultCode) then
        Log(Format('VBCABLE_Setup_x64.exe (interactive) exited with code %d', [ResultCode]))
      else
        Log('VBCABLE_Setup_x64.exe could not be started: ' + SysErrorMessage(ResultCode));
    end;
  end
  else
    Log('VBCABLE_Setup_x64.exe was not found in the extracted pack.');

  VbCableInstalledNow := IsVbCableInstalled;
  Log('VB-CABLE installed by this run = ' + BoolText(VbCableInstalledNow));
  if not VbCableInstalledNow then
    SuppressibleMsgBox(
      'VB-CABLE does not appear to have been installed. Pseudophonic is installed, but it ' +
      'cannot capture game audio until VB-CABLE is present.' + #13#10 + #13#10 +
      VbCableManualHelp, mbError, MB_OK, IDOK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep <> ssPostInstall then
    Exit;
  if VbCableDownloaded then
  begin
    // Before the driver is installed, so that it finds the value when it first loads.
    EnableVbCableLoopback;
    InstallVbCable;
  end
  else if IsVbCableInstalled then
    // VB-CABLE was already here, or the user installed it by hand: make sure the value is set.
    EnableVbCableLoopback;
end;

// Windows goes on sending its sound to VB-CABLE after Pseudophonic has gone, and
// then nothing is heard. Say so once, at the end of an interactive uninstall.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if (CurUninstallStep <> usPostUninstall) or UninstallSilent or (not IsVbCableInstalled) then
    Exit;
  if MsgBox(
    'Pseudophonic has been removed, but VB-CABLE is still installed.' + #13#10 + #13#10 +
    'If Windows is still sending its sound to VB-CABLE, you will hear nothing until you ' +
    'choose your speakers or headphones again in the Windows sound settings.' + #13#10 + #13#10 +
    'Open the Windows sound settings now?', mbConfirmation, MB_YESNO) = IDYES then
    Exec(ExpandConstant('{sys}\control.exe'), 'mmsys.cpl', '', SW_SHOWNORMAL, ewNoWait, ResultCode);
end;

// VB-Audio states that a restart is needed to finish installing the driver.
function NeedRestart: Boolean;
begin
  Result := VbCableInstalledNow;
end;
