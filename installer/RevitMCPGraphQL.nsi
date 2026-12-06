; Revit MCP GraphQL: single-file installer (NSIS 3, Unicode).
; One Setup.exe installs, per user and without admin rights:
;   - the Revit add-in for each selected Revit version  -> %APPDATA%\Autodesk\Revit\Addins\<year>
;   - the MCP server revit-mcp.exe (no Python needed) and example scripts -> %LOCALAPPDATA%\Programs\RevitMCPGraphQL
;   - the "revit" MCP server in Claude Desktop (and Claude Code when its CLI is installed)
;
; Built by build/package.ps1:
;   makensis /DVERSION=1.2.3 /DSTAGE=<staging dir> /DOUTFILE=<Setup.exe> installer\RevitMCPGraphQL.nsi
; STAGE layout:
;   addin\<year>\RevitMCPGraphQL.addin + addin\<year>\RevitMCPGraphQL\*   (one folder per supported Revit version)
;   mcp\revit-mcp.exe, mcp\version.txt, mcp\scripts\*

Unicode true
ManifestDPIAware true
SetCompressor /SOLID lzma

!ifndef VERSION
  !define VERSION "0.0.0"
!endif
!ifndef STAGE
  !error "Pass /DSTAGE=<staging dir> (see build/package.ps1)"
!endif
!ifndef OUTFILE
  !define OUTFILE "RevitMCPGraphQL-${VERSION}-Setup.exe"
!endif

!define PRODUCT "RevitMCPGraphQL"
!define PRODUCT_NAME "Revit MCP GraphQL"
!define PUBLISHER "chuongmep.com"
!define URL "https://github.com/GraphBIM/RevitMCPGraphQL"
!define UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${PRODUCT}"
!define ADDINS "$APPDATA\Autodesk\Revit\Addins"

Name "${PRODUCT_NAME} ${VERSION}"
OutFile "${OUTFILE}"
InstallDir "$LOCALAPPDATA\Programs\${PRODUCT}"
RequestExecutionLevel user
BrandingText "${PRODUCT_NAME} ${VERSION}"

!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "x64.nsh"

!define MUI_ABORTWARNING
!define MUI_COMPONENTSPAGE_SMALLDESC
!define MUI_WELCOMEPAGE_TEXT "This installs the ${PRODUCT_NAME} add-in for Revit and the MCP server that lets AI assistants (Claude Desktop, Claude Code, VS Code, Cursor...) read and edit your Revit model.$\r$\n$\r$\nNo administrator rights and no Python are needed.$\r$\n$\r$\nClose Revit before you continue."
!define MUI_FINISHPAGE_TEXT "Done.$\r$\n$\r$\n1. Restart Claude Desktop (quit it from the tray icon).$\r$\n2. Start Revit and open a project: the add-in starts its server by itself (Add-Ins tab > MCP GraphQL).$\r$\n3. Ask Claude, for example: $\"How many walls are in the model?$\"$\r$\n$\r$\nOther MCP clients: use the command$\r$\n$INSTDIR\revit-mcp.exe"
!define MUI_FINISHPAGE_LINK "Documentation"
!define MUI_FINISHPAGE_LINK_LOCATION "${URL}"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

!ifndef VIVERSION
  !define VIVERSION "${VERSION}.0"
!endif
VIProductVersion "${VIVERSION}"
VIAddVersionKey "ProductName" "${PRODUCT_NAME}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "CompanyName" "${PUBLISHER}"
VIAddVersionKey "FileDescription" "${PRODUCT_NAME} installer"
VIAddVersionKey "LegalCopyright" "${PUBLISHER}"

; ---------------------------------------------------------------------------------------------------------------
; Wait until Revit is closed: its add-in DLLs are locked while it runs.
!macro WAIT_FOR_REVIT_CLOSED
  ${Do}
    ; exit code 0 = a Revit.exe process exists
    nsExec::ExecToStack 'cmd /c tasklist /FI "IMAGENAME eq Revit.exe" /NH | find /I "Revit.exe"'
    Pop $0
    Pop $1
    ${If} $0 != 0
      ${Break}
    ${EndIf}
    MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "Revit is running. Save your work, close Revit, then click Retry." /SD IDCANCEL IDRETRY +2
    Abort
  ${Loop}
!macroend

; One section per Revit version shipped in this release.
!macro ADDIN_SECTION YEAR
  Section "Revit ${YEAR}" SecRevit${YEAR}
    SetOutPath "${ADDINS}\${YEAR}"
    RMDir /r "${ADDINS}\${YEAR}\${PRODUCT}"
    File "${STAGE}\addin\${YEAR}\${PRODUCT}.addin"
    SetOutPath "${ADDINS}\${YEAR}\${PRODUCT}"
    File /r "${STAGE}\addin\${YEAR}\${PRODUCT}\*.*"
    DetailPrint "Revit ${YEAR} add-in -> ${ADDINS}\${YEAR}"
  SectionEnd
