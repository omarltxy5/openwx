; FSX Live Weather - Nullsoft Installer Script
; Builds a single-exe installer for FSXWeather.exe (FSUIPC4 weather injector)
;
; makensis.exe must be on PATH or referenced directly.
; Usage: makensis FSXWeather.nsi

!define APPNAME "FSX Live Weather"
!define APPVER "1.0.0.0"
!define EXENAME "FSXWeather.exe"
!define PUBLISHER "FSX Live Weather"

; --- Installer attributes ---
Name "${APPNAME} ${APPVER}"
OutFile "FSXWeather_Setup.exe"
InstallDir "D:\FSX\Modules"
InstallDirRegKey HKLM "Software\${APPNAME}" "InstallDir"
RequestExecutionLevel admin

; Modern UI
!include "MUI2.nsh"
!define MUI_ABORTWARNING
!define MUI_ICON "${NSISDIR}\Contrib\Graphics\Icons\modern-install.ico"
!define MUI_UNICON "${NSISDIR}\Contrib\Graphics\Icons\modern-uninstall.ico"

; Pages
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

; Languages
!insertmacro MUI_LANGUAGE "English"

; --- Version info ---
VIProductVersion "${APPVER}"
VIAddVersionKey "ProductName" "${APPNAME}"
VIAddVersionKey "FileVersion" "${APPVER}"
VIAddVersionKey "LegalCopyright" "${PUBLISHER}"
VIAddVersionKey "FileDescription" "${APPNAME} Installer"

Var FSXPATH

Function .onInit
    ; Try to locate an FSX installation from the registry.
    ; FSX (boxed):  HKLM\SOFTWARE\Microsoft\Microsoft Games\Flight Simulator\10.0  -> SetupPath
    ; FSX Steam:    HKLM\SOFTWARE\DovetailGames\FSX  -> Install_Path  (or ...\FSX-SE)
    ; FSX-SE:       HKLM\SOFTWARE\Microsoft\FSX-SE  -> SetupPath
    StrCpy $FSXPATH ""

    ReadRegStr $0 HKLM "SOFTWARE\Microsoft\Microsoft Games\Flight Simulator\10.0" "SetupPath"
    ${If} $0 != ""
        StrCpy $FSXPATH $0
    ${Else}
        ReadRegStr $0 HKLM "SOFTWARE\DovetailGames\FSX" "Install_Path"
        ${If} $0 != ""
            StrCpy $FSXPATH $0
        ${Else}
            ReadRegStr $0 HKLM "SOFTWARE\Microsoft\FSX-SE" "SetupPath"
            ${If} $0 != ""
                StrCpy $FSXPATH $0
            ${Else}
                ReadRegStr $0 HKLM "SOFTWARE\Microsoft\Microsoft Games\Flight Simulator\10.0" "SetupPath"
                ${If} $0 != ""
                    StrCpy $FSXPATH $0
                ${EndIf}
            ${EndIf}
        ${EndIf}
    ${EndIf}

    ${If} $FSXPATH != ""
        ; Strip trailing backslash and append Modules
        StrCpy $FSXPATH "$FSXPATH\Modules"
        Push $FSXPATH
        Exch $0
        ${Do} ; remove trailing backslash
            StrCpy $1 $0 1 -1
            ${If} $1 == "\"
                StrCpy $0 $0 -1
            ${Else}
                ${ExitDo}
            ${EndIf}
        ${Loop}
        Exch $0
        StrCpy $FSXPATH $0
    ${EndIf}
FunctionEnd

Section "Install" SEC01
    SetOutPath "$INSTDIR"
    File "${EXENAME}"

    ; Store install dir for the uninstaller / future runs
    WriteRegStr HKLM "Software\${APPNAME}" "InstallDir" "$INSTDIR"

    ; Uninstall registry keys
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" \
        "DisplayName" "${APPNAME}"
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" \
        "UninstallString" "$\"$INSTDIR\uninstall.exe$\""
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" \
        "DisplayVersion" "${APPVER}"
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" \
        "Publisher" "${PUBLISHER}"
    WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" \
        "NoModify" 1
    WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" \
        "NoRepair" 1

    ; Uninstaller
    WriteUninstaller "$INSTDIR\uninstall.exe"

    ; Shortcuts
    CreateDirectory "$SMPROGRAMS\${APPNAME}"
    CreateShortcut "$SMPROGRAMS\${APPNAME}\${APPNAME}.lnk" "$INSTDIR\${EXENAME}"
    CreateShortcut "$SMPROGRAMS\${APPNAME}\Uninstall.lnk" "$INSTDIR\uninstall.exe"
    CreateShortcut "$DESKTOP\${APPNAME}.lnk" "$INSTDIR\${EXENAME}"

    DetailPrint "Installed to: $INSTDIR"
SectionEnd

Section "Uninstall" SEC_UN
    Delete "$INSTDIR\${EXENAME}"
    Delete "$INSTDIR\uninstall.exe"
    Delete "$SMPROGRAMS\${APPNAME}\${APPNAME}.lnk"
    Delete "$SMPROGRAMS\${APPNAME}\Uninstall.lnk"
    RMDir "$SMPROGRAMS\${APPNAME}"
    Delete "$DESKTOP\${APPNAME}.lnk"
    DeleteRegKey HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}"
    DeleteRegKey HKLM "Software\${APPNAME}"
SectionEnd
