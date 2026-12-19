; Pass /INPUTCHARSET UTF8 /DVERSION=x.y.z /DPAYLOAD=<extracted ZIP> /DOUTPUT=<setup.exe>
Unicode true
RequestExecutionLevel user
!include "MUI2.nsh"
!include "x64.nsh"
!define APP "羊村助手"
!define KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\SheepAssistantAvalonia"
!define MUI_ICON "..\src\SheepAssistant.Desktop\Assets\SheepAssistant.ico"
!define MUI_UNICON "${MUI_ICON}"
Name "${APP} ${VERSION} (x64)"
OutFile "${OUTPUT}"
InstallDir "$LOCALAPPDATA\Programs\SheepAssistantAvalonia"
SetCompressor /SOLID lzma
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "${APP}"
VIAddVersionKey "FileDescription" "${APP} 安装程序 (x64)"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "SheepAssistant contributors"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "需要 64 位 Windows。"
    Abort
  ${EndIf}
FunctionEnd

Section "Install"
  SetShellVarContext current
  SetOutPath "$INSTDIR\app"
  File /r "${PAYLOAD}\*"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  CreateShortcut "$SMPROGRAMS\${APP} (Avalonia).lnk" "$INSTDIR\app\SheepAssistant.exe"
  WriteRegStr HKCU "${KEY}" "DisplayName" "${APP} (Avalonia x64)"
  WriteRegStr HKCU "${KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${KEY}" "DisplayIcon" "$INSTDIR\app\SheepAssistant.exe"
  WriteRegStr HKCU "${KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${KEY}" "NoRepair" 1
SectionEnd

Section "Uninstall"
  SetShellVarContext current
  Delete "$SMPROGRAMS\${APP} (Avalonia).lnk"
  DeleteRegKey HKCU "${KEY}"
  ; Only remove the private payload. User settings live outside the install tree.
  IfFileExists "$INSTDIR\app\SheepAssistant.exe" 0 +2
    RMDir /r "$INSTDIR\app"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
SectionEnd
