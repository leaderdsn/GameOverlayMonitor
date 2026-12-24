param([string] $ExpectedTag)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $project = 'GameOverlayMonitor.csproj'
    $version = dotnet msbuild $project -nologo -getProperty:Version
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the app version.' }
    if ($version -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$' -or
        [version]$version -gt [version]'255.255.65535' -or
        ([version]$version).Minor -gt 255 -or ([version]$version).Build -gt 65535) {
        throw "Version '$version' must be an MSI-compatible major.minor.patch."
    }
    if ($ExpectedTag -and $ExpectedTag -cne "v$version") {
        throw "Release tag '$ExpectedTag' does not match app version v$version."
    }

    dotnet tool restore
    if ($LASTEXITCODE -ne 0) { throw 'Could not restore WiX.' }
    $extensions = @('WixToolset.UI.wixext/5.0.2', 'WixToolset.Util.wixext/5.0.2')
    foreach ($extension in $extensions) {
        dotnet tool run wix extension add $extension
        if ($LASTEXITCODE -ne 0) { throw "Could not restore $extension." }
    }
    $extensionArgs = foreach ($extension in $extensions) { '-ext'; $extension }

    $dist = Join-Path $PSScriptRoot 'dist'
    New-Item -ItemType Directory -Force -Path $dist | Out-Null
    $icon = Join-Path $PSScriptRoot 'app.ico'
    $artwork = Join-Path $PSScriptRoot 'installer/overclock.bmp'
    foreach ($culture in 'ru-ru', 'en-us') {
        $language = $culture.Substring(0, 2)
        $publish = Join-Path $PSScriptRoot "publish/setup/$language"
        dotnet publish $project -c Release -o $publish "-p:OverlayLanguage=$culture" `
            "-p:IntermediateOutputPath=obj/setup/$language/"
        if ($LASTEXITCODE -ne 0) { throw "App publish failed ($culture)." }
        $app = Join-Path $publish 'GameOverlayMonitor.exe'
        $msi = Join-Path $dist "GameOverlayMonitor-$version-win-x64-$language.msi"
        dotnet tool run wix build 'installer/GameOverlayMonitor.wxs' 'installer/SetupUI.wxs' -arch x64 @extensionArgs `
            -culture $culture -loc "installer/$culture.wxl" -d "SetupCulture=$culture" `
            -d "AppVersion=$version" -d "AppExe=$app" -d "AppIcon=$icon" -d "SetupArtwork=$artwork" -o $msi
        if ($LASTEXITCODE -ne 0) { throw "MSI build failed ($culture)." }
        "Installer: $msi"
    }
}
finally {
    Pop-Location
}
