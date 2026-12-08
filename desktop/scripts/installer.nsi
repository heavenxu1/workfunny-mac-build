Unicode True

!include "MUI2.nsh"
!include "LogicLib.nsh"

!ifndef APP_VERSION
  !define APP_VERSION "3.2.10"
!endif
!ifndef PUBLISH_DIR
  !define PUBLISH_DIR "..\dist\win-x64-standalone"
!endif
!ifndef OUT_FILE
  !define OUT_FILE "..\dist\WorkFunny-Core-Setup-standalone.exe"
!endif
!ifndef ICON_FILE
  !define ICON_FILE "..\assets\app-icon.ico"
!endif
!ifndef TOTAL_MB_TEXT
  !define TOTAL_MB_TEXT "257.2 MB"
!endif

Var WF_PROG_FILE

Name "WorkFunny Desktop ${APP_VERSION}"
OutFile "${OUT_FILE}"
InstallDir "$LOCALAPPDATA\Programs\WorkFunny"
InstallDirRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\WorkFunny" "InstallLocation"
RequestExecutionLevel user
ManifestDPIAware true
SetCompressor /SOLID lzma
ShowInstDetails show

; Windows PE Version Info (File Properties)
VIProductVersion "${APP_VERSION}.0"
VIAddVersionKey /LANG=2052 "ProductName" "WorkFunny Desktop"
VIAddVersionKey /LANG=2052 "CompanyName" "WorkFunny"
VIAddVersionKey /LANG=2052 "LegalCopyright" "Copyright © 2026 WorkFunny"
VIAddVersionKey /LANG=2052 "FileDescription" "WorkFunny Desktop 安装引擎"
VIAddVersionKey /LANG=2052 "FileVersion" "${APP_VERSION}.0"
VIAddVersionKey /LANG=2052 "ProductVersion" "${APP_VERSION}"

!define MUI_ICON "${ICON_FILE}"
!define MUI_UNICON "${ICON_FILE}"
!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN "$INSTDIR\WorkFunny.Host.exe"
!define MUI_FINISHPAGE_RUN_TEXT "打开 WorkFunny"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "SimpChinese"

!macro WF_UPDATE_PROGRESS PCT MB_SPAN STAGE_NAME
  ${If} $WF_PROG_FILE != ""
    ClearErrors
    FileOpen $9 "$WF_PROG_FILE" w
    ${IfNot} ${Errors}
      FileWriteUTF16LE $9 "${PCT}|${MB_SPAN}|${STAGE_NAME}"
      FileClose $9
    ${EndIf}
  ${EndIf}
!macroend

Function .onInit
  ReadEnvStr $WF_PROG_FILE "WF_PROGRESS_FILE"
FunctionEnd

!ifndef SELF_CONTAINED
Function EnsureDotNet10DesktopRuntime
  nsExec::ExecToStack 'powershell -NoProfile -Command "if (Get-Command dotnet -ErrorAction SilentlyContinue) { if ((dotnet --list-runtimes) -match \"Microsoft\.WindowsDesktop\.App 10\.\") { exit 0 } }; if (Test-Path \"HKLM:\SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App\") { $vals = (Get-Item \"HKLM:\SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App\").GetValueNames(); if ($vals -match \"^10\.\") { exit 0 } }; exit 1"'
  Pop $0
  IntCmp $0 0 done_runtime

  MessageBox MB_YESNO|MB_ICONQUESTION "WorkFunny Desktop 需要 .NET 10 Desktop Runtime (x64)。$\r$\n是否立即自动下载并安装官方 .NET 10 Desktop Runtime？" IDYES install_runtime IDNO open_download

install_runtime:
  DetailPrint "正在下载并安装 .NET 10 Desktop Runtime (x64)..."
  nsExec::ExecToLog 'powershell -NoProfile -ExecutionPolicy Bypass -Command "$ProgressPreference=\"SilentlyContinue\"; $tmp = Join-Path $env:TEMP \"windowsdesktop-runtime-10-win-x64.exe\"; Invoke-WebRequest -Uri \"https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe\" -OutFile $tmp; $p = Start-Process -FilePath $tmp -ArgumentList \"/install\",\"/quiet\",\"/norestart\" -Wait -PassThru; Remove-Item -Force $tmp -ErrorAction SilentlyContinue; exit $p.ExitCode"'
  Pop $1
  IntCmp $1 0 done_runtime
  MessageBox MB_ICONEXCLAMATION|MB_OK "自动安装 .NET 10 Desktop Runtime 未完成 (退出码 $1)，请手动前往微软官网安装后启动 WorkFunny。"
  ExecShell "open" "https://dotnet.microsoft.com/en-us/download/dotnet/10.0"
  Goto done_runtime

open_download:
  ExecShell "open" "https://dotnet.microsoft.com/en-us/download/dotnet/10.0"

done_runtime:
FunctionEnd
!endif

Section "Install"
  !insertmacro WF_UPDATE_PROGRESS "2" "0.0 / ${TOTAL_MB_TEXT}" "准备本地运行目录"

  ; Close any running instance cleanly before overwriting files
  SetDetailsPrint none
  nsExec::ExecToStack 'taskkill /F /IM WorkFunny.Host.exe'
  Pop $0
  Pop $1

!ifndef SELF_CONTAINED
  SetDetailsPrint listonly
  Call EnsureDotNet10DesktopRuntime
!endif

!ifdef PAYLOAD_NSH
  !include "${PAYLOAD_NSH}"
!else
  !insertmacro WF_UPDATE_PROGRESS "50" "${TOTAL_MB_TEXT}" "独立桌面运行组件"
  SetOutPath "$INSTDIR"
  File /r "${PUBLISH_DIR}\*.*"
!endif

  !insertmacro WF_UPDATE_PROGRESS "98" "${TOTAL_MB_TEXT}" "桌面快捷方式与组件注册"
  SetOutPath "$INSTDIR"
  CreateDirectory "$SMPROGRAMS\WorkFunny"
  CreateShortcut "$SMPROGRAMS\WorkFunny\WorkFunny.lnk" "$INSTDIR\WorkFunny.Host.exe" "" "$INSTDIR\WorkFunny.Host.exe" 0
  CreateShortcut "$DESKTOP\WorkFunny.lnk" "$INSTDIR\WorkFunny.Host.exe" "" "$INSTDIR\WorkFunny.Host.exe" 0

  WriteUninstaller "$INSTDIR\Uninstall.exe"

  ; Register in Windows Apps & Features
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\WorkFunny" "DisplayName" "WorkFunny Desktop"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\WorkFunny" "DisplayVersion" "${APP_VERSION}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\WorkFunny" "Publisher" "WorkFunny"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\WorkFunny" "DisplayIcon" "$INSTDIR\WorkFunny.Host.exe,0"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\WorkFunny" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\WorkFunny" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\WorkFunny" "NoModify" 1
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\WorkFunny" "NoRepair" 1

  !insertmacro WF_UPDATE_PROGRESS "100" "${TOTAL_MB_TEXT}" "全部组件准备就绪"
SectionEnd

Section "Uninstall"
  SetDetailsPrint none
  nsExec::ExecToStack 'taskkill /F /IM WorkFunny.Host.exe'
  Pop $0
  Pop $1

  Delete "$SMPROGRAMS\WorkFunny\WorkFunny.lnk"
  RMDir "$SMPROGRAMS\WorkFunny"
  Delete "$DESKTOP\WorkFunny.lnk"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\WorkFunny"
  RMDir /r "$INSTDIR"
SectionEnd
