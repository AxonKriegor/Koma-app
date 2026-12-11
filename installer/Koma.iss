; Instalador de Koma (Inno Setup 6). No se compila a mano: lo hace scripts\publish.ps1, que antes publica y firma dist\
; y le pasa la versión de Directory.Build.props (/DAppVersion), la huella del certificado (/DCertThumbprint), /DSelfSigned=1
; si es el certificado propio CN=Koma de las versiones de prueba, y la orden de firma (/Skomasign=… y /DSignInstaller) para que
; Inno Setup firme también el desinstalador: con Smart App Control, un desinstalador sin firma no se podría ejecutar.
;
; Instala solo para el usuario actual en %LOCALAPPDATA%\Programs\Koma, sin permisos de administrador. Piden elevación
; (un solo aviso de UAC para las dos) únicamente estas tareas opcionales:
;   - menú de Windows 11, solo con el certificado propio (SelfSigned): agregar Koma.cer a LocalMachine\TrustedPeople, para
;     que Windows acepte Koma-menu.msix. Con un certificado de una autoridad reconocida (Certum) no hace falta;
;   - cortafuegos: permitir el puerto 8790 de Compartir solo en redes privadas.
; Ningún paso abre una consola: lo que toca el sistema lo hace «Koma.exe --setup …» (app de ventana, que lanza netsh o
; PowerShell sin ventana); antes de copiar los archivos, los procesos del menú se cierran por WMI desde aquí mismo.
; La desinstalación quita menú, asociaciones, el paquete del menú y la regla, pero no borra %LOCALAPPDATA%\Koma ni las
; bibliotecas del usuario (solo pregunta si se quieren borrar los datos de Koma). Al actualizar desde la 0.1.x ofrece
; empezar de cero (Koma ya no importa los datos de otras apps desde la 0.2.0).

#ifndef AppVersion
  #error Falta /DAppVersion: compila con scripts\publish.ps1 (la versión sale de Directory.Build.props).
#endif
#ifndef CertThumbprint
  #define CertThumbprint ""
#endif
#ifndef SelfSigned
  #define SelfSigned "0"
#endif
; Sin Koma-menu.msix en dist\ (compilación sin certificado para el paquete) no se ofrece el menú de Windows 11.
#define HasMenu FileExists(AddBackslash(SourcePath) + "..\dist\Koma-menu.msix")

#define AppName "Koma"
; Nombre con el japonés (コマ) para las pantallas del instalador; los accesos directos se llaman solo «Koma».
#define AppTitle "Koma コマ"
#define AppExe "Koma.exe"
#define SharePort "8790"
#define ComicProgId "Koma.Comic"

; Un verbo del menú clásico: texto, icono y la orden «Koma.exe <flag> "<ruta>"».
; Multi = 1: con varias cosas elegidas, Windows lanza una orden por cada una (Koma.exe las junta en un solo shell).
#define Verb(str Key, str Text, str Flag, str Target, int Multi) \
  'Root: HKA; Subkey: "Software\Classes\' + Key + '"; ValueType: string; ValueName: "MUIVerb"; ValueData: "' + Text + '"; Flags: uninsdeletekey; Tasks: contextmenu' + NewLine + \
  'Root: HKA; Subkey: "Software\Classes\' + Key + '"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\' + AppExe + '"",0"; Tasks: contextmenu' + NewLine + \
  (Multi ? 'Root: HKA; Subkey: "Software\Classes\' + Key + '"; ValueType: string; ValueName: "MultiSelectModel"; ValueData: "Player"; Tasks: contextmenu' + NewLine : '') + \
  'Root: HKA; Subkey: "Software\Classes\' + Key + '\command"; ValueType: string; ValueName: ""; ValueData: """{app}\' + AppExe + '"" ' + Flag + ' ""' + Target + '"""; Tasks: contextmenu'

