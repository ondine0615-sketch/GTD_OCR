# ScreenLens 설치 프로그램 만들기: 앱을 publish한 뒤 Inno Setup으로 컴파일한다.
# 결과: installer\output\ScreenLens-Setup-<버전>.exe
# (실행 중인 앱이 bin 폴더를 잠그지 않도록 빌드 중간 파일은 임시 폴더에 둔다)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$tmp = Join-Path $env:TEMP 'screenlens-publish'
if (Test-Path "$here\publish") { Remove-Item -Recurse -Force "$here\publish" }
dotnet publish "$here\..\ScreenLens\ScreenLens.csproj" -c Release -nologo -v q -o "$here\publish" "-p:BaseOutputPath=$tmp\bin\"
if ($LASTEXITCODE -ne 0) { throw 'publish 실패' }
# 글자 인식(onnxruntime)과 번역 서버(llama-server)는 Visual C++ 런타임이 필요한데, 깨끗한 Windows에는 없다.
# 관리자 권한 없이 설치하므로 재배포 패키지 대신 런타임 파일을 앱 폴더에 같이 넣는다(앱 로컬 배포).
foreach ($dll in 'vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll', 'msvcp140_1.dll', 'msvcp140_2.dll') {
    Copy-Item "$env:WINDIR\System32\$dll" "$here\publish\" -ErrorAction Stop
}
$iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
          "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6이 없어요: https://jrsoftware.org/isdl.php 에서 설치하세요.' }
& $iscc "$here\ScreenLens.iss"
if ($LASTEXITCODE -ne 0) { throw '설치 프로그램 컴파일 실패' }
Get-ChildItem "$here\output\*.exe" | Select-Object Name, @{n='MB'; e={[int]($_.Length / 1MB)}}
