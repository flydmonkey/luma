#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish"
#endif

#if !FileExists(PublishDir + "\msvcp140.dll") || !FileExists(PublishDir + "\vcruntime140.dll") || !FileExists(PublishDir + "\vcruntime140_1.dll")
  #error Missing x64 VC++ runtime. Run tools/stage-obs-runtime.ps1 on the publish directory before compiling the installer.
#endif

#define MyAppName "Luma"
#define MyAppExeName "Luma.exe"

[Setup]
AppId={{B7E2A1C4-9D35-4F68-A1E0-6C8B4D2F0A17}}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher=flydmonkey
DefaultDirName={autopf}\Luma
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputBaseFilename=Luma-{#MyAppVersion}-win-x64-setup
Compression=lzma2
SolidCompression=yes
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
UninstallDisplayIcon={app}\{#MyAppExeName}
CloseApplications=no
WizardStyle=modern
SetupIconFile=..\src\Luma.App\Assets\App.ico
ShowLanguageDialog=auto
LanguageDetectionMethod=uilanguage

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "zh"; MessagesFile: "languages\ChineseSimplified.isl"
Name: "zht"; MessagesFile: "languages\ChineseTraditional.isl"
Name: "ja"; MessagesFile: "languages\Japanese.isl"
Name: "ko"; MessagesFile: "languages\Korean.isl"

[CustomMessages]
en.StillRunning=Exit Luma from the system tray and wait for recordings and jobs to finish before installing.
zh.StillRunning=请从系统托盘退出 Luma，等待录制保存和后期任务完成后再安装。
zht.StillRunning=請從系統匣結束 Luma，等候錄製儲存和後製工作完成後再安裝。
ja.StillRunning=システムトレイから Luma を終了し、録画の保存と処理が完了してからインストールしてください。
ko.StillRunning=시스템 트레이에서 Luma를 종료하고 녹화 저장과 작업이 완료된 후 설치하세요.

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Icons]
Name: "{autoprograms}\Luma"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\Luma"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Code]
function ImageRunning(const ImageName: String): Boolean;
var
  ResultCode: Integer;
begin
  Result := False;
  if Exec(ExpandConstant('{cmd}'), '/C tasklist /NH /FI "IMAGENAME eq ' + ImageName + '" | find /I "' + ImageName + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Result := ResultCode = 0;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if ImageRunning('Luma.exe') or ImageRunning('Luma.ObsHost.exe') then
    Result := CustomMessage('StillRunning');
end;
