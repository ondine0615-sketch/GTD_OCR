; ScreenLens 설치 프로그램 (Inno Setup 6)
; 만들기: installer\build.ps1  (앱을 publish한 뒤 이 스크립트를 컴파일한다)
;
; 설치 프로그램에는 앱만 넣는다. 번역 모델·만화 인식 모델·번역 서버는 앱을 처음 켤 때
; '구성 요소 확인' 화면에서 고른 번역 방식에 맞춰 내려받는다 (내 API 키로 번역하면 번역 모델은 받지 않음).
; 받은 파일 위치: %LOCALAPPDATA%\ScreenLens\data

#define AppName "ScreenLens"
#define AppVersion "1.1.1"
#define AppExe "ScreenLens.exe"

[Setup]
AppId={{6C1B4E2A-3F5D-4B8E-9A71-5E2C9D0F4A13}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=ScreenLens
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; 내려받는 번역 모델의 이용 조건 (Gemma 약관의 사용 제한을 사용자에게 알리고 동의받는다)
LicenseFile=..\licenses\MODEL_LICENSE.txt
; 관리자 권한 없이 이 사용자에게만 설치
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Windows 10 2004 이상 (번역 창을 화면 캡처에서 빼는 기능)
MinVersion=10.0.19041
OutputDir=output
OutputBaseFilename=ScreenLens-Setup-{#AppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#AppExe}
CloseApplications=yes

[Languages]
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"

[Tasks]
Name: "desktopicon"; Description: "바탕 화면에 바로 가기 만들기"; Flags: unchecked
Name: "autostart"; Description: "Windows를 시작할 때 ScreenLens 자동 실행"

[Files]
Source: "publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; 설치 전에 구성 요소를 확인하는 스크립트 (설치되지 않고 임시 폴더에서만 쓴다)
Source: "prereq_check.ps1"; Flags: dontcopy

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\{#AppName} 제거"; Filename: "{uninstallexe}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; \
  ValueData: """{app}\{#AppExe}"""; Flags: uninsdeletevalue; Tasks: autostart

[Run]
; 설치가 끝나면 바로 실행: 첫 실행 때 번역 방식을 고르고 필요한 파일을 내려받는다
Filename: "{app}\{#AppExe}"; Description: "ScreenLens 실행 (번역 방식 고르기·파일 내려받기)"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{cmd}"; Parameters: "/c taskkill /im {#AppExe} /f"; Flags: runhidden; RunOnceId: "StopApp"

[Code]
// ── 설치 전 구성 요소 확인 ─────────────────────────────────────────────
// 맨 앞 페이지에서 이 PC에 필요한 것이 있는지 확인하고, 빠진 OCR 언어팩은 체크하면 먼저 설치한다
// (언어팩 설치만 관리자 권한이 필요해서 그때만 확인 창이 뜬다).
// Visual C++ 런타임은 앱 폴더에 함께 넣어 두었으므로 설치할 필요가 없다.
// 모델 파일(약 3GB)은 앱을 처음 켤 때 고른 번역 방식에 맞춰 내려받는다.
const
  CudaMinDriver = 580;  // 번역 서버(CUDA 13)가 GPU를 쓰려면 필요한 NVIDIA 드라이버 버전
  NeedGb = 4;           // 첫 실행 때 내려받는 파일(GPU용 약 3GB) + 여유

var
  PrereqPage: TWizardPage;
  PrereqList: TNewCheckListBox;
  PrereqNote: TNewStaticText;
  DriverButton: TNewButton;
  PrereqChecked: Boolean;
  IdxJa, IdxEn, IdxZh: Integer;

function PowerShellExe(): String;
begin
  if IsWin64 then Result := ExpandConstant('{sysnative}\WindowsPowerShell\v1.0\powershell.exe')
  else Result := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
end;

function GetVal(const Lines: TArrayOfString; const Key: String): String;
var I: Integer;
begin
  Result := '';
  for I := 0 to GetArrayLength(Lines) - 1 do
    if Pos(Key + '=', Lines[I]) = 1 then
    begin
      Result := Copy(Lines[I], Length(Key) + 2, Length(Lines[I]));
      Exit;
    end;
end;

function HasLang(const Ocr, Prefix: String): Boolean;
begin
  Result := Pos(',' + Prefix, ',' + Lowercase(Ocr)) > 0;
end;

function RunCheck(var Lines: TArrayOfString): Boolean;
var Rc: Integer; OutFile: String;
begin
  OutFile := ExpandConstant('{tmp}\prereq.txt');
  DeleteFile(OutFile);
  Exec(PowerShellExe(), '-NoProfile -ExecutionPolicy Bypass -File "' + ExpandConstant('{tmp}\prereq_check.ps1') + '" "' + OutFile + '"',
    '', SW_HIDE, ewWaitUntilTerminated, Rc);
  Result := LoadStringsFromFile(OutFile, Lines);
end;

// 언어팩 한 줄: 있으면 회색 체크(바꿀 수 없음), 없으면 체크해서 설치
function AddLang(const Title, Why: String; Known, Has, DefaultOn: Boolean): Integer;
begin
  if not Known then
    Result := PrereqList.AddCheckBox(Title, '확인 못 함', 0, False, False, False, False, nil)
  else if Has then
    Result := PrereqList.AddCheckBox(Title, '있음', 0, True, False, False, False, nil)
  else
    Result := PrereqList.AddCheckBox(Title + ' — ' + Why, '없음 · 체크하면 설치', 0, DefaultOn, True, False, False, nil);
end;

procedure FillPrereqs();
var
  L: TArrayOfString;
  Ocr, Gpu, GpuVer: String;
  Known: Boolean;
  Major, FreeGb: Integer;
  Notes: String;
begin
  PrereqList.Items.Clear;
  IdxJa := -1; IdxEn := -1; IdxZh := -1;
  DriverButton.Visible := False;
  Notes := '';
  if not RunCheck(L) then
  begin
    PrereqList.AddCheckBox('구성 요소를 확인하지 못했어요', '앱을 처음 켤 때 다시 확인해요', 0, False, False, False, False, nil);
    Exit;
  end;

  Ocr := GetVal(L, 'ocr');
  Known := Ocr <> '?';
  IdxJa := AddLang('Windows OCR 일본어 언어팩', '화면의 일본어를 읽어요', Known, HasLang(Ocr, 'ja'), True);

  PrereqList.AddCheckBox('Visual C++ 런타임', '앱에 포함', 0, True, False, False, False, nil);

  Gpu := GetVal(L, 'gpu');
  GpuVer := GetVal(L, 'gpuver');
  Major := StrToIntDef(GetVal(L, 'gpumajor'), 0);
  if Gpu = '' then
  begin
    PrereqList.AddCheckBox('NVIDIA 그래픽카드', '없음 → CPU로 번역', 0, False, False, False, False, nil);
    Notes := Notes + 'NVIDIA 그래픽카드가 없어서 CPU로 번역해요. 새 페이지 하나에 몇 초 걸려요.' #13#10;
  end
  else if Major < CudaMinDriver then
  begin
    PrereqList.AddCheckBox(Gpu + ' 드라이버', GpuVer + ' → 업데이트 필요', 0, False, False, False, False, nil);
    Notes := Notes + 'GPU로 빠르게 번역하려면 NVIDIA 드라이버를 ' + IntToStr(CudaMinDriver) + ' 이상으로 업데이트하세요. 그 전까지는 CPU로 번역해요.' #13#10;
    DriverButton.Visible := True;
  end
  else
    PrereqList.AddCheckBox(Gpu + ' 드라이버', GpuVer + ' (GPU 사용)', 0, True, False, False, False, nil);

  FreeGb := StrToIntDef(GetVal(L, 'freegb'), -1);
  if (FreeGb >= 0) and (FreeGb < NeedGb) then
  begin
    PrereqList.AddCheckBox('디스크 여유 공간', IntToStr(FreeGb) + 'GB → 부족', 0, False, False, False, False, nil);
    Notes := Notes + '처음 켤 때 번역 모델을 받으려면 C 드라이브에 약 ' + IntToStr(NeedGb) + 'GB가 비어 있어야 해요.' #13#10;
  end
  else if FreeGb >= 0 then
    PrereqList.AddCheckBox('디스크 여유 공간', IntToStr(FreeGb) + 'GB', 0, True, False, False, False, nil);

  if GetVal(L, 'reboot') = '1' then
    Notes := Notes + 'Windows가 재시작을 기다리고 있어요. 언어팩 설치는 재시작한 뒤에 끝날 수 있어요.' #13#10;
  if Notes = '' then Notes := '모두 준비됐어요.';
  PrereqNote.Caption := Notes;
end;

procedure DriverButtonClick(Sender: TObject);
var Ec: Integer;
begin
  ShellExec('open', 'https://www.nvidia.com/ko-kr/drivers/', '', '', SW_SHOWNORMAL, ewNoWait, Ec);
end;

procedure InitializeWizard();
begin
  PrereqPage := CreateCustomPage(wpWelcome, '필요한 구성 요소 확인',
    '빠진 것이 체크돼 있으면 [다음]을 눌렀을 때 먼저 설치해요.');
  PrereqList := TNewCheckListBox.Create(PrereqPage);
  PrereqList.Parent := PrereqPage.Surface;
  PrereqList.SetBounds(0, 0, PrereqPage.SurfaceWidth, ScaleY(150));
  PrereqList.Flat := True;
  PrereqNote := TNewStaticText.Create(PrereqPage);
  PrereqNote.Parent := PrereqPage.Surface;
  PrereqNote.AutoSize := False;
  PrereqNote.WordWrap := True;
  PrereqNote.SetBounds(0, ScaleY(158), PrereqPage.SurfaceWidth, ScaleY(60));
  DriverButton := TNewButton.Create(PrereqPage);
  DriverButton.Parent := PrereqPage.Surface;
  DriverButton.Caption := 'NVIDIA 드라이버 받기';
  DriverButton.SetBounds(0, ScaleY(220), ScaleX(150), ScaleY(24));
  DriverButton.OnClick := @DriverButtonClick;
  DriverButton.Visible := False;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = PrereqPage.ID) and not PrereqChecked then
  begin
    PrereqChecked := True;
    ExtractTemporaryFile('prereq_check.ps1');
    PrereqNote.Caption := '확인하는 중...';
    WizardForm.Repaint;
    FillPrereqs();
  end;
end;

function Wanted(Idx: Integer): Boolean;
begin
  Result := (Idx >= 0) and PrereqList.ItemEnabled[Idx] and PrereqList.Checked[Idx];
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var Cmd: String; Ec: Integer;
begin
  Result := True;
  if CurPageID <> PrereqPage.ID then Exit;
  Cmd := '';
  if Wanted(IdxJa) then Cmd := Cmd + 'Add-WindowsCapability -Online -Name ''Language.OCR~~~ja-JP~0.0.1.0''; ';
  if Cmd = '' then Exit;

  PrereqNote.Caption := 'OCR 언어팩을 설치하는 중... (관리자 권한 확인 창에서 [예]를 눌러 주세요. 1~2분 걸려요)';
  WizardForm.NextButton.Enabled := False;
  WizardForm.Repaint;
  if not ShellExec('runas', PowerShellExe(),
       '-NoProfile -ExecutionPolicy Bypass -Command "Write-Host Installing OCR language packs...; ' + Cmd + '"',
       '', SW_SHOWMINIMIZED, ewWaitUntilTerminated, Ec) then
  begin
    WizardForm.NextButton.Enabled := True;
    PrereqNote.Caption := '언어팩 설치를 건너뛰었어요.';
    Result := MsgBox('언어팩을 설치하지 않았어요. 그대로 계속할까요?' #13#10 +
      '(나중에 앱 트레이 메뉴의 ''구성 요소 확인''에서 설치할 수 있어요)', mbConfirmation, MB_YESNO) = IDYES;
    Exit;
  end;
  WizardForm.NextButton.Enabled := True;
  // 실제로 설치됐는지 다시 확인해서 보여 준다
  FillPrereqs();
  if Wanted(IdxJa) then
    Result := MsgBox('언어팩 설치가 아직 끝나지 않았어요 (재시작이 필요할 수 있어요). 그대로 계속할까요?',
      mbConfirmation, MB_YESNO) = IDYES;
end;

// 제거할 때 내려받은 모델(수 GB)도 지울지 묻는다. 설정(%APPDATA%\ScreenLens)은 남긴다.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Data: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    Data := ExpandConstant('{localappdata}\ScreenLens\data');
    if DirExists(Data) then
      if MsgBox('내려받은 번역 모델과 만화 인식 모델도 지울까요?' #13#10 + Data, mbConfirmation, MB_YESNO) = IDYES then
        DelTree(Data, True, True, True);
  end;
end;