; Para un comprimido o PDF: abrir en el lector y convertir a CBZ.
#define Archive(str Ext) \
  Verb('SystemFileAssociations\' + Ext + '\shell\Koma.Abrir', 'Abrir con el lector de Koma', '--open', '%1', 1) + NewLine + \
  Verb('SystemFileAssociations\' + Ext + '\shell\Koma.Comprimir', 'Convertir a CBZ con Koma', '--compress', '%1', 1)

; Asociación de un formato de cómic con el lector (abrir con doble clic y «Abrir con»).
#define Assoc(str Ext) \
  'Root: HKA; Subkey: "Software\Classes\' + Ext + '"; ValueType: string; ValueName: ""; ValueData: "' + ComicProgId + '"; Flags: uninsdeletevalue; Tasks: associate' + NewLine + \
  'Root: HKA; Subkey: "Software\Classes\' + Ext + '\OpenWithProgids"; ValueType: string; ValueName: "' + ComicProgId + '"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate' + NewLine + \
  'Root: HKA; Subkey: "Software\Classes\Applications\' + AppExe + '\SupportedTypes"; ValueType: string; ValueName: "' + Ext + '"; ValueData: ""; Tasks: associate'

[Setup]
AppId={{F642290B-176B-4D1F-A371-FD3BAD18BCF1}
AppName={#AppTitle}
AppVersion={#AppVersion}
AppVerName={#AppTitle} {#AppVersion}
AppPublisher=Axon Kriegor
AppCopyright=© 2026 Axon Kriegor
VersionInfoCompany=Axon Kriegor
VersionInfoCopyright=© 2026 Axon Kriegor
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
DefaultDirName={localappdata}\Programs\Koma
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=Output
OutputBaseFilename=Koma-{#AppVersion}-setup
SetupIconFile=..\src\Koma.UI\Assets\Logo\koma.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ChangesAssociations=yes
CloseApplications=yes
RestartApplications=no
#ifdef SignInstaller
; Firma el instalador y el desinstalador con la orden que pasa publish.ps1 (/Skomasign=…).
SignTool=komasign
SignedUninstaller=yes
#endif

[Languages]
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"

[Tasks]
Name: "desktopicon"; Description: "Crear un acceso directo en el escritorio"; Flags: unchecked
Name: "associate"; Description: "Abrir los cómics .cbz, .cbr, .cb7 y .cbt con el lector de Koma"
#if HasMenu
#if SelfSigned == "1"
Name: "win11menu"; Description: "Menú de Windows 11: «Koma» en el clic derecho principal (pide permiso de administrador una vez, para confiar en el certificado de Koma)"
#else
Name: "win11menu"; Description: "Menú de Windows 11: «Koma» en el clic derecho principal"
#endif
#endif
Name: "contextmenu"; Description: "Menú clásico (en «Mostrar más opciones»; también sirve en Windows 10)"
Name: "firewall"; Description: "Permitir «Compartir» (lector desde el móvil, puerto {#SharePort}) solo en redes privadas (pide permiso de administrador)"; Flags: unchecked

[Files]
Source: "..\dist\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; Comment: "{#AppTitle}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Comment: "{#AppTitle}"; Tasks: desktopicon

[Registry]
; ---- Asociación con el lector (tarea «associate») ----
Root: HKA; Subkey: "Software\Classes\{#ComicProgId}"; ValueType: string; ValueName: ""; ValueData: "Cómic (Koma)"; Flags: uninsdeletekey; Tasks: associate
Root: HKA; Subkey: "Software\Classes\{#ComicProgId}\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"",0"; Tasks: associate
Root: HKA; Subkey: "Software\Classes\{#ComicProgId}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" --open ""%1"""; Tasks: associate
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "Koma"; Flags: uninsdeletekey; Tasks: associate
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" --open ""%1"""; Tasks: associate
{#Assoc(".cbz")}
{#Assoc(".cbr")}
{#Assoc(".cb7")}
{#Assoc(".cbt")}

; ---- Menú clásico (tarea «contextmenu»), registro en HKCU ----
; Carpetas: abrir (si tiene imágenes, el lector la abre como un capítulo), comprimir y un CBZ por capítulo.
{#Verb("Directory\shell\Koma.Abrir", "Abrir con el lector de Koma", "--open", "%1", 1)}
{#Verb("Directory\shell\Koma.Comprimir", "Comprimir a CBZ con Koma", "--compress", "%1", 1)}
{#Verb("Directory\shell\Koma.Capitulos", "Un CBZ por capítulo con Koma", "--chapters", "%1", 1)}
; Fondo de una carpeta abierta: esa carpeta.
{#Verb("Directory\Background\shell\Koma.Comprimir", "Comprimir esta carpeta a CBZ con Koma", "--compress", "%V", 0)}
; CBZ: abrir y editar.
{#Verb("SystemFileAssociations\.cbz\shell\Koma.Abrir", "Abrir con el lector de Koma", "--open", "%1", 1)}
{#Verb("SystemFileAssociations\.cbz\shell\Koma.Editar", "Editar CBZ con Koma", "--edit", "%1", 0)}
; Otros comprimidos y PDF (incluidos .tar y .cbt).
{#Archive(".cbr")}
{#Archive(".cb7")}
{#Archive(".cbt")}
{#Archive(".zip")}
{#Archive(".rar")}
{#Archive(".7z")}
{#Archive(".tar")}
{#Archive(".pdf")}
; Imágenes sueltas: un CBZ con ellas.
{#Verb("SystemFileAssociations\image\shell\Koma.Comprimir", "Crear un CBZ con Koma", "--compress", "%1", 1)}

[Run]
Filename: "{app}\{#AppExe}"; Description: "Abrir {#AppName}"; Flags: nowait postinstall skipifsilent
; Actualización lanzada desde Koma (Acerca de › Actualizaciones, /SILENT /KOMAUPDATE=1): se vuelve a abrir al terminar.
Filename: "{app}\{#AppExe}"; Flags: nowait; Check: KomaUpdate

[Code]
const
  CertThumbprint = '{#CertThumbprint}';
  SelfSigned = {#SelfSigned};

var
  // Al actualizar desde la 0.1.x: el usuario eligió empezar de cero.
  ResetData: Boolean;

// «Koma.exe --setup …» ya instalado: los pasos del sistema sin consola. Devuelve true si salió con 0.
function Setup(const Args: String): Boolean;
var
  Code: Integer;
begin
  Result := Exec(ExpandConstant('{app}\{#AppExe}'), '--setup ' + Args, '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

// Lo mismo con permiso de administrador: un solo aviso de UAC para todo lo que se le pase.
function SetupElevated(const Args: String): Boolean;
var
  Code: Integer;
begin
  Result := True;
  if Args = '' then exit;
  Result := ShellExec('runas', ExpandConstant('{app}\{#AppExe}'), '--setup ' + Args, '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

// ¿Lo lanzó Koma para actualizarse? (/KOMAUPDATE=1)
function KomaUpdate(): Boolean;
begin
  Result := ExpandConstant('{param:KOMAUPDATE|0}') = '1';
end;

// ¿Está ya Koma.cer en LocalMachine\TrustedPeople? Leer el almacén no necesita administrador.
function CertTrusted(): Boolean;
begin
  Result := (CertThumbprint <> '') and Setup('cert-trusted ' + CertThumbprint);
end;

// ¿Hay que confiar en el certificado para el menú de Windows 11? Solo con el propio (los de una autoridad ya lo son).
function NeedsCertTrust(): Boolean;
begin
  Result := (SelfSigned = 1) and not CertTrusted();
end;

// ¿Eligió el menú de Windows 11? (Solo existe la opción si el paquete viene en dist\.)
function WinMenuSelected(): Boolean;
begin
#if HasMenu
  Result := WizardIsTaskSelected('win11menu');
#else
  Result := False;
#endif
end;

function FirewallRuleExists(): Boolean;
begin
  Result := Setup('firewall-exists');
end;

// Antes de copiar: los Koma.exe del menú de Windows 11 que el Explorador dejó vivos (sueltan los archivos). Por WMI, sin
// consola, porque el Koma.exe ya instalado puede ser uno anterior sin «--setup».
procedure StopMenuServers();
var
  Wmi, Processes, Process: Variant;
  CommandLine: String;
  I: Integer;
begin
  try
    Wmi := CreateOleObject('WbemScripting.SWbemLocator');
    Processes := Wmi.ConnectServer('.', 'root\CIMV2').ExecQuery('SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = ''Koma.exe''');
    for I := 0 to Processes.Count - 1 do
    begin
      Process := Processes.ItemIndex(I);
      if not VarIsNull(Process.CommandLine) then
      begin
        CommandLine := Process.CommandLine;
        if Pos('--menu-server', CommandLine) > 0 then
          Process.Terminate();
      end;
    end;
  except
    // Sin WMI: Restart Manager (CloseApplications) cierra lo que quede.
  end;
end;

// ¿Hay una 0.1.x instalada? (la versión anterior que importaba datos de otras apps).
function PreviousIs01(): Boolean;
var
  Version: String;
begin
  Result := RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{F642290B-176B-4D1F-A371-FD3BAD18BCF1}_is1',
    'DisplayVersion', Version) and (Pos('0.1.', Version) = 1);
end;

// Al actualizar desde la 0.1.x: ofrece empezar de cero. Solo %LOCALAPPDATA%\Koma (bases, ajustes, copias y registros).
procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpReady) and PreviousIs01() and DirExists(ExpandConstant('{localappdata}\Koma')) then
    ResetData := WizardSilent() or (MsgBox('Desde esta versión Koma es independiente: ya no usa los datos que se importaron de otras aplicaciones.' + #13#10#13#10 +
      '¿Empezar de cero? Se borran los ajustes y el registro de Koma (' + ExpandConstant('{localappdata}\Koma') + '), como en el primer uso.' + #13#10 +
      'Tus carpetas de manga, series y CBZ no se tocan.', mbConfirmation, MB_YESNO) = IDYES);
end;

// Al actualizar desde Koma: la ventana se está cerrando (detiene sus módulos); se le dan unos segundos antes de que
// Restart Manager cierre a la fuerza lo que quede.
procedure WaitForKoma();
var
  Locator, Wmi, Processes: Variant;
  Tries: Integer;
begin
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Wmi := Locator.ConnectServer('.', 'root\CIMV2');
    for Tries := 1 to 40 do
    begin
      Processes := Wmi.ExecQuery('SELECT ProcessId FROM Win32_Process WHERE Name = ''Koma.exe'' AND NOT CommandLine LIKE ''%--menu-server%''');
      if Processes.Count = 0 then exit;
      Sleep(500);
    end;
  except
    // Sin WMI: Restart Manager (CloseApplications) cierra lo que quede.
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  StopMenuServers();
  if KomaUpdate() then WaitForKoma();
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Elevated, App: String;
  MenuOk: Boolean;
begin
  // Empezar de cero: ya con Koma cerrado (CloseApplications) y antes de copiar.
  if (CurStep = ssInstall) and ResetData then
    DelTree(ExpandConstant('{localappdata}\Koma'), True, True, True);
  if CurStep <> ssPostInstall then exit;
  App := ExpandConstant('{app}');

  // 1) Lo que pide administrador, junto.
  Elevated := '';
  if WinMenuSelected() and NeedsCertTrust() then
    Elevated := 'trust-cert "' + App + '\Koma.cer"';
  if WizardIsTaskSelected('firewall') and not FirewallRuleExists() then
    Elevated := Elevated + ' firewall-add {#SharePort} "' + App + '\{#AppExe}"';
  if Elevated <> '' then
  begin
    WizardForm.StatusLabel.Caption := 'Pidiendo permiso de administrador…';
    SetupElevated(Trim(Elevated));
  end;

  if WizardIsTaskSelected('firewall') and not FirewallRuleExists() then
    MsgBox('No se pudo crear la regla del cortafuegos para Compartir (¿se canceló el permiso de administrador?).' + #13#10 +
           'Windows lo preguntará la primera vez que enciendas Compartir.', mbInformation, MB_OK);

  // 2) El menú de Windows 11: el paquete sparse, con la carpeta de instalación como ubicación externa.
  if WinMenuSelected() then
  begin
    WizardForm.StatusLabel.Caption := 'Registrando el menú de Windows 11…';
    MenuOk := not NeedsCertTrust() and Setup('menu-add "' + App + '\Koma-menu.msix" "' + App + '"');
    if not MenuOk then
      MsgBox('No se pudo registrar el menú de Windows 11 (¿se canceló el permiso de administrador?).' + #13#10 +
             'El menú clásico sigue en «Mostrar más opciones». Puedes volver a ejecutar el instalador para intentarlo de nuevo.', mbInformation, MB_OK)
    else if not WizardSilent() and (MsgBox('El Explorador de Windows lee los menús solo al arrancar: para que aparezca ya «Koma» en el clic derecho hay que reiniciarlo.' + #13#10#13#10 +
                   'Se cierran las ventanas de carpetas abiertas y el escritorio vuelve solo en unos segundos. ¿Reiniciarlo ahora?' + #13#10 +
                   '(Si no, aparecerá la próxima vez que inicies sesión.)', mbConfirmation, MB_YESNO) = IDYES) then
      Setup('restart-explorer');
  end;
end;

// Desinstalar: mientras Koma.exe sigue ahí (usUninstall), el menú de Windows 11 y, con una sola elevación, la regla y el
// certificado; al final, si el usuario quiere, sus datos. Las bibliotecas (Documentos\Koma o las que haya elegido) nunca se tocan.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Elevated, Data: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    Setup('menu-servers-stop menu-remove');
    Elevated := '';
    if FirewallRuleExists() then
      Elevated := 'firewall-remove';
    if CertTrusted() then
      Elevated := Elevated + ' untrust-cert ' + CertThumbprint;
    if Elevated <> '' then
      if UninstallSilent() or (MsgBox('Para quitar la regla del cortafuegos y el certificado de Koma hace falta permiso de administrador. ¿Quitarlos ahora?',
                                      mbConfirmation, MB_YESNO) = IDYES) then
        SetupElevated(Trim(Elevated));
  end;

  if CurUninstallStep = usPostUninstall then
  begin
    Data := ExpandConstant('{localappdata}\Koma');
    if DirExists(Data) and not UninstallSilent() then
      if MsgBox('¿Borrar también los datos de Koma?' + #13#10#13#10 + Data + #13#10 +
                '(bases de datos, ajustes, copias de seguridad y registros)' + #13#10#13#10 +
                'Tus bibliotecas de manga y video no se tocan. Si guardaste alguna dentro de esa carpeta, contesta No.',
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(Data, True, True, True);
  end;
end;
