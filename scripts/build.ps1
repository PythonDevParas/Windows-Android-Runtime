[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [switch]$FrameworkDependent,
    [switch]$SkipBundledPython,
    [switch]$BuildInstaller
)

$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$DistDir = Join-Path $RepoRoot "dist"
$StagingDir = Join-Path $DistDir "WAR"

function Find-Tool {
    param([string[]]$Candidates)
    foreach ($c in $Candidates) {
        if (Test-Path $c) { return $c }
        $cmd = Get-Command $c -ErrorAction SilentlyContinue
        if ($cmd) { return $cmd.Source }
    }
    return $null
}

$DotnetExe = Find-Tool @(
    (Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"),
    "C:\Program Files\dotnet\dotnet.exe",
    "dotnet"
)
if (-not $DotnetExe) {
    throw ".NET 8 SDK not found. Install .NET 8 SDK or run dotnet-install.ps1."
}

$WinLibsBins = @()
$wingetPkgs = Join-Path $env:LOCALAPPDATA "Microsoft\WinGet\Packages"
if (Test-Path $wingetPkgs) {
    $WinLibsBins = Get-ChildItem -Path $wingetPkgs -Filter "gcc.exe" -Recurse -ErrorAction SilentlyContinue |
        Select-Object -ExpandProperty DirectoryName
}
$GccExe = Find-Tool (@($WinLibsBins | ForEach-Object { Join-Path $_ "gcc.exe" }) + @(
    (Join-Path $env:USERPROFILE ".winlibs\mingw64\bin\gcc.exe"),
    "C:\msys64\ucrt64\bin\gcc.exe",
    "gcc"
))
$GxxExe = Find-Tool (@($WinLibsBins | ForEach-Object { Join-Path $_ "g++.exe" }) + @(
    (Join-Path $env:USERPROFILE ".winlibs\mingw64\bin\g++.exe"),
    "C:\msys64\ucrt64\bin\g++.exe",
    "g++"
))
if (-not $GccExe -or -not $GxxExe) {
    throw "GCC/G++ compiler not found. Install BrechtSanders.WinLibs.POSIX.UCRT or MinGW-w64."
}

$MinGwBin = Split-Path -Parent $GccExe
$env:PATH = "$MinGwBin;$env:PATH"

Write-Host "Using dotnet : $DotnetExe"
Write-Host "Using gcc    : $GccExe"
Write-Host "Using g++    : $GxxExe"

New-Item -ItemType Directory -Force -Path $StagingDir | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $StagingDir "installer") | Out-Null

# 1. Build C11 native helpers DLL & lightweight window brander helper
Write-Host "==> Building WAR.Native.C.dll (C11)..."
$NativeCDir = Join-Path $RepoRoot "src\WAR.Native.C"
$NativeCOut = Join-Path $StagingDir "WAR.Native.C.dll"
& $GccExe -std=c11 -O2 -Wall -Wextra -shared `
    -DWAR_HELPERS_EXPORTS -DUNICODE -D_UNICODE `
    (Join-Path $NativeCDir "system_helpers.c") `
    -o $NativeCOut `
    -lkernel32 -ladvapi32 -lshell32 -lpsapi
if ($LASTEXITCODE -ne 0) { throw "Failed to compile WAR.Native.C.dll" }

Write-Host "==> Building war-window.exe (C11 Win32 window brander)..."
$WindowHelperOut = Join-Path $StagingDir "war-window.exe"
& $GccExe -std=c11 -O2 -Wall -Wextra -mwindows -municode `
    -DUNICODE -D_UNICODE `
    (Join-Path $NativeCDir "war_window.c") `
    -o $WindowHelperOut `
    -luser32 -lgdi32 -lkernel32 -lshell32
if ($LASTEXITCODE -ne 0) { throw "Failed to compile war-window.exe" }

