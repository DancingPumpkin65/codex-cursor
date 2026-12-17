# Publishes a single self-contained CodexCursor.exe into dist\.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
dotnet publish (Join-Path $root 'src\CodexCursor.csproj') -c Release -o (Join-Path $root 'dist')
