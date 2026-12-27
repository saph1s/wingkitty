[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ConnectionString,

    [string]$ApiProjectPath = "src/WingKitty.Api/WingKitty.Api.csproj",
    [int]$Port = 8443
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$workDir = Join-Path ([System.IO.Path]::GetTempPath()) ("wingkitty-e2e-" + [Guid]::NewGuid().ToString("N"))
$blobsDir = Join-Path $workDir "blobs"
$certPfxPath = Join-Path $workDir "localhost.pfx"
$certCerPath = Join-Path $workDir "localhost.cer"
$certPassword = [Guid]::NewGuid().ToString("N") + "!Aa1"
$sourceName = "WingKittyE2E"
$packageId = "WingKitty.E2EDemo"
$feedSlug = "e2e-corp"
$baseUrl = "https://localhost:$Port"

$serverProcess = $null
$createdCert = $null

function Invoke-WinGet
{
    param([string[]]$Arguments)
    Write-Host ">>> winget $( $Arguments -join ' ' )" -ForegroundColor Cyan
    $output = & winget @Arguments 2>&1
    $exitCode = $LASTEXITCODE
    $output | ForEach-Object { Write-Host $_ }
    if ($exitCode -ne 0)
    {
        throw "winget failed with exit code $exitCode for arguments: $( $Arguments -join ' ' )"
    }
    return ($output -join "`n")
}

function New-DemoPortableExe
{
    param(
        [string]$Version,
        [string]$OutputDir
    )
    $projDir = Join-Path $workDir "demo-$Version"
    New-Item -ItemType Directory -Path $projDir -Force | Out-Null

    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <AssemblyName>wkdemo</AssemblyName>
    <Version>$Version</Version>
    <PublishSingleFile>true</PublishSingleFile>
    <SelfContained>false</SelfContained>
  </PropertyGroup>
</Project>
"@ | Set-Content -Path (Join-Path $projDir "wkdemo.csproj") -Encoding UTF8

    @"
System.Console.WriteLine("WingKitty E2E Demo $Version");
"@ | Set-Content -Path (Join-Path $projDir "Program.cs") -Encoding UTF8

    $publishOut = & dotnet publish (Join-Path $projDir "wkdemo.csproj") -c Release -r win-x64 --no-self-contained -o $OutputDir 2>&1
    if ($LASTEXITCODE -ne 0)
    {
        throw "Failed to build demo portable executable for version $Version`:`n$( $publishOut -join "`n" )"
    }

    return (Join-Path $OutputDir "wkdemo.exe")
}

function Invoke-ChunkedUpload
{
    param(
        [Microsoft.PowerShell.Commands.WebRequestSession]$Session,
        [string]$FeedId,
        [string]$FilePath
    )
    $fileInfo = Get-Item -Path $FilePath
    $initBody = @{
        feedId = $FeedId
        fileName = $fileInfo.Name
        contentType = "application/octet-stream"
        expectedSizeBytes = $fileInfo.Length
    } | ConvertTo-Json

    $init = Invoke-RestMethod -Uri "$baseUrl/api/v1/uploads/init" -Method Post -ContentType "application/json" -Body $initBody -WebSession $Session
    $bytes = [System.IO.File]::ReadAllBytes($FilePath)

    Invoke-RestMethod -Uri "$baseUrl/api/v1/uploads/$( $init.uploadId )/parts/1" -Method Put -ContentType "application/octet-stream" -Body $bytes -WebSession $Session | Out-Null

    $expectedSha = (Get-FileHash -Path $FilePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $completeBody = @{ expectedSha256 = $expectedSha } | ConvertTo-Json
    return Invoke-RestMethod -Uri "$baseUrl/api/v1/uploads/$( $init.uploadId )/complete" -Method Post -ContentType "application/json" -Body $completeBody -WebSession $Session
}

try
{
    New-Item -ItemType Directory -Path $blobsDir -Force | Out-Null

    Write-Host "1. Creating and trusting self-signed TLS certificate for localhost..." -ForegroundColor Yellow
    $createdCert = New-SelfSignedCertificate `
        -DnsName "localhost" `
        -CertStoreLocation "Cert:\LocalMachine\My" `
        -FriendlyName "WingKitty E2E Localhost" `
        -NotAfter (Get-Date).AddDays(1)

    $securePwd = ConvertTo-SecureString -String $certPassword -Force -AsPlainText
    Export-PfxCertificate -Cert $createdCert -FilePath $certPfxPath -Password $securePwd | Out-Null
    Export-Certificate -Cert $createdCert -FilePath $certCerPath | Out-Null
    Import-Certificate -FilePath $certCerPath -CertStoreLocation "Cert:\LocalMachine\Root" | Out-Null

    Write-Host "2. Building WingKitty.Api..." -ForegroundColor Yellow
    $apiPublishDir = Join-Path $workDir "api-bin"
    & dotnet publish (Join-Path $repoRoot $ApiProjectPath) -c Release -o $apiPublishDir
    if ($LASTEXITCODE -ne 0)
    {
        throw "dotnet publish WingKitty.Api failed."
    }

    Write-Host "3. Starting WingKitty server over HTTPS ($baseUrl)..." -ForegroundColor Yellow
    $stdoutLog = Join-Path $workDir "server.stdout.log"
    $stderrLog = Join-Path $workDir "server.stderr.log"

    $env:ASPNETCORE_ENVIRONMENT = "Production"
    $env:ASPNETCORE_URLS = $baseUrl
    $env:ASPNETCORE_Kestrel__Certificates__Default__Path = $certPfxPath
    $env:ASPNETCORE_Kestrel__Certificates__Default__Password = $certPassword
    $env:WingKitty__PublicBaseUrl = $baseUrl
    $env:WingKitty__Database__ConnectionString = $ConnectionString
    $env:WingKitty__Database__AutoMigrate = "true"
    $env:WingKitty__Storage__Provider = "Local"
    $env:WingKitty__Storage__DeliveryMode = "Proxied"
    $env:WingKitty__Storage__LocalPath = $blobsDir

    $serverProcess = Start-Process -FilePath "dotnet" `
        -ArgumentList @("`"$( Join-Path $apiPublishDir 'wingkitty-server.dll' )`"") `
        -WorkingDirectory $apiPublishDir `
        -RedirectStandardOutput $stdoutLog `
        -RedirectStandardError $stderrLog `
        -NoNewWindow `
        -PassThru

    $ready = $false
    for ($i = 0; $i -lt 45; $i++) {
        Start-Sleep -Seconds 1
        if ($serverProcess.HasExited)
        {
            $stdout = if (Test-Path $stdoutLog)
            {
                Get-Content -Path $stdoutLog -Raw
            }
            else
            {
                ""
            }
            $stderr = if (Test-Path $stderrLog)
            {
                Get-Content -Path $stderrLog -Raw
            }
            else
            {
                ""
            }
            throw "wingkitty-server exited prematurely ($( $serverProcess.ExitCode )).`nSTDOUT:`n$stdout`nSTDERR:`n$stderr"
        }
        try
        {
            $health = Invoke-RestMethod -Uri "$baseUrl/readyz" -Method Get -TimeoutSec 2
            if ($health -eq "Healthy")
            {
                $ready = $true
                break
            }
        }
        catch
        {
            # Still starting up
        }
    }

    if (-not $ready)
    {
        throw "Timed out waiting for WingKitty /readyz on $baseUrl."
    }

    Write-Host "4. Bootstrapping admin, feed, and UrlToken via Management API..." -ForegroundColor Yellow
    $session = [Microsoft.PowerShell.Commands.WebRequestSession]::new()
    $setupBody = @{
        username = "e2eadmin"
        password = "WingKitty-E2E-Pass!123"
        email = "admin@e2e.local"
        displayName = "E2E Admin"
    } | ConvertTo-Json
    Invoke-RestMethod -Uri "$baseUrl/api/v1/auth/setup" -Method Post -ContentType "application/json" -Body $setupBody -WebSession $session | Out-Null

    $feedBody = @{
        slug = $feedSlug
        displayName = "E2E Corporate Feed"
        description = "Windows E2E winget.exe test feed"
        feedType = "Hosted"
        authMode = "UrlToken"
        deliveryMode = "Proxied"
        allowAnonymousCatalog = $false
    } | ConvertTo-Json
    $feed = Invoke-RestMethod -Uri "$baseUrl/api/v1/feeds" -Method Post -ContentType "application/json" -Body $feedBody -WebSession $session

    $tokenBody = @{ name = "e2e-runner" } | ConvertTo-Json
    $issuedToken = Invoke-RestMethod -Uri "$baseUrl/api/v1/feeds/$feedSlug/tokens" -Method Post -ContentType "application/json" -Body $tokenBody -WebSession $session
    $rawToken = $issuedToken.rawToken

    $onboardingBody = @{ rawToken = $rawToken; explicitSource = $false } | ConvertTo-Json
    $onboarding = Invoke-RestMethod -Uri "$baseUrl/api/v1/feeds/$feedSlug/onboarding" -Method Post -ContentType "application/json" -Body $onboardingBody -WebSession $session
    $sourceUrl = $onboarding.sourceUrl
    Write-Host "   Source URL: $sourceUrl" -ForegroundColor Green

    Write-Host "5. Uploading and publishing $packageId v1.0.0..." -ForegroundColor Yellow
    $exeV1 = New-DemoPortableExe -Version "1.0.0" -OutputDir (Join-Path $workDir "out-1.0.0")
    $blobV1 = Invoke-ChunkedUpload -Session $session -FeedId $feed.id -FilePath $exeV1

    $pkgV1Body = @{
        packageIdentifier = $packageId
        packageVersion = "1.0.0"
        packageName = "WingKitty E2E Demo"
        publisher = "WingKitty"
        license = "FSL-1.1-ALv2"
        shortDescription = "Real winget.exe end-to-end verification package"
        packageLocale = "en-US"
        moniker = "wkdemo"
        tags = @("e2e", "demo")
        publishImmediately = $true
        installers = @(
            @{
                architecture = "x64"
                installerType = "portable"
                blobSha256 = $blobV1.sha256
                commands = @("wkdemo")
            }
        )
    } | ConvertTo-Json -Depth 6
    Invoke-RestMethod -Uri "$baseUrl/api/v1/feeds/$feedSlug/packages" -Method Post -ContentType "application/json" -Body $pkgV1Body -WebSession $session | Out-Null

    Write-Host "6. Running real winget.exe source add -> search -> show -> install..." -ForegroundColor Yellow
    try
    {
        & winget source remove --name $sourceName 2> $null | Out-Null
    }
    catch
    {
        # Ignore if source does not exist yet
    }
    Invoke-WinGet -Arguments @("source", "add", "--name", $sourceName, "--arg", $sourceUrl, "--type", "Microsoft.Rest", "--accept-source-agreements")

    $searchOut = Invoke-WinGet -Arguments @("search", "--source", $sourceName, $packageId)
    if ($searchOut -notmatch [Regex]::Escape($packageId))
    {
        throw "winget search output did not contain $packageId"
    }

    $showOut = Invoke-WinGet -Arguments @("show", "--id", $packageId, "--source", $sourceName, "--exact")
    if ($showOut -notmatch "1\.0\.0")
    {
        throw "winget show output did not contain version 1.0.0"
    }

    Invoke-WinGet -Arguments @("install", "--id", $packageId, "--source", $sourceName, "--exact", "--silent", "--accept-package-agreements", "--accept-source-agreements")

    Write-Host "7. Publishing v1.1.0 and running winget upgrade -> uninstall..." -ForegroundColor Yellow
    $exeV2 = New-DemoPortableExe -Version "1.1.0" -OutputDir (Join-Path $workDir "out-1.1.0")
    $blobV2 = Invoke-ChunkedUpload -Session $session -FeedId $feed.id -FilePath $exeV2

    $pkgV2Body = @{
        packageIdentifier = $packageId
        packageVersion = "1.1.0"
        packageName = "WingKitty E2E Demo"
        publisher = "WingKitty"
        license = "FSL-1.1-ALv2"
        shortDescription = "Real winget.exe end-to-end verification package"
        packageLocale = "en-US"
        moniker = "wkdemo"
        tags = @("e2e", "demo")
        publishImmediately = $true
        installers = @(
            @{
                architecture = "x64"
                installerType = "portable"
                blobSha256 = $blobV2.sha256
                commands = @("wkdemo")
            }
        )
    } | ConvertTo-Json -Depth 6
    Invoke-RestMethod -Uri "$baseUrl/api/v1/feeds/$feedSlug/packages" -Method Post -ContentType "application/json" -Body $pkgV2Body -WebSession $session | Out-Null

    Invoke-WinGet -Arguments @("source", "update", "--name", $sourceName)
    Invoke-WinGet -Arguments @("upgrade", "--id", $packageId, "--source", $sourceName, "--exact", "--silent", "--accept-package-agreements", "--accept-source-agreements")
    Invoke-WinGet -Arguments @("uninstall", "--id", $packageId, "--exact", "--silent")
    Invoke-WinGet -Arguments @("source", "remove", "--name", $sourceName)

    Write-Host "ALL WINDOWS WINGET E2E CHECKS PASSED!" -ForegroundColor Green
}
catch
{
    if (Test-Path (Join-Path $workDir "server.stdout.log"))
    {
        Write-Host "--- wingkitty-server STDOUT ---" -ForegroundColor DarkYellow
        Get-Content -Path (Join-Path $workDir "server.stdout.log") -Tail 80
    }
    if (Test-Path (Join-Path $workDir "server.stderr.log"))
    {
        Write-Host "--- wingkitty-server STDERR ---" -ForegroundColor DarkYellow
        Get-Content -Path (Join-Path $workDir "server.stderr.log") -Tail 80
    }
    throw
}
finally
{
    if ($null -ne $serverProcess -and -not $serverProcess.HasExited)
    {
        $serverProcess.Kill($true)
        $serverProcess.WaitForExit(5000) | Out-Null
    }

    if ($null -ne $createdCert)
    {
        Get-ChildItem "Cert:\LocalMachine\Root\$( $createdCert.Thumbprint )" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
        Get-ChildItem "Cert:\LocalMachine\My\$( $createdCert.Thumbprint )" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    }

    if (Test-Path $workDir)
    {
        Remove-Item -Path $workDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
