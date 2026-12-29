; DropCopy installer (Inno Setup 6). Built by build.ps1, which passes the defines below.
; Installs for the current user without admin rights by default; carries FFmpeg inside.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef FfmpegVersion
  #define FfmpegVersion ""
#endif
#ifndef BinDir
  #define BinDir "..\src\DropCopy\bin\Release\net48"
#endif
#ifndef FfmpegDir
  #define FfmpegDir "..\.deps\ffmpeg"
#endif

[Setup]
AppId={{6B0E2F4A-8C1D-4E57-9A3B-D70C5E21F8A4}
AppName=DropCopy
AppVersion={#AppVersion}
AppVerName=DropCopy {#AppVersion}
AppPublisher=kostyamat
DefaultDirName={autopf}\DropCopy
DefaultGroupName=DropCopy
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputBaseFilename=DropCopy-{#AppVersion}-setup
SetupIconFile=..\src\DropCopy\Assets\DropCopy.ico
UninstallDisplayIcon={app}\DropCopy.exe
UninstallDisplayName=DropCopy
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
MinVersion=10.0
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
RestartApplications=no

[Languages]
; the first one is the default when Windows' language is not on the list
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "uk"; MessagesFile: "compiler:Languages\Ukrainian.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"

[CustomMessages]
en.CompFfmpeg=FFmpeg %1: repairs rescued video, audio and photos
en.TaskSendTo=Add DropCopy to the "Send to" menu (right-click a folder)
en.TaskDesktop=Desktop shortcut: folders can be dropped onto it
en.RunApp=Start DropCopy
en.NeedNet=DropCopy needs .NET Framework 4.8. It is part of Windows 10 (from version 1903) and Windows 11.%nUpdate Windows or install .NET Framework 4.8 from Microsoft.
uk.CompFfmpeg=FFmpeg %1: лагодження врятованих відео, аудіо й фото
uk.TaskSendTo=Додати DropCopy до меню «Надіслати» (правий клік на теці)
uk.TaskDesktop=Ярлик на робочому столі: на нього можна перетягувати теки
uk.RunApp=Запустити DropCopy
uk.NeedNet=DropCopy потребує .NET Framework 4.8. Він є в Windows 10 (з версії 1903) і Windows 11.%nОнови Windows або встанови .NET Framework 4.8 із сайту Microsoft.
es.CompFfmpeg=FFmpeg %1: repara vídeos, audios y fotos rescatados
es.TaskSendTo=Añadir DropCopy al menú «Enviar a» (clic derecho en una carpeta)
es.TaskDesktop=Acceso directo en el escritorio: se pueden soltar carpetas sobre él
es.RunApp=Iniciar DropCopy
es.NeedNet=DropCopy necesita .NET Framework 4.8. Viene con Windows 10 (desde la versión 1903) y Windows 11.%nActualiza Windows o instala .NET Framework 4.8 desde Microsoft.
ru.CompFfmpeg=FFmpeg %1: починка спасённых видео, аудио и фото
ru.TaskSendTo=Добавить DropCopy в меню «Отправить» (правый клик на папке)
ru.TaskDesktop=Ярлык на рабочем столе: на него можно перетаскивать папки
ru.RunApp=Запустить DropCopy
ru.NeedNet=DropCopy требует .NET Framework 4.8. Он есть в Windows 10 (с версии 1903) и Windows 11.%nОбновите Windows или установите .NET Framework 4.8 с сайта Microsoft.
de.CompFfmpeg=FFmpeg %1: repariert gerettete Videos, Audios und Fotos
de.TaskSendTo=DropCopy zum Menü „Senden an“ hinzufügen (Rechtsklick auf einen Ordner)
de.TaskDesktop=Desktopverknüpfung: Ordner lassen sich darauf ziehen
de.RunApp=DropCopy starten
de.NeedNet=DropCopy benötigt .NET Framework 4.8. Es ist Teil von Windows 10 (ab Version 1903) und Windows 11.%nAktualisiere Windows oder installiere .NET Framework 4.8 von Microsoft.

[Components]
Name: "main"; Description: "DropCopy"; Types: full compact custom; Flags: fixed
Name: "ffmpeg"; Description: "{cm:CompFfmpeg,{#FfmpegVersion}}"; Types: full

[Tasks]
Name: "sendto"; Description: "{cm:TaskSendTo}"
Name: "desktopicon"; Description: "{cm:TaskDesktop}"

[Registry]
; the program starts in the language chosen here, until the user picks another one in it
Root: HKCU; Subkey: "Software\DropCopy"; ValueType: string; ValueName: "Language"; ValueData: "{language}"; Flags: uninsdeletevalue uninsdeletekeyifempty
[Files]
Source: "{#BinDir}\DropCopy.exe"; DestDir: "{app}"; Flags: ignoreversion; Components: main
Source: "{#BinDir}\DropCopy.exe.config"; DestDir: "{app}"; Flags: ignoreversion; Components: main
; RAW conversion: LibRaw reads the RAW, exiftool copies the camera's data (both in BinDir, put there by build.ps1)
Source: "{#BinDir}\libraw.dll"; DestDir: "{app}"; Flags: ignoreversion; Components: main
Source: "{#BinDir}\exiftool\*"; DestDir: "{app}\exiftool"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: main
Source: "{#FfmpegDir}\ffmpeg.exe"; DestDir: "{app}\ffmpeg"; Flags: ignoreversion; Components: ffmpeg
Source: "{#FfmpegDir}\LICENSE.txt"; DestDir: "{app}\ffmpeg"; Flags: ignoreversion skipifsourcedoesntexist; Components: ffmpeg
Source: "{#FfmpegDir}\README.txt"; DestDir: "{app}\ffmpeg"; Flags: ignoreversion skipifsourcedoesntexist; Components: ffmpeg

[Icons]
Name: "{autoprograms}\DropCopy"; Filename: "{app}\DropCopy.exe"
Name: "{autodesktop}\DropCopy"; Filename: "{app}\DropCopy.exe"; Tasks: desktopicon
Name: "{usersendto}\DropCopy"; Filename: "{app}\DropCopy.exe"; Tasks: sendto

[Run]
Filename: "{app}\DropCopy.exe"; Description: "{cm:RunApp}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; FFmpeg updated by the program itself lives in the user profile
Type: filesandordirs; Name: "{localappdata}\DropCopy\ffmpeg"

[Code]
function IsDotNet48Installed: Boolean;
var
  Release: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM, 'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full', 'Release', Release) and (Release >= 528040);
end;

function InitializeSetup: Boolean;
begin
  Result := True;
  if not IsDotNet48Installed then
  begin
    MsgBox(CustomMessage('NeedNet'), mbError, MB_OK);
    Result := False;
  end;
end;