!macroend

; Select a Revit section only when that Revit is installed.
!macro ADDIN_DEFAULT YEAR
  ${IfNot} ${FileExists} "$PROGRAMFILES64\Autodesk\Revit ${YEAR}\Revit.exe"
    SectionSetFlags ${SecRevit${YEAR}} 0
  ${EndIf}
!macroend

; ---------------------------------------------------------------------------------------------------------------
Section "-Prepare"
  !insertmacro WAIT_FOR_REVIT_CLOSED
SectionEnd

SectionGroup /e "Revit add-in" SecAddins
  !include "${STAGE}\addin\sections.nsh"
SectionGroupEnd

Section "MCP server (revit-mcp.exe)" SecMcp
  SectionIn RO
  SetOutPath "$INSTDIR"
  ; replace an older version completely
  RMDir /r "$INSTDIR\scripts"
  Delete "$INSTDIR\revit-mcp.exe"
  File /r "${STAGE}\mcp\*.*"
  WriteUninstaller "$INSTDIR\Uninstall.exe"

  WriteRegStr HKCU "${UNINST_KEY}" "DisplayName" "${PRODUCT_NAME}"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINST_KEY}" "Publisher" "${PUBLISHER}"
  WriteRegStr HKCU "${UNINST_KEY}" "URLInfoAbout" "${URL}"
  WriteRegStr HKCU "${UNINST_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayIcon" "$INSTDIR\revit-mcp.exe"
  WriteRegStr HKCU "${UNINST_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "${UNINST_KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoRepair" 1
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  WriteRegDWORD HKCU "${UNINST_KEY}" "EstimatedSize" $0
SectionEnd

Section "Register in Claude Desktop / Claude Code" SecClaude
  nsExec::ExecToLog '"$INSTDIR\revit-mcp.exe" --register-claude'
  Pop $0
  ${If} $0 != 0
    DetailPrint "Could not update the Claude Desktop config (exit code $0)."
  ${EndIf}
  ; Claude Code (CLI), when installed
  nsExec::ExecToStack 'cmd /c where claude'
  Pop $0
  Pop $1
  ${If} $0 == 0
    nsExec::ExecToLog 'cmd /c claude mcp remove revit --scope user'
    Pop $0
    nsExec::ExecToLog 'cmd /c claude mcp add revit --scope user -- "$INSTDIR\revit-mcp.exe"'
    Pop $0
  ${EndIf}
SectionEnd

!include "${STAGE}\addin\descriptions.nsh"
!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${SecAddins} "The add-in that runs inside Revit. Versions found on this computer are preselected."
  !insertmacro MUI_DESCRIPTION_TEXT ${SecMcp} "The MCP server that AI clients start. Installed in $LOCALAPPDATA\Programs\${PRODUCT}."
  !insertmacro MUI_DESCRIPTION_TEXT ${SecClaude} "Adds the 'revit' MCP server to Claude Desktop (and Claude Code). Other settings are kept; a .bak copy is written."
  !insertmacro REVIT_DESCRIPTIONS
!insertmacro MUI_FUNCTION_DESCRIPTION_END

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "Revit needs 64-bit Windows." /SD IDOK
    Abort
  ${EndIf}
  !insertmacro REVIT_DEFAULTS
FunctionEnd

; ---------------------------------------------------------------------------------------------------------------
Section "Uninstall"
  !insertmacro WAIT_FOR_REVIT_CLOSED

  ${If} ${FileExists} "$INSTDIR\revit-mcp.exe"
    nsExec::ExecToLog '"$INSTDIR\revit-mcp.exe" --unregister-claude'
    Pop $0
  ${EndIf}
  nsExec::ExecToStack 'cmd /c where claude'
  Pop $0
  Pop $1
  ${If} $0 == 0
    nsExec::ExecToLog 'cmd /c claude mcp remove revit --scope user'
    Pop $0
  ${EndIf}

  ; the add-in, for every Revit version (only our own manifest and folder)
  FindFirst $0 $1 "${ADDINS}\*"
  ${DoWhile} $1 != ""
    ${If} ${FileExists} "${ADDINS}\$1\${PRODUCT}.addin"
      Delete "${ADDINS}\$1\${PRODUCT}.addin"
      RMDir /r "${ADDINS}\$1\${PRODUCT}"
      DetailPrint "Removed the Revit $1 add-in"
    ${EndIf}
    FindNext $0 $1
  ${Loop}
  FindClose $0

  RMDir /r "$INSTDIR\scripts"
  Delete "$INSTDIR\revit-mcp.exe"
  Delete "$INSTDIR\version.txt"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  DeleteRegKey HKCU "${UNINST_KEY}"
  ; Documents\RevitMCPGraphQL (your scripts, ribbon buttons, packaged add-ins) is kept on purpose.
  DetailPrint "Your scripts in Documents\${PRODUCT} were kept."
SectionEnd
