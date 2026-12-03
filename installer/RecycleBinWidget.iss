; Установщик «Виджета корзины» (Inno Setup 6).
; Собирается скриптом build.ps1: он публикует приложение в installer\publish и передаёт версию через /DAppVersion.
;
; Тихая установка для админов:
;   RecycleBinWidget-Setup.exe /VERYSILENT /TASKS="autostart,peek,sound" /LAYER=desktop
;   /LAYER= принимает desktop | normal | topmost.

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#define AppName "Виджет корзины"
#define AppExe "RecycleBinWidget.exe"
#define PublishDir "publish"

[Setup]
AppId={{8F3C2A71-5B6E-4C2D-9A41-7E0D3B5F1C24}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
VersionInfoVersion={#AppVersion}
VersionInfoDescription=Установщик «{#AppName}»
; Ставим только для текущего пользователя — права администратора не нужны.
PrivilegesRequired=lowest
DefaultDirName={autopf}\RecycleBinWidget
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
OutputDir=Output
OutputBaseFilename=RecycleBinWidget-Setup-{#AppVersion}
SetupIconFile=assets\icon.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
WizardStyle=modern
Compression=lzma2/ultra64
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
; Запущенный виджет закрываем сами (см. PrepareToInstall), Restart Manager не нужен.
CloseApplications=no

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "autostart"; Description: "Запускать виджет вместе с Windows"; GroupDescription: "Запуск:"
Name: "desktopicon"; Description: "Создать значок на рабочем столе"; GroupDescription: "Значки:"; Flags: unchecked
Name: "peek"; Description: "Показывать виджет, когда что-то удаляется (даже если он спрятан)"; GroupDescription: "Поведение:"
Name: "sound"; Description: "Звуковые эффекты"; GroupDescription: "Поведение:"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "Запустить виджет"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Настройки виджета и кэш WebView2.
Type: filesandordirs; Name: "{userappdata}\RecycleBinWidget"
Type: filesandordirs; Name: "{localappdata}\RecycleBinWidget"

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  RunValue = 'RecycleBinWidget';
  WebView2ClientKey = 'Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  WebView2Page = 'https://developer.microsoft.com/microsoft-edge/webview2/';

var
  LayerPage: TInputOptionWizardPage;

{ Закрывает запущенный виджет вместе с процессами WebView2, чтобы файлы можно было заменить или удалить. }
procedure KillWidget;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(500);
end;

function HasWebView2Version(RootKey: Integer; SubKey: String): Boolean;
var
  Version: String;
begin
  Result := RegQueryStringValue(RootKey, SubKey, 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0');
end;

function IsWebView2Installed: Boolean;
begin
  Result := HasWebView2Version(HKLM, 'SOFTWARE\WOW6432Node\' + WebView2ClientKey)
    or HasWebView2Version(HKLM, 'SOFTWARE\' + WebView2ClientKey)
    or HasWebView2Version(HKCU, 'Software\' + WebView2ClientKey);
end;

function InitializeSetup: Boolean;
var
  ErrorCode: Integer;
begin
  Result := True;
  if IsWebView2Installed then
    Exit;

  if SuppressibleMsgBox(
       'Для работы виджета нужен Microsoft Edge WebView2 Runtime, а на этом компьютере его нет.' + #13#10#13#10 +
       'Открыть страницу загрузки? Установку виджета можно продолжить, а WebView2 поставить потом.',
       mbConfirmation, MB_YESNO, IDNO) = IDYES then
    ShellExec('open', WebView2Page, '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
end;

function LayerIndexFromParam(Default: Integer): Integer;
var
  Value: String;
begin
  Value := Lowercase(ExpandConstant('{param:LAYER|}'));
  if Value = 'desktop' then
    Result := 0
  else if Value = 'normal' then
    Result := 1
  else if Value = 'topmost' then
    Result := 2
  else
    Result := Default;
end;

procedure InitializeWizard;
begin
  LayerPage := CreateInputOptionPage(wpSelectTasks,
    'Где показывать виджет',
    'Как виджет будет вести себя относительно других окон?',
    'Потом это можно поменять в меню значка в трее → «Расположение».',
    True, False);
  LayerPage.Add('На рабочем столе — всегда за окнами, не мешает работать');
  LayerPage.Add('Как обычное окно — поднимается, когда по нему щёлкнешь');
  LayerPage.Add('Поверх всех окон — всегда на виду');
  LayerPage.SelectedValueIndex := LayerIndexFromParam(StrToIntDef(GetPreviousData('Layer', '0'), 0));
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'Layer', IntToStr(LayerPage.SelectedValueIndex));
end;

function LayerName: String;
begin
  case LayerPage.SelectedValueIndex of
    1: Result := 'normal';
    2: Result := 'topmost';
  else
    Result := 'desktop';
  end;
end;

function BoolText(Value: Boolean): String;
begin
  if Value then
    Result := 'true'
  else
    Result := 'false';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  KillWidget;
  Result := '';
end;

{ Выбранные в мастере настройки передаём самому виджету: он сохранит их и пропишет автозапуск. }
procedure CurStepChanged(CurStep: TSetupStep);
var
  Params: String;
  ResultCode: Integer;
begin
  if CurStep <> ssPostInstall then
    Exit;

  Params := Format('--configure --layer=%s --peek=%s --sound=%s --autostart=%s', [
    LayerName,
    BoolText(WizardIsTaskSelected('peek')),
    BoolText(WizardIsTaskSelected('sound')),
    BoolText(WizardIsTaskSelected('autostart'))]);

  if not Exec(ExpandConstant('{app}\{#AppExe}'), Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Log('Не удалось запустить виджет для применения настроек.')
  else if ResultCode <> 0 then
    Log(Format('Виджет вернул код %d при применении настроек.', [ResultCode]));
end;

function InitializeUninstall: Boolean;
begin
  KillWidget;
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RegDeleteValue(HKEY_CURRENT_USER, RunKey, RunValue);
end;
