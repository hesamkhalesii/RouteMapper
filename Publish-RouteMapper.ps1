$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    dotnet publish .\RouteMapper.csproj -c Release -r win-x64 --self-contained true -p:PublishProfile=FolderProfile -o .\artifacts\publish\win-x64
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $LASTEXITCODE" }
    $exe = Join-Path $PSScriptRoot 'artifacts\publish\win-x64\RouteMapper.exe'
    if (-not (Test-Path $exe -PathType Leaf)) { throw "Published executable not found: $exe" }
    Write-Host "Publish OK: $exe"
    $compiler = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    $iscc = if ($compiler) { $compiler.Source } else { Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe' }
    if (Test-Path $iscc -PathType Leaf) {
        & $iscc .\RouteMapper_Setup.iss
        if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed: $LASTEXITCODE" }
        Write-Host "Installer: InstallerOutput\RouteMapper_Setup.exe"
    } else {
        Write-Warning "Inno Setup 6 compiler not found. Open RouteMapper_Setup.iss in Inno Setup and Compile."
    }
} finally { Pop-Location }
