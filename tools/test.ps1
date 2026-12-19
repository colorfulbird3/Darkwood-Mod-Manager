# Run the executable test suite against an isolated local directory.
$ErrorActionPreference = 'Stop'
$previousRoot = $env:DMM_TEST_ROOT
$previousBase = $env:DMM_FAKE_BASE
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    dotnet build DarkwoodModManager.sln -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'DMM build failed' }

    # Only assembly identity and version are used by the offline loader checks.
    $work = Join-Path ([IO.Path]::GetTempPath()) ('dmm-' + [Guid]::NewGuid().ToString('N'))
    $stub = Join-Path $work 'stub'
    New-Item -ItemType Directory -Path $stub | Out-Null
    $project = Join-Path $stub 'BepInEx.csproj'
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net7.0</TargetFramework>
    <AssemblyVersion>5.4.23.0</AssemblyVersion>
  </PropertyGroup>
</Project>
"@ | Set-Content -LiteralPath $project -Encoding UTF8
    Copy-Item -LiteralPath NuGet.Config -Destination $stub
    dotnet build $project -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Could not build the offline test assembly' }

    $env:DMM_TEST_ROOT = Join-Path $work 'runs'
    $env:DMM_FAKE_BASE = Join-Path $stub 'bin\Release\net7.0\BepInEx.dll'
    & '.\tests\bin\Release\net7.0-windows\Dmm.Tests.exe'
    if ($LASTEXITCODE -ne 0) { throw 'DMM tests failed' }
}
finally {
    $env:DMM_TEST_ROOT = $previousRoot
    $env:DMM_FAKE_BASE = $previousBase
    Pop-Location
}
