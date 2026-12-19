param([string]$DetoursSource = '')
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    $arguments = @('-S', 'native/FstFamilyFix', '-B', 'packages/family-native', '-A', 'x64')
    if ($DetoursSource) { $arguments += "-DDETOURS_SOURCE=$DetoursSource" }
    cmake @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Family module configuration failed (CMake and Visual Studio C++ x64 tools are required)' }
    cmake --build packages/family-native --config Release
    if ($LASTEXITCODE -ne 0) { throw 'Family module build failed' }
    ctest --test-dir packages/family-native -C Release --output-on-failure
    if ($LASTEXITCODE -ne 0) { throw 'Family module tests failed' }
    New-Item -ItemType Directory -Force packages/family-module | Out-Null
    Copy-Item -LiteralPath packages/family-native/Release/FstFamilyFix.dll -Destination packages/family-module/FstFamilyFix.dll -Force
} finally { Pop-Location }
