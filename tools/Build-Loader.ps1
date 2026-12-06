param([string]$DependencyCache = '')
$ErrorActionPreference = 'Stop'
$fstRoot = Split-Path $PSScriptRoot -Parent
$fstBuild = Join-Path $fstRoot 'packages/loader-build'
if (!$DependencyCache) { $DependencyCache = Join-Path $fstRoot 'packages/loader-deps' }
$DependencyCache = [IO.Path]::GetFullPath($DependencyCache)
$fstNative = Join-Path $fstRoot 'native/BetterSteamTools'
$fstInfo = Get-Content -LiteralPath (Join-Path $fstRoot 'native/loader-source.json') -Raw | ConvertFrom-Json
Push-Location $fstRoot
try {
    & cmake -S "$fstNative/src" -B $fstBuild -A x64 '-DOST_ENABLE_UPDATER=OFF' '-DOST_BUILD_TESTS=ON' "-DOST_DEPS_DIR=$DependencyCache" "-DOPENSTEAMTOOL_VERSION=$($fstInfo.version)"
    if ($LASTEXITCODE -ne 0) { throw 'Native loader configuration failed' }
    & cmake --build $fstBuild --config Release --target family_sharing_tests family_sharing_config_tests dwmapi xinput1_4 --parallel 8
    if ($LASTEXITCODE -ne 0) { throw 'Native loader build failed' }
    & ctest --test-dir $fstBuild -C Release --output-on-failure
    if ($LASTEXITCODE -ne 0) { throw 'Native loader tests failed' }
    $fstOutput = Join-Path $fstRoot 'packaging/windows/loader'
    New-Item -ItemType Directory -Path $fstOutput -Force | Out-Null
    Add-Type -AssemblyName System.IO.Compression
    $fstArchivePath = Join-Path $fstOutput 'OpenSteamTool.zip'
    $fstTempArchive = $fstArchivePath + '.tmp'
    $fstEntries = [ordered]@{}
    foreach ($fstName in @('dwmapi.dll','xinput1_4.dll','OpenSteamTool.dll')) { $fstEntries[$fstName] = Join-Path $fstBuild "Release/$fstName" }
    $fstEntries['LICENSES/BetterSteamTools-GPL-3.0.txt'] = Join-Path $fstNative 'LICENSE'
    $fstEntries['LICENSES/Lua.txt'] = Join-Path $DependencyCache 'lua-src/doc/readme.html'
    $fstEntries['LICENSES/Protobuf.txt'] = Join-Path $DependencyCache 'protobuf-src/LICENSE'
    $fstEntries['LICENSES/Detours.txt'] = Join-Path $DependencyCache 'detours-src/LICENSE.md'
    $fstEntries['LICENSES/tomlplusplus.txt'] = Join-Path $DependencyCache 'tomlplusplus-src/LICENSE'
    $fstEntries['source.json'] = Join-Path $fstRoot 'native/loader-source.json'
    $fstStream = [IO.File]::Create($fstTempArchive)
    try {
        $fstZip = [IO.Compression.ZipArchive]::new($fstStream,[IO.Compression.ZipArchiveMode]::Create,$true)
        try {
            foreach ($fstName in $fstEntries.Keys) {
                $fstEntry = $fstZip.CreateEntry($fstName,[IO.Compression.CompressionLevel]::Optimal)
                $fstEntry.LastWriteTime = [DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
                $fstTarget = $fstEntry.Open()
                try { $fstBytes = [IO.File]::ReadAllBytes($fstEntries[$fstName]); $fstTarget.Write($fstBytes,0,$fstBytes.Length) } finally { $fstTarget.Dispose() }
            }
        } finally { $fstZip.Dispose() }
    } finally { $fstStream.Dispose() }
    Move-Item -LiteralPath $fstTempArchive -Destination $fstArchivePath -Force
    [ordered]@{Version=$fstInfo.version;Commit=$fstInfo.commit;ArchiveSHA256=(Get-FileHash -LiteralPath $fstArchivePath -Algorithm SHA256).Hash;Configuration='Release';UpdaterEnabled=$false} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fstOutput 'bundle.json') -Encoding UTF8
    # Include the source and actual dependency sources used in this build.
    New-Item -ItemType Directory -Path (Join-Path $fstRoot 'release') -Force | Out-Null
    & tar --exclude=.git -czf (Join-Path $fstRoot 'release/BetterSteamTools-source.tar.gz') -C $fstRoot native/BetterSteamTools native/loader-source.json tools/Build-Loader.ps1 -C $DependencyCache lua-src spdlog-src protobuf-src tomlplusplus-src detours-src
    if ($LASTEXITCODE -ne 0) { throw 'Loader source archive failed' }
    Copy-Item -LiteralPath (Join-Path $fstNative 'LICENSE') -Destination (Join-Path $fstRoot 'release/BetterSteamTools-LICENSE.txt') -Force
    Get-Item -LiteralPath $fstArchivePath
} finally { Pop-Location }
