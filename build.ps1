$dotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) {
    $dotnet = "dotnet"
}
$env:DOTNET_ROOT = Split-Path $dotnet
$env:PATH = "$(Split-Path $dotnet);$env:PATH"
& $dotnet build "$PSScriptRoot\DeviceHub.slnx" -c Debug
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& $dotnet test "$PSScriptRoot\DeviceHub.slnx" -c Debug --no-build
exit $LASTEXITCODE
