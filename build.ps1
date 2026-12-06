param(
    [ValidateSet('win-x64')]
    [string] $Runtime = 'win-x64',

    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',

    [bool] $BuildMsi = $true,

    [ValidatePattern('^[0-9a-fA-F]{40}$')]
    [string] $SigningCertificateThumbprint,

    [uri] $TimestampServer = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'
$signTool = $null
if ($SigningCertificateThumbprint) {
    $certificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$SigningCertificateThumbprint"
    if (-not $certificate.HasPrivateKey -or $certificate.NotBefore -gt (Get-Date) -or $certificate.NotAfter -le (Get-Date)) {
        throw 'The requested signing certificate needs a private key and must be within its validity period.'
    }
    if (-not $TimestampServer.IsAbsoluteUri -or $TimestampServer.Scheme -notin @('http', 'https')) {
        throw 'The signing timestamp server must be an absolute HTTP or HTTPS URL.'
    }
    $signTool = (Get-Command signtool.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    if (-not $signTool) {
        $sdkBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
        $signTool = Get-ChildItem -Path (Join-Path $sdkBin '*\x64\signtool.exe') -File -ErrorAction SilentlyContinue |
            Sort-Object { [version] $_.Directory.Parent.Name } -Descending |
            Select-Object -First 1 -ExpandProperty FullName
    }
    if (-not $signTool) { throw 'SignTool.exe is required to sign a release. Use the Windows SDK signing tools.' }
}

function Assert-ReleaseSignature([string] $Path) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or
        $signature.SignerCertificate.Thumbprint -ne $SigningCertificateThumbprint -or
        $null -eq $signature.TimeStamperCertificate) {
        throw "Signature verification failed for '$Path'. Expected a trusted signature from the selected certificate and a timestamp. Windows reported $($signature.Status)."
    }
}

function Sign-ReleaseFile([string] $Path) {
    & $signTool sign /sha1 $SigningCertificateThumbprint /fd SHA256 /tr $TimestampServer.AbsoluteUri /td SHA256 $Path
    if ($LASTEXITCODE -ne 0) { throw "Signing or timestamping failed for '$Path' with exit code $LASTEXITCODE." }
    Assert-ReleaseSignature $Path
}

