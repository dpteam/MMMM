; ============================================================================
;  MMMM — My Mir Mail Music. Установщик для Windows.
;
;  Собирается tools\build-installer.ps1, который подставляет версию:
;    iscc /DAppVersion=0.1.2 installer\mmmm.iss
;
;  Решения, которые здесь заложены, и почему:
;
;  * Установка в профиль пользователя ({localappdata}\Programs\MMMM), а не в
;    Program Files. Причина: alpha, которую раздают друзьям. UAC-запрос при
;    установке пугает, а прав администратора приложению не нужно вообще —
;    оно пишет только в свой каталог данных.
;
;  * WebView2 проверяется до установки. Без него приложение запускается и
;    показывает ошибку, но лучше сказать заранее и предложить скачать.
;
;  * Данные пользователя (библиотека, кэш, настройки) при удалении НЕ
;    удаляются. Стереть чужую библиотеку при деинсталляции — худшее, что
;    может сделать установщик. Путь показывается в финальном экране.
;
;  * Языки: русский и английский. Русский первым — основная аудитория.
; ============================================================================

#define AppName "MMMM"
#define AppFullName "MMMM — My Mir Mail Music"
#define AppPublisher "DPT"
#define AppUrl "https://github.com/dpteam/MMMM"
#define AppExe "MMMM.exe"

#ifndef AppVersion
  #define AppVersion "0.1.2"
#endif

[Setup]
; AppId — идентификатор приложения. Менять НЕЛЬЗЯ: по нему Windows понимает,
; что новая версия ставится поверх старой, а не рядом. Смена = второе
; приложение в «Установка и удаление программ».
AppId={{8E4C1D2A-7B3F-4A55-9C21-6F0B8D3E5A17}
AppName={#AppFullName}
AppVersion={#AppVersion}
AppVerName={#AppFullName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}/issues
AppUpdatesURL={#AppUrl}/releases

; Профиль пользователя: без UAC.
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppFullName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog

; x64 обязателен: 32-битной сборки нет.
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

OutputDir=..\dist\installer
OutputBaseFilename=MMMM-{#AppVersion}-setup
SetupIconFile=..\assets\icon\mmmm.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppFullName}

; Сжатие: lzma2/max даёт ~45 МБ вместо 53. Время сборки больше, но
; установщик качают люди, а собирает CI.
Compression=lzma2/max
SolidCompression=yes
LZMANumBlockThreads=4

WizardStyle=modern

; Минимальная Windows — 10 1607 (требование .NET 10).
MinVersion=10.0.14393

LicenseFile=..\LICENSE
; Информация перед установкой: что это alpha и что она делает.
InfoBeforeFile=alpha-notice.txt

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "autostart"; Description: "{cm:AutoStartProgram,{#AppFullName}}"; GroupDescription: "{cm:AutoStartProgramGroupDescription}"; Flags: unchecked

[Files]
; Всё, что лежит в publish\ после dotnet publish.
Source: "..\dist\installer\payload\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppFullName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\{cm:UninstallProgram,{#AppFullName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppFullName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon
Name: "{userstartup}\{#AppFullName}"; Filename: "{app}\{#AppExe}"; Tasks: autostart

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#StringChange(AppFullName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Удаляем только то, что создали сами в каталоге программы.
; Данные пользователя лежат в {localappdata}\MMMM и НЕ трогаются.
Type: filesandordirs; Name: "{app}\webview2"

[Code]
const
  // Ключи WebView2 Runtime. Проверяем оба разряда: на x64 он обычно в
  // WOW6432Node, но на некоторых сборках — в обычном.
  WV2_CLIENT = '{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';

function WebView2Version(RootKey: Integer; const SubKey: String): String;
var
  Value: String;
begin
  Result := '';
  if RegQueryStringValue(RootKey, SubKey, 'pv', Value) then
    Result := Value;
end;

function IsWebView2Installed(): Boolean;
begin
  Result :=
    (WebView2Version(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\' + WV2_CLIENT) <> '') or
    (WebView2Version(HKLM, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\' + WV2_CLIENT) <> '') or
    (WebView2Version(HKCU, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\' + WV2_CLIENT) <> '');
end;

function InitializeSetup(): Boolean;
var
  ErrorCode: Integer;
begin
  Result := True;

  if IsWebView2Installed() then
    exit;

  // Без WebView2 окно не откроется вообще. Честнее сказать это сейчас,
  // чем показывать «не удалось запустить WebView2» после установки.
  if MsgBox(
       'Для работы MMMM нужен Microsoft Edge WebView2 Runtime.' + #13#10 +
       'Он бесплатный и уже есть на большинстве компьютеров с Windows 10/11.' + #13#10#13#10 +
       'Открыть страницу загрузки сейчас?' + #13#10 +
       '(Установку можно продолжить, но приложение не запустится, пока компонент не установлен.)',
       mbConfirmation, MB_YESNO) = IDYES then
  begin
    ShellExec('open', 'https://go.microsoft.com/fwlink/p/?LinkId=2124703', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep <> usPostUninstall then
    exit;

  DataDir := ExpandConstant('{localappdata}\MMMM');

  if not DirExists(DataDir) then
    exit;

  // Библиотека, кэш и настройки остаются: удалить их молча — значит стереть
  // то, что человек собирал месяцами. Спрашиваем явно и по умолчанию «нет».
  if MsgBox(
       'Удалить данные MMMM?' + #13#10#13#10 +
       'Там лежат сохранённые треки, скачанная музыка и настройки:' + #13#10 +
       DataDir + #13#10#13#10 +
       'Если оставить, следующая установка подхватит всё как было.',
       mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
  begin
    DelTree(DataDir, True, True, True);
  end;
end;
