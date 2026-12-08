# Builds dist\release\ArabicScreenTranslator.exe: the app plus the official
# .NET Desktop Runtime installer, which runs only when the runtime is missing.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$url = 'https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/11.0.0/windowsdesktop-runtime-11.0.0-win-x64.exe'
$sha512 = 'ca20dba0c69dd6ae3932d2a42beeeecc4f4ece0be084f9921b001c8acd4ece7999df73ede76b87b6ae0d34974112ddd1c828fafad487df27c25e59e7f794c059'

$work = Join-Path $PSScriptRoot 'dist\build'
$runtime = Join-Path $work (Split-Path $url -Leaf)
New-Item -ItemType Directory -Force $work | Out-Null
if (-not (Test-Path $runtime)) { Invoke-WebRequest $url -OutFile $runtime -UseBasicParsing }
if ((Get-FileHash $runtime -Algorithm SHA512).Hash -ne $sha512) {
    Remove-Item $runtime
    throw 'The .NET installer does not match its published SHA512. Run the script again.'
}

dotnet publish "$PSScriptRoot\app" -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o "$work\app"
if ($LASTEXITCODE) { throw 'App build failed' }
$version = ([xml](Get-Content "$PSScriptRoot\app\ArabicScreenTranslator.csproj" -Encoding UTF8)).Project.PropertyGroup.Version
dotnet build "$PSScriptRoot\launcher" -c Release -p:Version=$version "-p:AppExe=$work\app\ArabicScreenTranslator.exe" "-p:RuntimeExe=$runtime" -o "$work\launcher"
if ($LASTEXITCODE) { throw 'Launcher build failed' }

$out = Join-Path $PSScriptRoot 'dist\release'
New-Item -ItemType Directory -Force $out | Out-Null
Copy-Item "$work\launcher\ArabicScreenTranslator.exe" $out -Force
Get-FileHash "$out\ArabicScreenTranslator.exe" | Format-List