$projectRoot = $PSScriptRoot
$artifactRoot = Join-Path $projectRoot "artifacts\$Runtime"
$stageRoot = Join-Path $artifactRoot '.stage'
$appOutput = Join-Path $stageRoot 'app'
$installerOutput = Join-Path $stageRoot 'installer'
$bootstrapperOutput = Join-Path $stageRoot 'bootstrapper'
$buildProperties = [xml](Get-Content -LiteralPath (Join-Path $projectRoot 'Directory.Build.props') -Raw)
$versionNode = $buildProperties.SelectSingleNode('/Project/PropertyGroup/VersionPrefix')
$releaseVersion = if ($null -eq $versionNode) { '' } else { $versionNode.InnerText.Trim() }
$productDisplayName = $buildProperties.SelectSingleNode('/Project/PropertyGroup/ProductDisplayName').InnerText.Trim()
$productPublisher = $buildProperties.SelectSingleNode('/Project/PropertyGroup/ProductPublisher').InnerText.Trim()
$productDescription = $buildProperties.SelectSingleNode('/Project/PropertyGroup/ProductDescription').InnerText.Trim()
$executableBaseName = $buildProperties.SelectSingleNode('/Project/PropertyGroup/ExecutableBaseName').InnerText.Trim()
$dotNetDesktopRuntimeVersion = $buildProperties.SelectSingleNode('/Project/PropertyGroup/DotNetDesktopRuntimeVersion').InnerText.Trim()
$dotNetDesktopRuntimeMinimumVersion = $buildProperties.SelectSingleNode('/Project/PropertyGroup/DotNetDesktopRuntimeMinimumVersion').InnerText.Trim()
$dotNetDesktopRuntimeUrl = $buildProperties.SelectSingleNode('/Project/PropertyGroup/DotNetDesktopRuntimeUrl').InnerText.Trim()
$dotNetDesktopRuntimeSha512 = $buildProperties.SelectSingleNode('/Project/PropertyGroup/DotNetDesktopRuntimeSha512').InnerText.Trim()
$dotNetDesktopRuntimeSize = $buildProperties.SelectSingleNode('/Project/PropertyGroup/DotNetDesktopRuntimeSize').InnerText.Trim()
$msbuildProductDescription = $productDescription.Replace('%', '%25').Replace(';', '%3B').Replace(',', '%2C')
$packageOutput = Join-Path $artifactRoot $executableBaseName
if ([string]::IsNullOrWhiteSpace($releaseVersion)) {
    throw 'VersionPrefix is missing from Directory.Build.props.'
}
if ([string]::IsNullOrWhiteSpace($productDisplayName) -or
    [string]::IsNullOrWhiteSpace($productPublisher) -or
    [string]::IsNullOrWhiteSpace($productDescription)) {
    throw 'Product metadata is incomplete in Directory.Build.props.'
}
if ([string]::IsNullOrWhiteSpace($dotNetDesktopRuntimeVersion) -or
    [string]::IsNullOrWhiteSpace($dotNetDesktopRuntimeMinimumVersion) -or
    [string]::IsNullOrWhiteSpace($dotNetDesktopRuntimeUrl) -or
    [string]::IsNullOrWhiteSpace($dotNetDesktopRuntimeSha512) -or
    [string]::IsNullOrWhiteSpace($dotNetDesktopRuntimeSize)) {
    throw '.NET Desktop Runtime metadata is incomplete in Directory.Build.props.'
}
[Uri] $runtimeUri = $null
[long] $runtimeSize = 0
if (-not [Uri]::TryCreate($dotNetDesktopRuntimeUrl, [UriKind]::Absolute, [ref] $runtimeUri) -or
    $runtimeUri.Scheme -ne [Uri]::UriSchemeHttps -or
    $dotNetDesktopRuntimeSha512 -notmatch '^[0-9a-fA-F]{128}$' -or
    -not [long]::TryParse($dotNetDesktopRuntimeSize, [ref] $runtimeSize) -or
    $runtimeSize -le 0) {
    throw '.NET Desktop Runtime metadata is invalid.'
}
if ($executableBaseName -notmatch '^[a-z0-9-]+$') {
    throw "ExecutableBaseName '$executableBaseName' must contain only lowercase letters, digits, or hyphens."
}
if ($releaseVersion -notmatch '^(\d{1,3})\.(\d{1,3})\.(\d{1,5})$' -or
    [int]$Matches[1] -gt 255 -or [int]$Matches[2] -gt 255 -or [int]$Matches[3] -gt 65535) {
    throw "VersionPrefix '$releaseVersion' is not compatible with Windows Installer. Use major.minor.build (255.255.65535 maximum)."
}
$archiveOutput = Join-Path $artifactRoot "$executableBaseName-$Runtime-$releaseVersion.zip"
$archiveChecksumOutput = "$archiveOutput.sha256"
$msiOutput = Join-Path $artifactRoot "$executableBaseName-$Runtime-$releaseVersion.msi"
$msiChecksumOutput = "$msiOutput.sha256"
$setupOutput = Join-Path $artifactRoot "$executableBaseName-$Runtime-$releaseVersion-setup.exe"
$setupChecksumOutput = "$setupOutput.sha256"
$msiUpgradeCode = '8D0BD004-119E-4589-B816-7D5A27D94561'
$bundleUpgradeCode = '5B94F457-820F-4B41-B609-071179764B08'
$resolvedArtifacts = [IO.Path]::GetFullPath($artifactRoot)
$resolvedArtifactParent = [IO.Path]::GetFullPath((Join-Path $projectRoot 'artifacts'))
if (-not $resolvedArtifacts.StartsWith($resolvedArtifactParent + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to clean an artifact path outside $resolvedArtifactParent."
}
if (Test-Path -LiteralPath $resolvedArtifacts) {
    # Keep the runtime directory itself so a File Explorer window or terminal whose
    # current location is this folder does not prevent otherwise safe cleanup.
    Get-ChildItem -LiteralPath $resolvedArtifacts -Force |
        Remove-Item -Recurse -Force
}

foreach ($generatedPath in @(
    $stageRoot,
    $packageOutput,
    $archiveOutput,
    $archiveChecksumOutput,
    $msiOutput,
    $msiChecksumOutput,
    $setupOutput,
    $setupChecksumOutput
)) {
    $resolvedParent = [IO.Path]::GetFullPath((Split-Path -Parent $generatedPath))
    $resolvedArtifacts = [IO.Path]::GetFullPath($artifactRoot)
    if (-not $resolvedParent.StartsWith($resolvedArtifacts, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean a build path outside $artifactRoot."
    }
    if (Test-Path -LiteralPath $generatedPath) {
        Remove-Item -LiteralPath $generatedPath -Recurse -Force
    }
}

dotnet restore (Join-Path $projectRoot 'resodrive.slnx') --locked-mode
if ($LASTEXITCODE -ne 0) { throw "Restore failed with exit code $LASTEXITCODE." }
dotnet restore (Join-Path $projectRoot 'installer\ResoDrive.Installer.wixproj') --locked-mode
if ($LASTEXITCODE -ne 0) { throw "Installer restore failed with exit code $LASTEXITCODE." }
dotnet restore (Join-Path $projectRoot 'installer\ResoDrive.Bootstrapper.wixproj') --locked-mode
if ($LASTEXITCODE -ne 0) { throw "Setup bundle restore failed with exit code $LASTEXITCODE." }
dotnet test (Join-Path $projectRoot 'resodrive.slnx') --configuration $Configuration --no-restore
if ($LASTEXITCODE -ne 0) { throw "Tests failed with exit code $LASTEXITCODE." }
dotnet publish (Join-Path $projectRoot 'src\ResoDrive.App\ResoDrive.App.csproj') `
    --configuration $Configuration --runtime $Runtime --self-contained false --no-restore `
    --output $appOutput
if ($LASTEXITCODE -ne 0) { throw "App publish failed with exit code $LASTEXITCODE." }

New-Item -ItemType Directory -Path $packageOutput -Force | Out-Null
Get-ChildItem -LiteralPath $appOutput -File |
    Where-Object { $_.Extension -ne '.pdb' -and $_.Name -ne 'packages.lock.json' } |
    Copy-Item -Destination $packageOutput -Force
$publishedApp = Join-Path $packageOutput "$executableBaseName.exe"
if ($signTool) { Sign-ReleaseFile $publishedApp }
Copy-Item -LiteralPath (Join-Path $projectRoot 'profiles.sample.json') -Destination $packageOutput -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'README.md') -Destination $packageOutput -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'CHANGELOG.md') -Destination $packageOutput -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'LICENSE') -Destination $packageOutput -Force

