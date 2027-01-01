# Збирає installer\Output\NEXUS-Setup-<версія>.exe. Чого бракує (.NET 10 SDK, Inno Setup), встановлює через winget.
param([string]$Version = "2.0.0", [string]$DiscordAppId = "")
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

function Install($id) {
    winget install --id $id -e --source winget --accept-package-agreements --accept-source-agreements
    $env:Path = [Environment]::GetEnvironmentVariable("Path","Machine") + ";" + [Environment]::GetEnvironmentVariable("Path","User")
}
function Find-Iscc {
    @("${env:ProgramFiles(x86)}\Inno Setup 6", "$env:ProgramFiles\Inno Setup 7", "${env:ProgramFiles(x86)}\Inno Setup 7",
      "$env:LOCALAPPDATA\Programs\Inno Setup 6", "$env:LOCALAPPDATA\Programs\Inno Setup 7") |
        ForEach-Object { Join-Path $_ "ISCC.exe" } | Where-Object { Test-Path $_ } | Select-Object -First 1
}

function Has-Sdk10($exe) { [bool]((Get-Command $exe -ErrorAction SilentlyContinue) -and (& $exe --list-sdks | Select-String "^10\.")) }

# Якщо системний dotnet не має SDK 10, ставимо його в окрему папку (без прав адміністратора, інші SDK не чіпаються).
$dotnet = "dotnet"
if (-not (Has-Sdk10 $dotnet)) {
    $local = "$env:LOCALAPPDATA\NEXUS-build\dotnet"
    $dotnet = "$local\dotnet.exe"
    if (-not (Has-Sdk10 $dotnet)) {
        Write-Host "Завантаження .NET 10 SDK у $local ..."
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        $script = "$env:TEMP\dotnet-install.ps1"
        Invoke-WebRequest "https://dot.net/v1/dotnet-install.ps1" -OutFile $script -UseBasicParsing
        & $script -Channel 10.0 -InstallDir $local
        if (-not (Has-Sdk10 $dotnet)) { throw ".NET 10 SDK не встановився." }
    }
    $env:DOTNET_ROOT = $local
}
if (-not (Find-Iscc)) { Install "JRSoftware.InnoSetup" }
$iscc = Find-Iscc
if (-not $iscc) { throw "Inno Setup не знайдено. Встановіть його з https://jrsoftware.org/isdl.php" }

$config = "Services\DiscordPresence.cs"
$original = [IO.File]::ReadAllText("$PSScriptRoot\$config")
try {
    if ($DiscordAppId) {
        if ($DiscordAppId -notmatch '^\d{15,22}$') { throw "Application ID має складатися лише з цифр." }
        [IO.File]::WriteAllText("$PSScriptRoot\$config", $original.Replace('BuiltInApplicationId = ""', "BuiltInApplicationId = `"$DiscordAppId`""))
    }
    if (Test-Path out) { Remove-Item out -Recurse -Force }
    & $dotnet publish Nexus.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:Version=$Version -o out
    if ($LASTEXITCODE -ne 0) { throw "Збірка NEXUS не вдалася." }
    & $iscc "/DAppVersion=$Version" installer\nexus.iss
    if ($LASTEXITCODE -ne 0) { throw "Збірка інсталятора не вдалася." }
}
finally { [IO.File]::WriteAllText("$PSScriptRoot\$config", $original) }
Write-Host "Готово: installer\Output\NEXUS-Setup-$Version.exe"