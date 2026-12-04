; Broadcast TV Playout & Ingest Engine — Dell EMC Windows Server Installer (Engine Only)
; Installs BroadcastEngineService.exe (with AJA NTV2 18.0 SDK + FFmpeg 8.1),
; configures D:\Clips, D:\Recordings, Windows Service with 7/24 crash auto-recovery,
; and opens Windows Firewall TCP port for remote MCR BroadcastControlUI connections.

#define MyAppName "Broadcast TV Playout & Ingest Engine"
#define MyAppShortName "BroadcastEngine"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "Broadcast Engineering"
#define MyServiceName "BroadcastEngineService"

[Setup]
AppId={{8F2A91D4-4C3B-4E2A-9B11-7D5E23A91C01}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppShortName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
OutputDir=..\dist
OutputBaseFilename=BroadcastEngineSetup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName={#MyAppName} (Server Engine)
VersionInfoVersion={#MyAppVersion}.0
VersionInfoDescription=Broadcast TV Playout & Ingest Engine — Dell EMC Server Installer

[Languages]
Name: "turkish"; MessagesFile: "compiler:Languages\Turkish.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "firewall"; Description: "Windows Güvenlik Duvarında uzak MCR kontrol portunu (TCP) aç"; Flags: checkedonce
Name: "overwriteconfig"; Description: "config\engine.json ayarlarını sihirbazdaki (SDI 1-2 OUT / 3-4 IN) değerlerle güncelle"; Flags: checkedonce
Name: "startservice"; Description: "Kurulum bitiminde BroadcastEngineService servisini otomatik başlat"; Flags: checkedonce

[Dirs]
Name: "{app}\config"
Name: "{app}\logs"
Name: "{app}\state"
Name: "{app}\cef"
Name: "{app}\cef\locales"

[InstallDelete]
; Clean up any older FFmpeg 8.x DLLs when upgrading on Dell EMC Server
Type: files; Name: "{app}\avformat-62.dll"
Type: files; Name: "{app}\avcodec-62.dll"
Type: files; Name: "{app}\avutil-60.dll"
Type: files; Name: "{app}\swscale-9.dll"
Type: files; Name: "{app}\swresample-6.dll"

[Files]
; Core Engine executable (compiled with AJA NTV2 SDK 18.0 + static C++ runtime)
Source: "..\build\BroadcastEngineService.exe"; DestDir: "{app}"; Flags: ignoreversion
; Required FFmpeg 7.1.1 shared runtime DLLs (Windows Server 2016/2019/2022 compatible)
Source: "..\build\avformat-61.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\build\avcodec-61.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\build\avutil-59.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\build\swscale-8.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\build\swresample-5.dll"; DestDir: "{app}"; Flags: ignoreversion
; Isolated CEF 131 Off-Screen HTML Renderer (Imsakiye / Broadcast HTML5 CG)
Source: "..\build\cef\BroadcastHtmlRenderer.exe"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\libcef.dll"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\chrome_elf.dll"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\icudtl.dat"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\resources.pak"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\chrome_100_percent.pak"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\chrome_200_percent.pak"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\v8_context_snapshot.bin"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\snapshot_blob.bin"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\libEGL.dll"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\libGLESv2.dll"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\d3dcompiler_47.dll"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\vk_swiftshader.dll"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\vk_swiftshader_icd.json"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\vulkan-1.dll"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\dxcompiler.dll"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\dxil.dll"; DestDir: "{app}\cef"; Flags: ignoreversion
Source: "..\build\cef\locales\tr.pak"; DestDir: "{app}\cef\locales"; Flags: ignoreversion
Source: "..\build\cef\locales\en-US.pak"; DestDir: "{app}\cef\locales"; Flags: ignoreversion
; Reference default config & documentation
Source: "..\config\engine.server.json"; DestDir: "{app}\config"; DestName: "engine.server.template.json"; Flags: ignoreversion
Source: "..\docs\DEPLOYMENT_DELL_EMC.md"; DestDir: "{app}\docs"; Flags: ignoreversion
Source: "..\docs\PROTOCOL.md"; DestDir: "{app}\docs"; Flags: ignoreversion

[Icons]
Name: "{group}\Yapılandırma Dosyası (engine.json)"; Filename: "notepad.exe"; Parameters: """{app}\config\engine.json"""
Name: "{group}\Motor Log Klasörü"; Filename: "{app}\logs"
Name: "{group}\{#MyAppName} Kaldır"; Filename: "{uninstallexe}"

[Run]
; Remove any existing service registration cleanly before creating updated one
Filename: "{sys}\sc.exe"; Parameters: "delete {#MyServiceName}"; Flags: runhidden waituntilterminated
; Create Windows Service (auto-start on Dell EMC boot)
Filename: "{sys}\sc.exe"; Parameters: "create {#MyServiceName} binPath= ""\""{app}\BroadcastEngineService.exe\"" --service --config \""{app}\config\engine.json\"""" start= auto DisplayName= ""{#MyAppName}"""; StatusMsg: "Windows Servisi kaydediliyor..."; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "description {#MyServiceName} ""7/24 1080i50 MXF OP1a Broadcast Playout, Live SDI Pass-through ve Ingest Motoru (AJA/DeckLink)"""; Flags: runhidden waituntilterminated
; Configure 7/24 automatic crash recovery (restart after 3s on failure)
Filename: "{sys}\sc.exe"; Parameters: "failure {#MyServiceName} reset= 86400 actions= restart/3000/restart/3000/restart/5000"; Flags: runhidden waituntilterminated
; Open Windows Firewall TCP port for remote BroadcastControlUI connections
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""BroadcastEngine Control RPC"""; Tasks: firewall; Flags: runhidden waituntilterminated
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""BroadcastEngine Control RPC"" dir=in action=allow protocol=TCP localport={code:GetIpcPort}"; Tasks: firewall; StatusMsg: "Güvenlik duvarı kuralı ekleniyor..."; Flags: runhidden waituntilterminated
; Start BroadcastEngineService immediately
Filename: "{sys}\sc.exe"; Parameters: "start {#MyServiceName}"; Tasks: startservice; StatusMsg: "BroadcastEngineService başlatılıyor..."; Flags: runhidden waituntilterminated

[UninstallRun]
Filename: "{sys}\sc.exe"; Parameters: "stop {#MyServiceName}"; RunOnceId: "StopSvc"; Flags: runhidden waituntilterminated
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM BroadcastHtmlRenderer.exe"; RunOnceId: "KillCef"; Flags: runhidden waituntilterminated
Filename: "{sys}\timeout.exe"; Parameters: "/t 2 /nobreak"; RunOnceId: "WaitSvc"; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "delete {#MyServiceName}"; RunOnceId: "DelSvc"; Flags: runhidden waituntilterminated
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""BroadcastEngine Control RPC"""; RunOnceId: "DelFw"; Flags: runhidden waituntilterminated

[Code]
var
  HardwarePage: TInputQueryWizardPage;
  PathsPage: TInputQueryWizardPage;
  BackendCombo: TNewComboBox;

function EscapeJsonPath(const S: string): string;
begin
  Result := S;
  StringChangeEx(Result, '\', '\\', True);
  StringChangeEx(Result, '"', '\"', True);
end;

function GetIpcPort(Param: string): string;
begin
  Result := Trim(PathsPage.Values[2]);
  if Result = '' then Result := '9550';
end;

procedure InitializeWizard();
var
  Lbl: TNewStaticText;
begin
  // Page 1: Broadcast Hardware Settings (AJA / DeckLink / Virtual)
  HardwarePage := CreateInputQueryPage(wpSelectDir,
    'Yayın Kartı ve Sunucu Ayarları (Dell EMC)',
    'AJA / SDI kart kanal ve sunucu kimlik bilgilerini girin.',
    'Bu ayarlar config\engine.json dosyasına yazılır ve istendiğinde sonradan düzenlenebilir.');

  HardwarePage.Add('Sunucu Kimliği (Node ID):', False);
  HardwarePage.Add('Kart İndeksi (0 = İlk AJA Kartı):', False);
  HardwarePage.Add('SDI Çıkış Kanalı (1 = Kanal 1 / SDI 1 Only):', False);
  HardwarePage.Add('SDI Giriş Kanalı (3 → SDI 3+4 IN):', False);

  HardwarePage.Values[0] := 'dell-master-01';
  HardwarePage.Values[1] := '0';
  HardwarePage.Values[2] := '1';
  HardwarePage.Values[3] := '3';

  Lbl := TNewStaticText.Create(HardwarePage);
  Lbl.Parent := HardwarePage.Surface;
  Lbl.Caption := 'Donanım Sürücüsü (Backend):';
  Lbl.Left := 0;
  Lbl.Top := HardwarePage.Edits[3].Top + HardwarePage.Edits[3].Height + 12;

  BackendCombo := TNewComboBox.Create(HardwarePage);
  BackendCombo.Parent := HardwarePage.Surface;
  BackendCombo.Style := csDropDownList;
  BackendCombo.Left := 0;
  BackendCombo.Top := Lbl.Top + Lbl.Height + 4;
  BackendCombo.Width := HardwarePage.SurfaceWidth;
  BackendCombo.Items.Add('aja');
  BackendCombo.Items.Add('virtual');
  BackendCombo.Items.Add('decklink');
  BackendCombo.ItemIndex := 0;

  // Page 2: Media Directories & Remote MCR Control Port
  PathsPage := CreateInputQueryPage(HardwarePage.ID,
    'MXF Medya Dizinleri ve Uzak Kontrol Portu',
    'Kliplerin okunacağı ve MXF kayıtların yazılacağı dizinleri doğrulayın.',
    'Ağdaki MCR bilgisayarlarından BroadcastControlUI bu TCP portuna bağlanır.');

  PathsPage.Add('MXF Klip Klasörü:', False);
  PathsPage.Add('MXF Kayıt (Ingest) Klasörü:', False);
  PathsPage.Add('Kontrol Sunucusu TCP Portu:', False);

  PathsPage.Values[0] := 'D:\Clips';
  PathsPage.Values[1] := 'D:\Recordings';
  PathsPage.Values[2] := '9550';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Result := '';
  // Stop running service cleanly AND terminate any stray BroadcastEngineService / CEF helper instances!
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop {#MyServiceName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(1200);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM BroadcastEngineService.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM BroadcastHtmlRenderer.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(600);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  CfgPath, ClipsDir, RecDir, Backend, NodeId, DevIdx, SdiOut, SdiIn, PortStr, JsonText: string;
begin
  if CurStep = ssPostInstall then
  begin
    ClipsDir := Trim(PathsPage.Values[0]);
    RecDir := Trim(PathsPage.Values[1]);
    PortStr := GetIpcPort('');
    NodeId := Trim(HardwarePage.Values[0]);
    DevIdx := Trim(HardwarePage.Values[1]);
    SdiOut := Trim(HardwarePage.Values[2]);
    SdiIn := Trim(HardwarePage.Values[3]);
    Backend := BackendCombo.Text;

    if NodeId = '' then NodeId := 'dell-master-01';
    if DevIdx = '' then DevIdx := '0';
    if SdiOut = '' then SdiOut := '1';
    if SdiIn = '' then SdiIn := '3';
    if ClipsDir = '' then ClipsDir := 'D:\Clips';
    if RecDir = '' then RecDir := 'D:\Recordings';

    // Create media folders if target drive exists
    if DirExists(ExtractFileDrive(ClipsDir) + '\') then ForceDirectories(ClipsDir);
    if DirExists(ExtractFileDrive(RecDir) + '\') then ForceDirectories(RecDir);

    CfgPath := ExpandConstant('{app}\config\engine.json');
    if (not FileExists(CfgPath)) or WizardIsTaskSelected('overwriteconfig') then
    begin
      JsonText :=
        '{' + #13#10 +
        '  "engine": {' + #13#10 +
        '    "node_id": "' + EscapeJsonPath(NodeId) + '",' + #13#10 +
        '    "role": "master",' + #13#10 +
        '    "video_standard": "1080i50",' + #13#10 +
        '    "audio_channels": 8,' + #13#10 +
        '    "audio_sample_rate": 48000,' + #13#10 +
        '    "clips_directory": "' + EscapeJsonPath(ClipsDir) + '",' + #13#10 +
        '    "recordings_directory": "' + EscapeJsonPath(RecDir) + '",' + #13#10 +
        '    "state_file": "' + EscapeJsonPath(ExpandConstant('{app}\state\playlist_state.json')) + '",' + #13#10 +
        '    "log_directory": "' + EscapeJsonPath(ExpandConstant('{app}\logs')) + '",' + #13#10 +
        '    "log_level": "INFO"' + #13#10 +
        '  },' + #13#10 +
        '  "hardware": {' + #13#10 +
        '    "backend": "' + Backend + '",' + #13#10 +
        '    "device_index": ' + DevIdx + ',' + #13#10 +
        '    "sdi_output_channel": ' + SdiOut + ',' + #13#10 +
        '    "sdi_output_mirror_channel": 0,' + #13#10 +
        '    "sdi_input_channel": ' + SdiIn + ',' + #13#10 +
        '    "sdi_input_secondary_channel": 4,' + #13#10 +
        '    "reference_source": "external",' + #13#10 +
        '    "pixel_format": "UYVY",' + #13#10 +
        '    "bypass_relay_on_shutdown": true,' + #13#10 +
        '    "playout_ring_frames": 32,' + #13#10 +
        '    "capture_ring_frames": 32,' + #13#10 +
        '    "preroll_frames": 125' + #13#10 +
        '  },' + #13#10 +
        '  "ingest": {' + #13#10 +
        '    "profile": "xdcam_hd422_50m",' + #13#10 +
        '    "video_bitrate_bps": 50000000,' + #13#10 +
        '    "gop_size": 12,' + #13#10 +
        '    "b_frames": 2,' + #13#10 +
        '    "audio_channels": 8,' + #13#10 +
        '    "audio_bit_depth": 24,' + #13#10 +
        '    "segment_minutes": 60,' + #13#10 +
        '    "default_source": "sdi_in"' + #13#10 +
        '  },' + #13#10 +
        '  "failsafe": {' + #13#10 +
        '    "mode": "ebu_bars",' + #13#10 +
        '    "tone_enabled": false,' + #13#10 +
        '    "auto_resume_state": true,' + #13#10 +
        '    "decode_timeout_ms": 200' + #13#10 +
        '  },' + #13#10 +
        '  "ipc": {' + #13#10 +
        '    "bind_address": "0.0.0.0",' + #13#10 +
        '    "port": ' + PortStr + ',' + #13#10 +
        '    "preview_shared_memory": "Global\\BroadcastEngine_Preview_v1",' + #13#10 +
        '    "preview_width": 640,' + #13#10 +
        '    "preview_height": 360' + #13#10 +
        '  },' + #13#10 +
        '  "graphics": {' + #13#10 +
        '    "show_on_standby": true,' + #13#10 +
        '    "logo": {' + #13#10 +
        '      "enabled": false,' + #13#10 +
        '      "logo_directory": "D:\\Logo",' + #13#10 +
        '      "file_path": "Semerkand_Tv_Logo_Corner_Hd.mov",' + #13#10 +
        '      "offset_x": 0,' + #13#10 +
        '      "offset_y": 0,' + #13#10 +
        '      "opacity": 1.0,' + #13#10 +
        '      "fade_ms": 400' + #13#10 +
        '    },' + #13#10 +
        '    "clock": {' + #13#10 +
        '      "enabled": false,' + #13#10 +
        '      "x": 1660,' + #13#10 +
        '      "y": 960,' + #13#10 +
        '      "font_family": "Segoe UI",' + #13#10 +
        '      "font_size": 44,' + #13#10 +
        '      "bold": true,' + #13#10 +
        '      "format": "HH:mm:ss",' + #13#10 +
        '      "text_color": "#FFFFFF",' + #13#10 +
        '      "box_enabled": true,' + #13#10 +
        '      "box_color": "#0F172A",' + #13#10 +
        '      "box_opacity": 0.78,' + #13#10 +
        '      "shadow_enabled": true,' + #13#10 +
        '      "opacity": 1.0,' + #13#10 +
        '      "fade_ms": 300' + #13#10 +
        '    },' + #13#10 +
        '    "html": {' + #13#10 +
        '      "enabled": false,' + #13#10 +
        '      "url": "",' + #13#10 +
        '      "opacity": 1.0,' + #13#10 +
        '      "fade_ms": 400' + #13#10 +
        '    },' + #13#10 +
        '    "banner": {' + #13#10 +
        '      "enabled": false,' + #13#10 +
        '      "banner_directory": "D:\\Logo\\banners",' + #13#10 +
        '      "file_path": "",' + #13#10 +
        '      "loop": false,' + #13#10 +
        '      "offset_x": 0,' + #13#10 +
        '      "offset_y": 0,' + #13#10 +
        '      "opacity": 1.0,' + #13#10 +
        '      "fade_ms": 300' + #13#10 +
        '    },' + #13#10 +
        '    "subtitle": {' + #13#10 +
        '      "enabled": false,' + #13#10 +
        '      "text": "",' + #13#10 +
        '      "scroll_enabled": true,' + #13#10 +
        '      "scroll_speed": 140,' + #13#10 +
        '      "y": 985,' + #13#10 +
        '      "bar_height": 68,' + #13#10 +
        '      "bg_color": "#FFFFFF",' + #13#10 +
        '      "bg_opacity": 0.95,' + #13#10 +
        '      "text_color": "#0F172A",' + #13#10 +
        '      "font_family": "Segoe UI",' + #13#10 +
        '      "font_size": 36,' + #13#10 +
        '      "bold": true,' + #13#10 +
        '      "opacity": 1.0,' + #13#10 +
        '      "fade_ms": 300' + #13#10 +
        '    }' + #13#10 +
        '  }' + #13#10 +
        '}' + #13#10;
      SaveStringToFile(CfgPath, JsonText, False);
    end;
  end;
end;