Get-ChildItem -LiteralPath $packageOutput -File |
    Where-Object Name -ne 'SHA256SUMS.txt' |
    Sort-Object Name |
    ForEach-Object { "{0}  {1}" -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name } |
    Set-Content -LiteralPath (Join-Path $packageOutput 'SHA256SUMS.txt') -Encoding ascii

if ($BuildMsi) {
    $nativeOutput = Join-Path $stageRoot 'installer-actions'
    $policyScript = Join-Path $projectRoot 'installer\CetPolicy.ps1'
    if ($signTool) {
        $stagedPolicyScript = Join-Path $stageRoot 'CetPolicy.ps1'
        Copy-Item -LiteralPath $policyScript -Destination $stagedPolicyScript
        Sign-ReleaseFile $stagedPolicyScript
        $policyScript = $stagedPolicyScript
    }
    & (Join-Path $projectRoot 'native\ResoDrive.InstallerActions\build.ps1') `
        -ApplicationPath $publishedApp `
        -OutputDirectory $nativeOutput `
        -PolicyScriptPath $policyScript
    $installationActions = Join-Path $nativeOutput 'ResoDrive.InstallerActions.dll'
    if (-not (Test-Path -LiteralPath $installationActions -PathType Leaf)) {
        throw 'The native installer actions DLL was not produced.'
    }
    if ($signTool) { Sign-ReleaseFile $installationActions }
    dotnet build (Join-Path $projectRoot 'installer\ResoDrive.Installer.wixproj') `
        --configuration $Configuration `
        --no-restore `
        --output $installerOutput `
        -p:PackageSource=$packageOutput `
        -p:InstallationActionsSource=$installationActions `
        -p:ResoDriveVersion=$releaseVersion `
        -p:ResoDriveRuntime=$Runtime `
        -p:ResoDriveUpgradeCode=$msiUpgradeCode `
        "-p:ResoDriveProductName=$productDisplayName" `
        "-p:ResoDrivePublisher=$productPublisher" `
        "-p:ResoDriveDescription=$msbuildProductDescription" `
        "-p:ResoDriveExecutableBaseName=$executableBaseName" `
        "-p:ResoDriveExecutableName=$executableBaseName.exe"
    if ($LASTEXITCODE -ne 0) { throw "MSI build failed with exit code $LASTEXITCODE." }

    $builtMsi = Join-Path $installerOutput "$executableBaseName-$Runtime-$releaseVersion.msi"
    if (-not (Test-Path -LiteralPath $builtMsi -PathType Leaf)) {
        throw "The MSI build did not produce '$builtMsi'."
    }
    $windowsInstaller = New-Object -ComObject WindowsInstaller.Installer
    $database = $windowsInstaller.GetType().InvokeMember(
        'OpenDatabase',
        'InvokeMethod',
        $null,
        $windowsInstaller,
        @([string] $builtMsi, [int] 0))
    $view = $database.GetType().InvokeMember(
        'OpenView',
        'InvokeMethod',
        $null,
        $database,
        @('SELECT `FileName` FROM `File`'))
    $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null) | Out-Null
    $packagedFiles = @()
    while ($record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)) {
        $msiFileName = $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, 1)
        $packagedFiles += ($msiFileName -split '\|')[-1]
        [Runtime.InteropServices.Marshal]::FinalReleaseComObject($record) | Out-Null
    }
    $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null) | Out-Null
    [Runtime.InteropServices.Marshal]::FinalReleaseComObject($view) | Out-Null
    [Runtime.InteropServices.Marshal]::FinalReleaseComObject($database) | Out-Null
    [Runtime.InteropServices.Marshal]::FinalReleaseComObject($windowsInstaller) | Out-Null
    [GC]::Collect()
    [GC]::WaitForPendingFinalizers()
    foreach ($requiredFile in @("$executableBaseName.exe", 'profiles.sample.json')) {
        if ($requiredFile -notin $packagedFiles) {
            throw "MSI validation could not find '$requiredFile' in the File table."
        }
    }
    if ('rclone.exe' -in $packagedFiles) {
        throw "MSI validation found rclone.exe, which must remain an app-managed per-user component."
    }

    if ($signTool) { Sign-ReleaseFile $builtMsi }
    Copy-Item -LiteralPath $builtMsi -Destination $msiOutput -Force
    $msiHash = (Get-FileHash -LiteralPath $msiOutput -Algorithm SHA256).Hash.ToLowerInvariant()
    "$msiHash  $(Split-Path -Leaf $msiOutput)" |
        Set-Content -LiteralPath $msiChecksumOutput -Encoding ascii

    $bootstrapperProject = Join-Path $projectRoot 'installer\ResoDrive.Bootstrapper.wixproj'
    dotnet build $bootstrapperProject `
        --configuration $Configuration `
        --no-restore `
        --output $bootstrapperOutput `
        -p:MsiSource=$msiOutput `
        -p:ResoDriveVersion=$releaseVersion `
        -p:ResoDriveRuntime=$Runtime `
        -p:ResoDriveBundleUpgradeCode=$bundleUpgradeCode `
        "-p:ResoDriveProductName=$productDisplayName" `
        "-p:ResoDrivePublisher=$productPublisher" `
        "-p:ResoDriveExecutableBaseName=$executableBaseName" `
        -p:DotNetDesktopRuntimeVersion=$dotNetDesktopRuntimeVersion `
        -p:DotNetDesktopRuntimeMinimumVersion=$dotNetDesktopRuntimeMinimumVersion `
        -p:DotNetDesktopRuntimeUrl=$dotNetDesktopRuntimeUrl `
        -p:DotNetDesktopRuntimeSha512=$dotNetDesktopRuntimeSha512 `
        -p:DotNetDesktopRuntimeSize=$dotNetDesktopRuntimeSize
    if ($LASTEXITCODE -ne 0) { throw "Setup bundle build failed with exit code $LASTEXITCODE." }

    $builtSetup = Join-Path $bootstrapperOutput "$executableBaseName-$Runtime-$releaseVersion-setup.exe"
    if (-not (Test-Path -LiteralPath $builtSetup -PathType Leaf)) {
        throw "The setup bundle build did not produce '$builtSetup'."
    }
    if ($signTool) {
        $wixBin = dotnet msbuild $bootstrapperProject -nologo -getProperty:WixBinDir
        if ($LASTEXITCODE -ne 0 -or -not $wixBin) { throw 'Could not locate the restored WiX toolset.' }
        $wix = Join-Path $wixBin 'wix.dll'
        $engine = Join-Path $bootstrapperOutput 'BurnEngine.exe'
        $signedSetup = Join-Path $bootstrapperOutput 'SignedSetup.exe'
        dotnet $wix burn detach $builtSetup -engine $engine
        if ($LASTEXITCODE -ne 0) { throw 'Could not extract the Burn engine for signing.' }
        Sign-ReleaseFile $engine
        dotnet $wix burn reattach $builtSetup -engine $engine -o $signedSetup
        if ($LASTEXITCODE -ne 0) { throw 'Could not reattach the signed Burn engine.' }
        Sign-ReleaseFile $signedSetup
        $builtSetup = $signedSetup
    }
    Copy-Item -LiteralPath $builtSetup -Destination $setupOutput -Force
    $setupHash = (Get-FileHash -LiteralPath $setupOutput -Algorithm SHA256).Hash.ToLowerInvariant()
    "$setupHash  $(Split-Path -Leaf $setupOutput)" |
        Set-Content -LiteralPath $setupChecksumOutput -Encoding ascii
}

Remove-Item -LiteralPath $stageRoot -Recurse -Force
Compress-Archive -Path (Join-Path $packageOutput '*') -DestinationPath $archiveOutput -CompressionLevel Optimal
$archiveHash = (Get-FileHash -LiteralPath $archiveOutput -Algorithm SHA256).Hash.ToLowerInvariant()
"$archiveHash  $(Split-Path -Leaf $archiveOutput)" |
    Set-Content -LiteralPath $archiveChecksumOutput -Encoding ascii
Write-Host "Published $productDisplayName to $packageOutput"
Write-Host "Release archive: $archiveOutput"
if ($BuildMsi) {
    Write-Host "Windows installer: $msiOutput"
    Write-Host "Windows setup: $setupOutput"
}
