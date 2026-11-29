[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{40,64}$')][string] $CandidateSha,
    [Parameter(Mandatory)][ValidateSet('windows-x64','linux-x64')][string] $PlatformName
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'PowerShell 7 or newer is required.' }
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$directory = Join-Path $root "artifacts/p1-expanded/$PlatformName"
$null = [IO.Directory]::CreateDirectory($directory)
$clock = [Diagnostics.Stopwatch]::StartNew()
$failures = [Collections.Generic.List[string]]::new()
$pwsh = if ($IsWindows) { 'C:\Program Files\PowerShell\7\pwsh.exe' } else { (Get-Command pwsh -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source }
$assembly = 'tools/RustSharp.Conformance/bin/Release/net10.0/RustSharp.Conformance.dll'
$harness = 'tests/RustSharp.Tests/bin/Release/net10.0/RustSharp.Tests.dll'
$legacyDirectory = Join-Path $directory 'legacy'
$null = [IO.Directory]::CreateDirectory($legacyDirectory)
$rid = if ($PlatformName -ceq 'windows-x64') { 'win-x64' } else { 'linux-x64' }
$invocations = @(
    @{ name='coverage'; file='dotnet'; timeout=60; arguments=@($assembly,'--profile','p1-coverage-v1','--report',(Join-Path $directory 'p1-coverage-v1.json')) },
    @{ name='differential'; file='dotnet'; timeout=930; arguments=@($assembly,'--profile','p1-differential-v3','--oracle','rustc-1.98','--timeout','60','--deadline','900','--report',(Join-Path $directory 'p1-differential-v3.json')) },
    @{ name='platform'; file='dotnet'; timeout=930; arguments=@($assembly,'--profile','p1-platform-v2','--timeout','120','--deadline','900','--report',(Join-Path $directory 'p1-platform-v2.json')) },
    @{ name='harness'; file='dotnet'; timeout=960; arguments=@($harness,'--report',(Join-Path $directory 'regression-harness.json'),'--candidate-sha',$CandidateSha,'--deadline','900','--timeout','120') },
    @{ name='safe-core-regression-v1'; file='dotnet'; timeout=110; capture=$legacyDirectory; arguments=@($assembly,'--profile','safe-core-regression-v1','--oracle','rustc-1.98','--timeout','25','--deadline','100','--report',(Join-Path $legacyDirectory 'safe-core-regression-v1.json')) },
    @{ name='safe-core-regression-v2'; file='dotnet'; timeout=180; capture=$legacyDirectory; arguments=@($assembly,'--profile','safe-core-regression-v2','--oracle','rustc-1.98','--timeout','30','--deadline','170','--report',(Join-Path $legacyDirectory 'safe-core-regression-v2.json')) },
    @{ name='safe-core-regression-v3'; file='dotnet'; timeout=180; capture=$legacyDirectory; arguments=@($assembly,'--profile','safe-core-regression-v3','--oracle','rustc-1.98','--timeout','30','--deadline','170','--report',(Join-Path $legacyDirectory 'safe-core-regression-v3.json')) },
    @{ name='p1-differential-v2'; file='dotnet'; timeout=150; capture=$legacyDirectory; arguments=@($assembly,'--profile','p1-differential-v2','--oracle','rustc-1.98','--timeout','30','--deadline','140','--report',(Join-Path $legacyDirectory 'p1-differential-v2.json')) },
    @{ name='p1-platform-v1'; file=$pwsh; timeout=735; capture=$legacyDirectory; arguments=@('-NoLogo','-NoProfile','-File','eng/Invoke-P1PlatformEvidence.ps1','-PlatformName',$PlatformName,'-RuntimeIdentifier',$rid,'-OutputDirectory',(Join-Path $legacyDirectory 'platform-v1-work'),'-EvidencePath',(Join-Path $legacyDirectory 'p1-platform-v1.json'),'-PublishTimeoutSeconds','120','-TotalTimeoutMinutes','12') },
    @{ name='baseline-audit'; file=$pwsh; timeout=60; arguments=@('-NoLogo','-NoProfile','-File','eng/Test-P1RegressionAudit.ps1','-RepositoryRoot',$root,'-CandidateSha',$CandidateSha,'-ReportPath',(Join-Path $directory 'immutable-regression-audit.json'),'-LegacyEvidenceDirectory',$legacyDirectory) }
)
# Ten fixed invocations with an independent 4,200-second wall-clock bound.
# Each command owns process-tree cleanup and bounded captures in the helper.
$sdkVersion = (Get-Content -Raw -LiteralPath (Join-Path $root 'global.json') | ConvertFrom-Json).sdk.version
if ($sdkVersion -notmatch '^\d+\.\d+\.\d+$') { throw 'The repository must pin a stable SDK version.' }
$previousNativeAotSdk = $env:RUSTSHARP_NATIVE_AOT_SDK_VERSION
try {
    $env:RUSTSHARP_NATIVE_AOT_SDK_VERSION = $sdkVersion
    foreach ($invocation in $invocations) {
        if ($clock.Elapsed.TotalSeconds -ge 4200) { $failures.Add('Native report orchestration deadline expired.'); break }
        Write-Host "Running P1 evidence stage: $($invocation.name)."
        $captureDirectory = if ($invocation.ContainsKey('capture')) { $invocation.capture } else { $directory }
        try {
            & (Join-Path $PSScriptRoot 'Invoke-BoundedProcess.ps1') -FilePath $invocation.file -ArgumentList $invocation.arguments -WorkingDirectory $root -TimeoutSeconds ([Math]::Min($invocation.timeout, [Math]::Max(1, 4200 - [int]$clock.Elapsed.TotalSeconds))) -CapturePrefix (Join-Path $captureDirectory ($invocation.name + '-launch'))
        } catch {
            # v2 records two historical rejection expectations that became executable in v3.
            # The suite gate checks both raw reports and the exact transitioned cases.
            if ($invocation.name -ceq 'safe-core-regression-v2' -and
                $_.Exception.Message -match '^Process \d+ exited with code 1\.$' -and
                [IO.File]::Exists((Join-Path $captureDirectory 'safe-core-regression-v2.json'))) { continue }
            $failures.Add($invocation.name + ': ' + $_.Exception.Message)
            Write-Warning $failures[$failures.Count - 1]
        }
    }
}
finally { $env:RUSTSHARP_NATIVE_AOT_SDK_VERSION = $previousNativeAotSdk }
if ($failures.Count -gt 0) { Write-Warning ($failures -join '; '); exit 1 }
