; Установщик Rynda для Windows 10/11 x64 (NSIS 3, собирается на Linux: packaging/build-release.sh)
; Параметры из скрипта сборки: VERSION, SOURCE (папка опубликованного приложения), UNINSTALL_FILES и UNINSTALL_DIRS
; (установленные файлы и папки — удаляются только они), OUTFILE, ICON
Unicode true
SetCompressor /SOLID lzma

!include "MUI2.nsh"
!include "x64.nsh"
!include "FileFunc.nsh"

!define APP "Rynda"
!define PUBLISHER "Light Earth"
!define EXE "Rynda.Desktop.exe"
!define CLI "rynda.exe"
!define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\Rynda"

Name "${APP} ${VERSION}"
OutFile "${OUTFILE}"
InstallDir "$PROGRAMFILES64\${APP}"
RequestExecutionLevel admin
BrandingText "${APP} ${VERSION}"

VIProductVersion "${VERSION}.0"
VIAddVersionKey /LANG=1049 "ProductName" "${APP}"
VIAddVersionKey /LANG=1049 "CompanyName" "${PUBLISHER}"
VIAddVersionKey /LANG=1049 "FileDescription" "Установщик ${APP}"
VIAddVersionKey /LANG=1049 "FileVersion" "${VERSION}"
VIAddVersionKey /LANG=1049 "ProductVersion" "${VERSION}"
VIAddVersionKey /LANG=1049 "LegalCopyright" "${PUBLISHER}"

!define MUI_ICON "${ICON}"
!define MUI_UNICON "${ICON}"
!define MUI_ABORTWARNING
; Запуска с последней страницы нет: установщик работает с правами администратора, окно получило бы их же

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
; Язык - по языку Windows, незнакомый - русский
!insertmacro MUI_LANGUAGE "Russian"
!insertmacro MUI_LANGUAGE "English"
!macro TEXT NAME RU EN
  LangString ${NAME} ${LANG_RUSSIAN} "${RU}"
  LangString ${NAME} ${LANG_ENGLISH} "${EN}"
!macroend
!insertmacro TEXT T_X64 "Rynda работает только на 64-разрядной Windows." "Rynda works only on 64-bit Windows."
!insertmacro TEXT T_OLD "Прежняя копия Rynda в папке $1 не удалилась. Закройте Rynda и команду rynda и запустите установку снова." "The previous copy of Rynda in $1 was not removed. Close Rynda and the rynda command and run the setup again."
!insertmacro TEXT T_RUNNING "Rynda или команда rynda сейчас запущены. Закройте их и запустите удаление снова." "Rynda or the rynda command is running. Close them and run the uninstaller again."
!insertmacro TEXT T_BUSY "Часть файлов Rynda занята и не удалилась. Закройте программы, которые могут их использовать, и запустите удаление снова." "Some Rynda files are in use and were not removed. Close the programs that may use them and run the uninstaller again."
!insertmacro TEXT T_SHORTCUT "Ярлык на рабочем столе" "Desktop shortcut"
!insertmacro TEXT T_APP "Приложение Rynda и команда rynda (в папке установки)." "The Rynda app and the rynda command (in the installation folder)."
!insertmacro TEXT T_DESKTOP "Значок Rynda на рабочем столе." "The Rynda icon on the desktop."
!insertmacro TEXT T_UNINSTALL "Удалить ${APP}" "Uninstall ${APP}"

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "$(T_X64)"
    Abort
  ${EndIf}
  SetRegView 64
  ; Установка для всего компьютера: ярлыки - общие для всех пользователей, а не в профиле того, кто ввёл пароль в UAC
  SetShellVarContext all
  ; Прошлая папка установки - из 64-битной ветки реестра (InstallDirRegKey читает 32-битную). Ключ /D=папка важнее
  ReadRegStr $0 HKLM "Software\${APP}" "InstallDir"
  ${If} $0 != ""
  ${AndIf} $INSTDIR == "$PROGRAMFILES64\${APP}"
    StrCpy $INSTDIR $0
  ${EndIf}
FunctionEnd

Function un.onInit
  SetRegView 64
  SetShellVarContext all
FunctionEnd

; Выпуски до 2.0 ставили ярлыки в профиль того, кто устанавливал: рядом с общими они были бы вторыми
!macro OldShortcuts
  SetShellVarContext current
  Delete "$DESKTOP\${APP}.lnk"
  Delete "$SMPROGRAMS\${APP}\${APP}.lnk"
  Delete "$SMPROGRAMS\${APP}\Удалить ${APP}.lnk"
  Delete "$SMPROGRAMS\${APP}\Uninstall ${APP}.lnk"
  RMDir "$SMPROGRAMS\${APP}"
  SetShellVarContext all
!macroend

