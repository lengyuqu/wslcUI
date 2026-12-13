; wslcUI 安装脚本（Inno Setup 7）
;
; 用法：iscc installer\wslcUI.iss
;   输出：bin\installer\wslcUI-<版本>-setup.exe
;
; 版本号从发布目录里的 wslcUI.exe 读（csproj 的 <Version> 推导而来），
; 不在本文件里重复写死，避免和 csproj 漂移。
;
; 换发布目录：iscc /DPublishDir=..\bin\publish\其它目录 installer\wslcUI.iss

#ifndef PublishDir
  #define PublishDir "..\bin\publish\inno"
#endif

#if !FileExists(PublishDir + "\wslcUI.exe")
  #error 发布目录里没有 wslcUI.exe。先跑 dotnet publish，或用 /DPublishDir= 指定目录。
#endif

#define AppName "wslcUI"
#define AppExe "wslcUI.exe"
; ⚠️ 本文件不含任何版本常量 —— 发版**只改 `src/wslcUI/wslcUI.csproj` 的 `<Version>`**，
;    tag `vX.Y.Z` ↔ csproj 对齐即可，安装包文件名与 VersionInfo 自动跟随（已实测：
;    csproj 1.4.1 → 产出 `wslcUI-1.4.1-setup.exe`，其 FileVersion=1.4.1.0 / ProductVersion=1.4.1）。
; GetVersionNumbersString 返回四段（X.Y.Z.0），安装包文件名只留三段（X.Y.Z）
#define FullVersion GetVersionNumbersString(PublishDir + "\wslcUI.exe")
#define AppVersion Copy(FullVersion, 1, RPos(".", FullVersion) - 1)
#define AppPublisher "yuqu"
#define AppURL "https://github.com/lengyuqu/wslcUI"

[Setup]
; AppId 一旦发布就不要再改：它决定「升级时是覆盖旧版还是并排装第二份」。
AppId={{A7F3E9C2-4B18-4D6A-9E52-1C8B7F0D3A64}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
VersionInfoVersion={#FullVersion}
VersionInfoDescription={#AppName} 安装程序
VersionInfoProductName={#AppName}
VersionInfoProductVersion={#AppVersion}

; PrivilegesRequired=lowest 时 {autopf} 解析为 %LOCALAPPDATA%\Programs，
; 装到用户目录、不弹 UAC —— 容器管理不需要管理员，也没必要折腾提权。
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog

; 自包含发布只有 x64 产物
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

OutputDir=..\bin\installer
OutputBaseFilename={#AppName}-{#AppVersion}-setup
SetupIconFile=..\src\wslcUI\Assets\wslcUI.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}

; 236MB 的自包含运行时，用最强的压缩档
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ShowLanguageDialog=auto

; 安装向导展示 MIT 协议（仓库根目录 LICENSE）。不想让用户多点一次，
; 删掉这一行即可 —— MIT 不强制展示，但分发时附协议更稳妥。
LicenseFile=..\LICENSE

; 升级时提示关闭正在运行的实例（Restart Manager）
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
; issue #1 的核心诉求就是「能建一个带图标的桌面快捷方式」，默认勾上
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
; .pdb 不随安装包分发；其余原样铺开（含 Assets\ 下的图标与 XBF/PRI 资源）
Source: "{#PublishDir}\*"; DestDir: "{app}"; \
    Flags: ignoreversion recursesubdirs createallsubdirs; \
    Excludes: "*.pdb,*.xml"

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"; Comment: "WSL 容器图形管理器"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon; Comment: "WSL 容器图形管理器"

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; \
    Flags: nowait postinstall skipifsilent

[UninstallDelete]
; 只清理安装器自己生成的东西。%LOCALAPPDATA%\wslcUI\settings.json 是用户偏好，故意保留。
Type: filesandordirs; Name: "{app}"
