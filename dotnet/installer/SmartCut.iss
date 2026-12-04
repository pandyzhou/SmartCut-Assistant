; SmartCut 智能剪辑助手（C# 版）的安装包。只在 GitHub Actions 的 release 工作流里编译：
;   ISCC /DAppVersion=2.0.0 /DStage=<暂存目录> /DOutDir=<输出目录> SmartCut.iss
; 暂存目录里是 SmartCutApp.exe、smartcut.exe、conf\、kb\、pr_bridge\、LICENSE.txt 和第三方说明。
; 装到当前用户的程序目录（不要管理员权限）：程序要在自己的目录里写 conf\、models\、bin\ 和 工作目录\。

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef NumericVersion
  #define NumericVersion "0.0.0"
#endif
#ifndef Stage
  #define Stage "..\..\staging"
#endif
#ifndef OutDir
  #define OutDir "..\..\release"
#endif
#define AppName "SmartCut 智能剪辑助手"

[Setup]
AppId={{536C2E58-DC0A-480A-A12F-794A855AE8D5}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
VersionInfoVersion={#NumericVersion}
AppPublisher=SmartCut
AppPublisherURL=https://github.com/pandyzhou/SmartCut-Assistant
DefaultDirName={localappdata}\Programs\SmartCut
DefaultGroupName=SmartCut
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutDir}
OutputBaseFilename=SmartCut-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
LicenseFile={#Stage}\LICENSE.txt
UninstallDisplayIcon={app}\SmartCutApp.exe
UninstallDisplayName={#AppName}
CloseApplications=yes
SetupLogging=yes

[Languages]
#ifdef ChineseIsl
Name: "chs"; MessagesFile: "{#ChineseIsl}"
#elif FileExists(AddBackslash(CompilerPath) + "Languages\ChineseSimplified.isl")
Name: "chs"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#else
Name: "en"; MessagesFile: "compiler:Default.isl"
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#Stage}\SmartCutApp.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Stage}\smartcut.exe"; DestDir: "{app}"; Flags: ignoreversion
; 程序自带的默认配置随版本更新；用户会改的词表和模型档位选择只在第一次安装时放进去。
Source: "{#Stage}\conf\*"; DestDir: "{app}\conf"; Excludes: "terms.txt,asr_terms.txt,llm.json"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#Stage}\conf\terms.txt"; DestDir: "{app}\conf"; Flags: onlyifdoesntexist uninsneveruninstall
Source: "{#Stage}\conf\asr_terms.txt"; DestDir: "{app}\conf"; Flags: onlyifdoesntexist uninsneveruninstall
Source: "{#Stage}\conf\llm.json"; DestDir: "{app}\conf"; Flags: onlyifdoesntexist uninsneveruninstall
; 字幕校对用的术语库。
Source: "{#Stage}\kb\*"; DestDir: "{app}\kb"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#Stage}\pr_bridge\*"; DestDir: "{app}\pr_bridge"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#Stage}\LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Stage}\THIRD_PARTY_NOTICES_DOTNET.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Stage}\SmartCut-dotnet.cdx.json"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\SmartCutApp.exe"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\SmartCutApp.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\SmartCutApp.exe"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; 程序运行时下载的 FFmpeg、llama.cpp 和日志一起删掉；
; 模型（models\）、设置（conf\settings.json）和 工作目录\ 是用户数据，卸载时保留。
Type: filesandordirs; Name: "{app}\bin"
Type: filesandordirs; Name: "{app}\logs"
