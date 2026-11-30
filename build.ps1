<#
.SYNOPSIS
    Builds the Native AOT release of elevate-broker into .\publish.
.NOTES
    Needs the .NET 10 SDK and the MSVC build tools ("Desktop development with C++"
    or the VS Build Tools C++ workload), which Native AOT uses for linking.
#>
$ErrorActionPreference = 'Stop'

# The AOT linker step looks for vswhere.exe on PATH.
$installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
if ((Test-Path (Join-Path $installer 'vswhere.exe')) -and -not (Get-Command vswhere.exe -ErrorAction SilentlyContinue)) {
    $env:PATH = "$installer;$env:PATH"
}

dotnet publish (Join-Path $PSScriptRoot 'src\ElevateBroker') -c Release -o (Join-Path $PSScriptRoot 'publish') -nologo
exit $LASTEXITCODE
