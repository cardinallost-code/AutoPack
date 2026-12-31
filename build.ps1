$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    dotnet publish .\AutoPack.csproj -c Release -o .\app --no-self-contained
    if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
} finally { Pop-Location }