Section "Rynda" SecApp
  SectionIn RO
  ; Своя папка «Rynda» внутри выбранной; удаление всё равно стирает только установленные файлы
  ${GetFileName} "$INSTDIR" $0
  ${If} $0 != "${APP}"
    StrCpy $INSTDIR "$INSTDIR\${APP}"
  ${EndIf}
  ; Установка в другую папку - перенос: прежняя копия сначала удаляется своим деинсталлятором, иначе остались бы две
  ; копии с общими записями реестра и ярлыками
  ReadRegStr $1 HKLM "Software\${APP}" "InstallDir"
  ${If} $1 != ""
  ${AndIf} $1 != $INSTDIR
  ${AndIf} ${FileExists} "$1\Uninstall.exe"
    ExecWait '"$1\Uninstall.exe" /S _?=$1'
    ; Прежняя копия не удалилась (Rynda запущена): останавливаемся, пока обе копии целы
    ${If} ${FileExists} "$1\${EXE}"
      MessageBox MB_ICONEXCLAMATION "$(T_OLD)" /SD IDOK
      Abort
    ${EndIf}
    Delete "$1\Uninstall.exe"
    RMDir "$1"
  ${EndIf}
  !insertmacro OldShortcuts
  ; Обновление поверх: файлы перезаписываются; настройки и вход лежат в профиле пользователя и остаются
  SetOutPath "$INSTDIR"
  File /r "${SOURCE}/*"
  WriteUninstaller "$INSTDIR\Uninstall.exe"

  CreateDirectory "$SMPROGRAMS\${APP}"
  CreateShortcut "$SMPROGRAMS\${APP}\${APP}.lnk" "$INSTDIR\${EXE}" "" "$INSTDIR\${EXE}" 0
  CreateShortcut "$SMPROGRAMS\${APP}\$(T_UNINSTALL).lnk" "$INSTDIR\Uninstall.exe"

  WriteRegStr HKLM "Software\${APP}" "InstallDir" "$INSTDIR"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "DisplayName" "${APP}"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "Publisher" "${PUBLISHER}"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "DisplayIcon" "$INSTDIR\${EXE}"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "URLInfoAbout" "https://lightearth.ru/rynda"
  WriteRegStr HKLM "${UNINSTALL_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKLM "${UNINSTALL_KEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINSTALL_KEY}" "NoRepair" 1
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  WriteRegDWORD HKLM "${UNINSTALL_KEY}" "EstimatedSize" "$0"
SectionEnd

Section "$(T_SHORTCUT)" SecDesktop
  CreateShortcut "$DESKTOP\${APP}.lnk" "$INSTDIR\${EXE}" "" "$INSTDIR\${EXE}" 0
SectionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${SecApp} "$(T_APP)"
  !insertmacro MUI_DESCRIPTION_TEXT ${SecDesktop} "$(T_DESKTOP)"
!insertmacro MUI_FUNCTION_DESCRIPTION_END

; Файл занят (программа запущена): открыть его на запись не выйдет
!macro CheckBusy FILE
  ${If} ${FileExists} "${FILE}"
    ClearErrors
    FileOpen $0 "${FILE}" a
    ${If} ${Errors}
      MessageBox MB_ICONEXCLAMATION "$(T_RUNNING)" /SD IDOK
      Abort
    ${EndIf}
    FileClose $0
  ${EndIf}
!macroend

Section "Uninstall"
  ; До удаления — ни окно, ни команда rynda не должны работать: иначе часть файлов останется
  !insertmacro CheckBusy "$INSTDIR\${EXE}"
  !insertmacro CheckBusy "$INSTDIR\${CLI}"
  ; Только установленные файлы; не удалилось что-то — запись в «Приложениях» и деинсталлятор остаются, удаление можно повторить
  ClearErrors
  !include "${UNINSTALL_FILES}"
  ${If} ${Errors}
    MessageBox MB_ICONEXCLAMATION "$(T_BUSY)" /SD IDOK
    Abort
  ${EndIf}
  ; Папки — только опустевшие: чужие файлы в папке установки остаются
  !include "${UNINSTALL_DIRS}"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  ; Ярлыки и записи реестра - общие для всех копий: убираются, только если зарегистрирована именно эта
  ReadRegStr $0 HKLM "Software\${APP}" "InstallDir"
  ${If} $0 != ""
  ${AndIf} $0 != $INSTDIR
    Return
  ${EndIf}
  !insertmacro OldShortcuts
  Delete "$DESKTOP\${APP}.lnk"
  Delete "$SMPROGRAMS\${APP}\${APP}.lnk"
  Delete "$SMPROGRAMS\${APP}\Удалить ${APP}.lnk"
  Delete "$SMPROGRAMS\${APP}\Uninstall ${APP}.lnk"
  RMDir "$SMPROGRAMS\${APP}"
  DeleteRegKey HKLM "${UNINSTALL_KEY}"
  DeleteRegKey HKLM "Software\${APP}"
SectionEnd