Write-Host "==> Building store.exe (C11 Aurora Store launcher)..."
$StoreExeOut = Join-Path $StagingDir "store.exe"
$StoreIconArgs = @()
$WindresExe = Join-Path $MinGwBin "windres.exe"
$StoreIconPath = Join-Path $RepoRoot "icon\store-icon.ico"
if (-not (Test-Path $StoreIconPath)) {
    $StoreIconPath = Join-Path $RepoRoot "icon\WAR.ico"
}
$StoreResObj = $null
if ((Test-Path $WindresExe) -and (Test-Path $StoreIconPath)) {
    $StoreRc = Join-Path $env:TEMP ("war-store-" + [Guid]::NewGuid().ToString("N") + ".rc")
    $StoreResObj = Join-Path $env:TEMP ("war-store-" + [Guid]::NewGuid().ToString("N") + ".o")
    Set-Content -LiteralPath $StoreRc -Value ("1 ICON `"" + ($StoreIconPath -replace '\\', '/') + "`"") -Encoding ASCII
    & $WindresExe $StoreRc -O coff -o $StoreResObj
    if ($LASTEXITCODE -eq 0 -and (Test-Path $StoreResObj)) {
        $StoreIconArgs = @($StoreResObj)
    }
    Remove-Item -LiteralPath $StoreRc -Force -ErrorAction SilentlyContinue
}
& $GccExe -std=c11 -O2 -Wall -Wextra -mwindows -municode `
    -DUNICODE -D_UNICODE `
    (Join-Path $NativeCDir "store_launcher.c") `
    @StoreIconArgs `
    -o $StoreExeOut `
    -luser32 -lkernel32 -lshell32
if ($StoreResObj) { Remove-Item -LiteralPath $StoreResObj -Force -ErrorAction SilentlyContinue }
if ($LASTEXITCODE -ne 0) { throw "Failed to compile store.exe" }

Write-Host "==> Building WAR-Updater.exe (C11 standalone updater launcher)..."
$UpdaterExeOut = Join-Path $StagingDir "WAR-Updater.exe"
$UpdaterIconArgs = @()
$UpdaterIconPath = Join-Path $RepoRoot "icon\WAR-Updater.ico"
$UpdaterResObj = $null
if ((Test-Path $WindresExe) -and (Test-Path $UpdaterIconPath)) {
    $UpdaterRc = Join-Path $env:TEMP ("war-updater-" + [Guid]::NewGuid().ToString("N") + ".rc")
    $UpdaterResObj = Join-Path $env:TEMP ("war-updater-" + [Guid]::NewGuid().ToString("N") + ".o")
    Set-Content -LiteralPath $UpdaterRc -Value ("1 ICON `"" + ($UpdaterIconPath -replace '\\', '/') + "`"") -Encoding ASCII
    & $WindresExe $UpdaterRc -O coff -o $UpdaterResObj
    if ($LASTEXITCODE -eq 0 -and (Test-Path $UpdaterResObj)) {
        $UpdaterIconArgs = @($UpdaterResObj)
    }
    Remove-Item -LiteralPath $UpdaterRc -Force -ErrorAction SilentlyContinue
}
& $GccExe -std=c11 -O2 -Wall -Wextra -mwindows -municode `
    -DUNICODE -D_UNICODE `
    (Join-Path $NativeCDir "war_updater.c") `
    @UpdaterIconArgs `
    -o $UpdaterExeOut `
    -luser32 -lkernel32 -lshell32
if ($UpdaterResObj) { Remove-Item -LiteralPath $UpdaterResObj -Force -ErrorAction SilentlyContinue }
if ($LASTEXITCODE -ne 0) { throw "Failed to compile WAR-Updater.exe" }

Write-Host "==> Building WAR-FPS-Booster.exe (C11 standalone FPS optimizer launcher)..."
$FpsBoosterExeOut = Join-Path $StagingDir "WAR-FPS-Booster.exe"
$FpsBoosterIconArgs = @()
$FpsBoosterIconPath = Join-Path $RepoRoot "icon\WAR-FPS-Booster.ico"
$FpsBoosterResObj = $null
if ((Test-Path $WindresExe) -and (Test-Path $FpsBoosterIconPath)) {
    $FpsBoosterRc = Join-Path $env:TEMP ("war-fpsboost-" + [Guid]::NewGuid().ToString("N") + ".rc")
    $FpsBoosterResObj = Join-Path $env:TEMP ("war-fpsboost-" + [Guid]::NewGuid().ToString("N") + ".o")
    Set-Content -LiteralPath $FpsBoosterRc -Value ("1 ICON `"" + ($FpsBoosterIconPath -replace '\\', '/') + "`"") -Encoding ASCII
    & $WindresExe $FpsBoosterRc -O coff -o $FpsBoosterResObj
    if ($LASTEXITCODE -eq 0 -and (Test-Path $FpsBoosterResObj)) {
        $FpsBoosterIconArgs = @($FpsBoosterResObj)
    }
    Remove-Item -LiteralPath $FpsBoosterRc -Force -ErrorAction SilentlyContinue
}
& $GccExe -std=c11 -O2 -Wall -Wextra -mwindows -municode `
    -DUNICODE -D_UNICODE `
    (Join-Path $NativeCDir "war_fps_booster.c") `
    @FpsBoosterIconArgs `
    -o $FpsBoosterExeOut `
    -luser32 -lkernel32 -lshell32
if ($FpsBoosterResObj) { Remove-Item -LiteralPath $FpsBoosterResObj -Force -ErrorAction SilentlyContinue }
if ($LASTEXITCODE -ne 0) { throw "Failed to compile WAR-FPS-Booster.exe" }

# 2. Build C++20 native runtime bridge & ADB client DLL (fully static MinGW runtime)
Write-Host "==> Building WAR.Native.dll (C++20)..."
$NativeCppDir = Join-Path $RepoRoot "src\WAR.Native"
$NativeCppOut = Join-Path $StagingDir "WAR.Native.dll"
& $GxxExe -std=c++20 -O2 -Wall -Wextra -shared -static `
    -DWAR_NATIVE_EXPORTS -DUNICODE -D_UNICODE `
    (Join-Path $NativeCppDir "APKBridge.cpp") `
    (Join-Path $NativeCppDir "ApkSignatureVerifier.cpp") `
    (Join-Path $NativeCppDir "AppRegistryDb.cpp") `
    (Join-Path $NativeCppDir "AuroraBackend.cpp") `
    (Join-Path $NativeCppDir "AclLayer.cpp") `
    (Join-Path $NativeCppDir "AdbClient.cpp") `
    (Join-Path $NativeCppDir "GraphicsProbe.cpp") `
    (Join-Path $NativeCppDir "ProcessBridge.cpp") `
    (Join-Path $NativeCppDir "RuntimeBridge.cpp") `
    (Join-Path $NativeCppDir "WnrProbe.cpp") `
    -o $NativeCppOut `
    -lws2_32 -lbcrypt -lcrypt32 -lwinhttp -lopengl32 -lgdi32 -liphlpapi -lwinmm -lkernel32 -luser32
if ($LASTEXITCODE -ne 0) { throw "Failed to compile WAR.Native.dll" }

# 3. Publish C# WAR.Core (WAR.exe) with portable self-contained .NET 8 by default
Write-Host "==> Publishing WAR.Core (WAR.exe)..."
if (-not $FrameworkDependent) {
    Write-Host "    Mode: Portable self-contained .NET 8 (no external .NET install required)"
    # Clean stale files from earlier framework-dependent builds before staging self-contained runtime.
    if (Test-Path $StagingDir) {
        Get-ChildItem -Path $StagingDir -Exclude "WAR.Native.C.dll", "WAR.Native.dll", "war-window.exe", "store.exe", "WAR-Updater.exe", "WAR-FPS-Booster.exe", "installer", "scripts", "runtime", "storage", "Android.engine" |
            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    }
}
$CoreProj = Join-Path $RepoRoot "src\WAR.Core\WAR.Core.csproj"
$publishArgs = @(
    "publish", $CoreProj,
    "-c", $Configuration,
    "-r", "win-x64",
    "-o", $StagingDir
)
if ($FrameworkDependent) {
    $publishArgs += "--no-self-contained"
} else {
    $publishArgs += "--self-contained"
    $publishArgs += "-p:IncludeNativeLibrariesForSelfExtract=true"
}
& $DotnetExe @publishArgs
if ($LASTEXITCODE -ne 0) { throw "Failed to publish WAR.Core" }

# 3b. Publish standalone WAR-Uninstaller.exe alongside WAR.exe (shares .NET 8 runtime in dist\WAR)
Write-Host "==> Publishing WAR.Uninstaller (WAR-Uninstaller.exe)..."
$UninstallerProj = Join-Path $RepoRoot "src\WAR.Uninstaller\WAR.Uninstaller.csproj"
$uninstallerArgs = @(
    "publish", $UninstallerProj,
    "-c", $Configuration,
    "-r", "win-x64",
    "-o", $StagingDir
)
if ($FrameworkDependent) {
    $uninstallerArgs += "--no-self-contained"
} else {
    $uninstallerArgs += "--self-contained"
    $uninstallerArgs += "-p:IncludeNativeLibrariesForSelfExtract=true"
}
& $DotnetExe @uninstallerArgs
if ($LASTEXITCODE -ne 0) { throw "Failed to publish WAR.Uninstaller" }

# 4. Stage Python WAR Installer progress window + optional standalone PyInstaller bundle
Write-Host "==> Staging WAR.Installer and notices..."
$PyInstallerDir = Join-Path $RepoRoot "src\WAR.Installer"
$InstallerStage = Join-Path $StagingDir "installer"
if (-not $SkipBundledPython -and (Test-Path $InstallerStage)) {
    Remove-Item -Path $InstallerStage -Recurse -Force -ErrorAction SilentlyContinue
}
New-Item -ItemType Directory -Force -Path $InstallerStage | Out-Null
Copy-Item -Path (Join-Path $PyInstallerDir "*.py") -Destination $InstallerStage -Force
Copy-Item -Path (Join-Path $PyInstallerDir "requirements.txt") -Destination $InstallerStage -Force

New-Item -ItemType Directory -Force -Path (Join-Path $StagingDir "scripts") | Out-Null
Copy-Item -Path (Join-Path $RepoRoot "scripts\*.ps1") -Destination (Join-Path $StagingDir "scripts") -Force
Copy-Item -Path (Join-Path $RepoRoot "scripts\*.cmd") -Destination (Join-Path $StagingDir "scripts") -Force
Copy-Item -Path (Join-Path $RepoRoot "scripts\*.reg") -Destination (Join-Path $StagingDir "scripts") -Force -ErrorAction SilentlyContinue
if (Test-Path (Join-Path $RepoRoot "scripts\register_war_associations.reg")) {
    Copy-Item -Path (Join-Path $RepoRoot "scripts\register_war_associations.reg") -Destination $StagingDir -Force
}
$WarIconSrc = Join-Path $RepoRoot "icon\WAR.ico"
$IconStageDir = Join-Path $StagingDir "icon"
New-Item -ItemType Directory -Force -Path $IconStageDir | Out-Null
foreach ($iconFile in @("WAR.ico", "WAR-Updater.ico", "WAR-Uninstaller.ico", "WAR-FPS-Booster.ico", "APK.ico", "store-icon.ico", "War-icon.ico")) {
    $srcIco = Join-Path $RepoRoot ("icon\" + $iconFile)
    if (Test-Path $srcIco) {
        Copy-Item -Path $srcIco -Destination $IconStageDir -Force
    }
}
if (Test-Path $WarIconSrc) {
    Copy-Item -Path $WarIconSrc -Destination $InstallerStage -Force
}
Copy-Item -Path (Join-Path $RepoRoot "LICENSE") -Destination $StagingDir -Force
Copy-Item -Path (Join-Path $RepoRoot "THIRD_PARTY_NOTICES.md") -Destination $StagingDir -Force
Copy-Item -Path (Join-Path $RepoRoot "README.md") -Destination $StagingDir -Force
Copy-Item -Path (Join-Path $RepoRoot "CHANGELOG.md") -Destination $StagingDir -Force

# 4b. Embed portable Android.engine runtime folder when present (excludes user storage data)
$EngineSrc = Join-Path $RepoRoot "Android.engine"
$EngineDst = Join-Path $StagingDir "Android.engine"
if (Test-Path $EngineSrc) {
    Write-Host "==> Copying embedded Android.engine runtime into dist\WAR\Android.engine..."
    New-Item -ItemType Directory -Force -Path $EngineDst | Out-Null
    $storageSrc = Join-Path $EngineSrc "storage"
    $roboArgs = @($EngineSrc, $EngineDst, "/MIR", "/COPY:DAT", "/R:2", "/W:1", "/NP", "/NFL", "/NDL")
    if (Test-Path $storageSrc) {
        $roboArgs += @("/XD", $storageSrc)
    }
    & robocopy.exe @roboArgs | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Failed to copy Android.engine (robocopy exit code $LASTEXITCODE)." }
    New-Item -ItemType Directory -Force -Path (Join-Path $EngineDst "storage") | Out-Null

    $hasExe = (Test-Path (Join-Path $EngineDst "tinydroid.exe")) -or
              ((Get-ChildItem -Path $EngineDst -Filter "tinydroid*.exe" -ErrorAction SilentlyContinue).Count -gt 0)
    $hasImg = Test-Path (Join-Path $EngineDst "image\system")
    if (-not $hasExe -or -not $hasImg) {
        throw "Android.engine is incomplete: requires tinydroid.exe (or tinydroid*.exe) and image\system\."
    }
    Write-Host "    Embedded Android.engine verified (PolyForm Noncommercial License 1.0.0 notices preserved)."
} else {
    Write-Warning "Android.engine folder not found at '$EngineSrc'. dist\WAR will require an external Tinydroid runtime."
}

# 5. Syntax-check Python installer and optionally bundle standalone WARInstaller.exe (--onedir)
$PythonExe = Find-Tool @("python", "python3")
if ($PythonExe) {
    Write-Host "==> Syntax-checking WAR.Installer..."
    & $PythonExe -m py_compile `
        (Join-Path $PyInstallerDir "main.py") `
        (Join-Path $PyInstallerDir "progress_window.py") `
        (Join-Path $PyInstallerDir "ipc_client.py")
    if ($LASTEXITCODE -ne 0) { throw "Python syntax check failed." }

    if (-not $SkipBundledPython) {
        $hasPyInstaller = $false
        try {
            & $PythonExe -c "import PyInstaller, PySide6" 2>$null
            $hasPyInstaller = ($LASTEXITCODE -eq 0)
        } catch { $hasPyInstaller = $false }

        if ($hasPyInstaller) {
            Write-Host "==> Bundling portable WARInstaller.exe (--onedir, LGPL-friendly dynamic Qt DLLs)..."
            $PyWorkDir = Join-Path $DistDir "_pyinstaller_work"
            $PyOutDir = Join-Path $DistDir "_pyinstaller_out"
            Remove-Item -Path $PyWorkDir, $PyOutDir -Recurse -Force -ErrorAction SilentlyContinue
            $PyInstallerArgs = @(
                "-m", "PyInstaller",
                "--noconfirm", "--clean", "--onedir", "--windowed",
                "--name", "WARInstaller",
                "--distpath", $PyOutDir,
                "--workpath", $PyWorkDir,
                "--specpath", $PyWorkDir,
                "--paths", $PyInstallerDir,
                "--exclude-module", "PySide6.QtNetwork",
                "--exclude-module", "PySide6.QtSvg",
                "--exclude-module", "PySide6.QtXml",
                "--exclude-module", "PySide6.QtSql",
                "--exclude-module", "PySide6.QtTest",
                "--exclude-module", "PySide6.QtDBus",
                "--exclude-module", "PySide6.QtOpenGL",
                "--exclude-module", "PySide6.QtOpenGLWidgets",
                "--exclude-module", "PySide6.QtPdf",
                "--exclude-module", "PySide6.QtPrintSupport",
                "--exclude-module", "tkinter",
                "--exclude-module", "numpy",
                "--exclude-module", "PIL"
            )
            if (Test-Path $WarIconSrc) {
                $PyInstallerArgs += @("--icon", $WarIconSrc)
            }
            $PyInstallerArgs += (Join-Path $PyInstallerDir "main.py")
            & $PythonExe @PyInstallerArgs
            if ($LASTEXITCODE -ne 0) { throw "PyInstaller bundling failed." }

            $BuiltBundle = Join-Path $PyOutDir "WARInstaller"
            Copy-Item -Path (Join-Path $BuiltBundle "*") -Destination $InstallerStage -Recurse -Force
            Remove-Item -Path $PyWorkDir, $PyOutDir -Recurse -Force -ErrorAction SilentlyContinue
            Write-Host "    Portable WARInstaller.exe staged inside installer\"
        } else {
            Write-Host "    (Skipping WARInstaller.exe bundle: PyInstaller or PySide6 not available)"
        }
    }
}

# 6. Optionally compile WAR-Setup.exe via Inno Setup 6
if ($BuildInstaller) {
    $IsccExe = Find-Tool @(
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "iscc"
    )
    if (-not $IsccExe) {
        throw "Inno Setup 6 (ISCC.exe) not found. Install JRSoftware.InnoSetup or omit -BuildInstaller."
    }
    Write-Host "==> Building WAR-Setup.exe via Inno Setup..."
    & $IsccExe (Join-Path $RepoRoot "installer\WAR-Setup.iss")
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed." }
}

Write-Host "==> Build complete: $StagingDir"
if (-not (Test-Path $StoreExeOut)) {
    throw "Build verification failed: store.exe is missing from '$StagingDir'."
}
if (-not (Test-Path $UpdaterExeOut)) {
    throw "Build verification failed: WAR-Updater.exe is missing from '$StagingDir'."
}
if (-not (Test-Path $FpsBoosterExeOut)) {
    throw "Build verification failed: WAR-FPS-Booster.exe is missing from '$StagingDir'."
}
