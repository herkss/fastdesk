; Inno Setup script — built by CI on every push (FastDesk-Setup artifact) and on version tags.
#ifndef AppVersion
  #define AppVersion "0.3.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\FastDesk"
#endif

[Setup]
AppId={{6C1F0E9A-7D4B-4C55-9B1E-FA57DE5C0001}
AppName=FastDesk
AppVersion={#AppVersion}
; Name shown in Windows Settings → Apps / Control Panel and in the uninstaller
AppVerName=FastDesk {#AppVersion}
UninstallDisplayName=FastDesk
; Version resource of FastDesk-Setup-*.exe (file properties, UAC/SmartScreen prompts)
VersionInfoProductName=FastDesk
VersionInfoDescription=FastDesk Setup
VersionInfoProductTextVersion={#AppVersion}
VersionInfoCopyright=© 2026 허경수
AppPublisher=허경수
AppPublisherURL=http://www.herks.co.kr
AppSupportURL=http://www.herks.co.kr
AppCopyright=© 2026 허경수
VersionInfoCompany=Herks
DefaultDirName={autopf}\FastDesk
DefaultGroupName=FastDesk
OutputBaseFilename=FastDesk-Setup-{#AppVersion}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ChangesAssociations=yes
LicenseFile=..\LICENSE.txt
SetupIconFile=..\ui\FastDesk.UI\Assets\fastdesk.ico
UninstallDisplayIcon={app}\FastDesk.exe

[Languages]
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"

[Tasks]
Name: "printer"; Description: "FastDesk 가상 프린터 설치 / Install the FastDesk virtual printer"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{group}\FastDesk"; Filename: "{app}\FastDesk.exe"
Name: "{autodesktop}\FastDesk"; Filename: "{app}\FastDesk.exe"; Tasks: desktopicon

[Registry]
Root: HKA; Subkey: "Software\Classes\.fdesk"; ValueType: string; ValueData: "FastDesk.Package"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\FastDesk.Package"; ValueType: string; ValueData: "FastDesk Package"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\FastDesk.Package\DefaultIcon"; ValueType: string; ValueData: """{app}\FastDesk.exe"",0"
Root: HKA; Subkey: "Software\Classes\FastDesk.Package\shell\open\command"; ValueType: string; ValueData: """{app}\FastDesk.exe"" ""%1"""
Root: HKA; Subkey: "Software\Classes\.fdshare"; ValueType: string; ValueData: "FastDesk.Share"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\FastDesk.Share"; ValueType: string; ValueData: "FastDesk 공유 문서"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\FastDesk.Share\DefaultIcon"; ValueType: string; ValueData: """{app}\FastDesk.exe"",0"
Root: HKA; Subkey: "Software\Classes\FastDesk.Share\shell\open\command"; ValueType: string; ValueData: """{app}\FastDesk.exe"" ""%1"""

[Run]
; 공유: let collaborators on private/work networks reach FastDesk (TCP 47811, discovery UDP 47810).
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""FastDesk"""; Flags: runhidden waituntilterminated; Check: IsAdminInstallMode
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""FastDesk"" dir=in action=allow program=""{app}\FastDesk.exe"" profile=private,domain enable=yes"; Flags: runhidden waituntilterminated; Check: IsAdminInstallMode
; 가상 프린터: port + printer through the spooler API; a failure is reported in a message box.
Filename: "{app}\FastDeskPrinter.exe"; Parameters: "install /ui"; Tasks: printer; Flags: waituntilterminated
; Receiver in the signed-in user's session (not elevated), so print jobs reach that user's canvas right away.
Filename: "{app}\FastDeskPrinter.exe"; Parameters: "run"; Tasks: printer; Flags: nowait runasoriginaluser
; As the signed-in user, not elevated: drag and drop from Explorer is refused into elevated windows.
Filename: "{app}\FastDesk.exe"; Description: "FastDesk 실행"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""FastDesk"""; Flags: runhidden; RunOnceId: "RemoveFirewall"; Check: IsAdminInstallMode
Filename: "{app}\FastDeskPrinter.exe"; Parameters: "uninstall"; Flags: runhidden; RunOnceId: "RemovePrinter"
