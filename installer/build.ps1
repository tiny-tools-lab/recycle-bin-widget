# Собирает установщик: публикует виджет (self-contained, .NET ставить не нужно) и компилирует RecycleBinWidget.iss.
# Результат: installer\Output\RecycleBinWidget-Setup-<версия>.exe
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'RecycleBinWidget\RecycleBinWidget.csproj'
$publish = Join-Path $PSScriptRoot 'publish'

$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Не найден Inno Setup 6 (ISCC.exe). Установите: winget install JRSoftware.InnoSetup' }

if (-not (Test-Path (Join-Path $PSScriptRoot 'assets\icon.ico'))) {
    & (Join-Path $PSScriptRoot 'make-icon.ps1')
}

# Версию даёт git-тег vX.Y.Z (см. RecycleBinWidget.csproj). Релиз собираем ровно с тега, иначе предупреждаем.
$tag = git -C $root describe --tags --exact-match --match 'v[0-9]*' 2>$null
if (-not $tag) {
    Write-Warning 'На текущем коммите нет тега vX.Y.Z: установщик получит номер последнего тега. Для релиза сначала: git tag vX.Y.Z'
} elseif (git -C $root status --porcelain) {
    Write-Warning "Есть незакоммиченные изменения: они попадут в сборку $tag, но не в тег."
}

Remove-Item $publish -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish $project -c Release -r win-x64 --self-contained true -o $publish -p:DebugType=none
if ($LASTEXITCODE -ne 0) { throw "dotnet publish завершился с кодом $LASTEXITCODE" }

$version = ([Version](Get-Item (Join-Path $publish 'RecycleBinWidget.exe')).VersionInfo.FileVersion).ToString(3)
& $iscc "/DAppVersion=$version" (Join-Path $PSScriptRoot 'RecycleBinWidget.iss')
if ($LASTEXITCODE -ne 0) { throw "ISCC завершился с кодом $LASTEXITCODE" }

Get-Item (Join-Path $PSScriptRoot "Output\RecycleBinWidget-Setup-$version.exe") |
    Select-Object FullName, @{ n = 'МБ'; e = { [math]::Round($_.Length / 1MB, 1) } }
