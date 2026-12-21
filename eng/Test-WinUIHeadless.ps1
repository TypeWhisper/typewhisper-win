param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$ResultsDirectory,
    [ValidateSet('All', 'App', 'Plugins')]
    [string]$Suite = 'All',
    [switch]$CollectCoverage
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repository = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($ResultsDirectory)) {
    $ResultsDirectory = Join-Path $repository 'artifacts/test-results/winui-headless'
}
$ResultsDirectory = [IO.Path]::GetFullPath($ResultsDirectory)
New-Item -ItemType Directory -Force -Path $ResultsDirectory | Out-Null
$appChecks = @()
if ($Suite -in @('All', 'App')) {
    $appChecks += @(
        @{ Name = 'Core'; Project = 'tests/TypeWhisper.Core.Tests/TypeWhisper.Core.Tests.csproj' },
        @{ Name = 'PluginHost'; Project = 'tests/TypeWhisper.PluginSDK.Portable.Tests/TypeWhisper.PluginSDK.Portable.Tests.csproj' },
        @{ Name = 'CLI'; Project = 'tests/TypeWhisper.Cli.Tests/TypeWhisper.Cli.Tests.csproj' },
        @{ Name = 'Presentation'; Project = 'tests/TypeWhisper.Presentation.Tests/TypeWhisper.Presentation.Tests.csproj' }
    )
    if ($IsWindows) {
        # Both compile WinUI/Win32 sources; the audio suite replays PCM and opens no microphone.
        $appChecks += @(
            @{ Name = 'Platform'; Project = 'tests/TypeWhisper.Platform.Tests/TypeWhisper.Platform.Tests.csproj' },
            @{ Name = 'Audio'; Project = 'tests/TypeWhisper.Dictation.AudioTests/TypeWhisper.Dictation.AudioTests.csproj' }
        )
    }
}
$pluginChecks = @()
if ($Suite -in @('All', 'Plugins')) {
    # Each portable plugin owns its tests; discovery needs no host-side provider list.
    $pluginChecks += @(Get-ChildItem -Path (Join-Path $repository 'plugins/*/Tests/*.csproj') | Sort-Object FullName | ForEach-Object {
        @{ Name = $_.BaseName; Project = [IO.Path]::GetRelativePath($repository, $_.FullName) }
    })
}
# These suites wait on child processes or sockets with short deadlines that a fully loaded machine misses,
# so they run one at a time after the parallel plugin run instead of competing with it.
$serialPluginTests = @(
    'TypeWhisper.Plugin.AuthenticatedCli.Portable.Tests',
    'TypeWhisper.Plugin.FishAudio.Portable.Tests',
    'TypeWhisper.Plugin.MicrosoftAi.Portable.Tests',
    'TypeWhisper.Plugin.Speechify.Portable.Tests',
    'TypeWhisper.Plugin.Zoom.Portable.Tests'
)
$results = [System.Collections.Generic.List[object]]::new()

function Write-TestSolution([string]$Name, [object[]]$Checks) {
    $solution = Join-Path $ResultsDirectory $Name
    $entries = foreach ($check in $Checks) {
        $relative = [IO.Path]::GetRelativePath($ResultsDirectory, (Join-Path $repository $check.Project)).Replace('\', '/')
        "  <Project Path=""$relative"" />"
    }
    Set-Content -LiteralPath $solution -Value (@('<Solution>') + @($entries) + @('</Solution>'))
    $solution
}

function Build-TestSolution([string]$Solution) {
    # Restore and build every test project through one generated solution, so shared projects compile once
    # instead of once per test project. The tests then reuse that output with --no-build.
    $started = [DateTimeOffset]::UtcNow
    & dotnet restore $Solution | Out-Host
    $exitCode = $LASTEXITCODE
    if ($exitCode -eq 0) {
        # Projects referenced from outside a solution otherwise drop the solution's configuration and
        # build as Debug, which loses the Release portable-host output the package tests load.
        & dotnet build $Solution -c $Configuration --no-restore --verbosity minimal '-p:ShouldUnsetParentConfigurationAndPlatform=false' | Out-Host
        $exitCode = $LASTEXITCODE
    }
    [pscustomobject]@{ solution = $Solution; exitCode = $exitCode; durationSeconds = ([DateTimeOffset]::UtcNow - $started).TotalSeconds }
}

function Test-Project([hashtable]$Check, [string[]]$Options = @()) {
    $started = [DateTimeOffset]::UtcNow
    & dotnet test (Join-Path $repository $Check.Project) -c $Configuration --no-build @Options --verbosity minimal --logger "trx;LogFileName=$($Check.Name).trx" --results-directory $ResultsDirectory
    $results.Add([pscustomobject]@{ name = $Check.Name; exitCode = $LASTEXITCODE; durationSeconds = ([DateTimeOffset]::UtcNow - $started).TotalSeconds })
}

function Test-Solution([string]$Solution, [object[]]$Checks) {
    # One dotnet test call runs the projects concurrently. A --logger option would give every project the
    # same TRX file name, so a generated targets file names each project's TRX after the project instead.
    $loggerTargets = Join-Path $ResultsDirectory 'PerProjectTrx.targets'
    Set-Content -LiteralPath $loggerTargets -Value @(
        '<Project>'
        '  <PropertyGroup Condition="''$(IsTestProject)'' == ''true''">'
        '    <VSTestLogger>trx%3BLogFileName=$(MSBuildProjectName).trx</VSTestLogger>'
        '  </PropertyGroup>'
        '</Project>'
    )
    # A project that does not run must not count as passed through a TRX file from an earlier run.
    foreach ($check in $Checks) { Remove-Item -LiteralPath (Join-Path $ResultsDirectory "$($check.Name).trx") -ErrorAction SilentlyContinue }
    $started = [DateTimeOffset]::UtcNow
    & dotnet test $Solution -c $Configuration --no-build --verbosity minimal --results-directory $ResultsDirectory "-p:CustomAfterMicrosoftCommonTargets=$loggerTargets" | Out-Host
    $run = [pscustomobject]@{ solution = $Solution; exitCode = $LASTEXITCODE; durationSeconds = ([DateTimeOffset]::UtcNow - $started).TotalSeconds }
    foreach ($check in $Checks) {
        $trx = Join-Path $ResultsDirectory "$($check.Name).trx"
        $exitCode = 1
        $duration = $null
        if (Test-Path -LiteralPath $trx -PathType Leaf) {
            try {
                $testRun = ([xml](Get-Content -LiteralPath $trx -Raw)).TestRun
                $counters = $testRun.ResultSummary.Counters
                $problems = 0
                foreach ($counter in @('failed', 'error', 'timeout', 'aborted')) { $problems += [int]$counters.GetAttribute($counter) }
                if ($problems -eq 0 -and $testRun.ResultSummary.outcome -notin @('Failed', 'Error', 'Aborted', 'Timeout')) { $exitCode = 0 }
                $times = $testRun.Times
                $duration = ([DateTimeOffset]::Parse($times.finish) - [DateTimeOffset]::Parse($times.start)).TotalSeconds
            }
            catch {
                # An interrupted VSTest can leave a truncated TRX. Count it as failed and keep going so the
                # serial suites and summary.json still run.
                Write-Warning "Could not read $trx`: $($_.Exception.Message)"
                $exitCode = 1
                $duration = $null
            }
        }
        $results.Add([pscustomobject]@{ name = $check.Name; exitCode = $exitCode; durationSeconds = $duration })
    }
    $run
}

$appBuild = $null
if ($appChecks.Count -gt 0) {
    $appBuild = Build-TestSolution (Write-TestSolution 'AppTests.slnx' $appChecks)
    if ($appBuild.exitCode -eq 0) {
        foreach ($check in $appChecks) {
            # Instrumenting dynamically loaded plugins changes their AssemblyLoadContext lifetime and
            # invalidates the host's unload tests. Collect coverage for the pure Core/Presentation suites.
            $options = if ($CollectCoverage -and $check.Name -in @('Core', 'Presentation')) { @('--collect', 'XPlat Code Coverage') } else { @() }
            Test-Project $check $options
        }
    }
}
$build = $null
$pluginRun = $null
if ($pluginChecks.Count -gt 0) {
    $build = Build-TestSolution (Write-TestSolution 'PluginTests.slnx' $pluginChecks)
    if ($build.exitCode -eq 0) {
        $parallelChecks = @($pluginChecks | Where-Object { $_.Name -notin $serialPluginTests })
        if ($parallelChecks.Count -gt 0) {
            $pluginRun = Test-Solution (Write-TestSolution 'PluginTests.Parallel.slnx' $parallelChecks) $parallelChecks
        }
        foreach ($check in @($pluginChecks | Where-Object { $_.Name -in $serialPluginTests })) { Test-Project $check }
    }
}
$failed = @($results | Where-Object { $_.exitCode -ne 0 })
$appBuildFailed = $null -ne $appBuild -and $appBuild.exitCode -ne 0
$buildFailed = $null -ne $build -and $build.exitCode -ne 0
$pluginRunFailed = $null -ne $pluginRun -and $pluginRun.exitCode -ne 0
[pscustomobject]@{
    passed = -not $appBuildFailed -and -not $buildFailed -and -not $pluginRunFailed -and $failed.Count -eq 0
    configuration = $Configuration
    suite = $Suite
    checks = $results.ToArray()
    appBuild = $appBuild
    pluginBuild = $build
    pluginTestRun = $pluginRun
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $ResultsDirectory 'summary.json')
$problems = @()
if ($appBuildFailed) { $problems += "App test build failed (exit code $($appBuild.exitCode))" }
if ($buildFailed) { $problems += "Plugin test build failed (exit code $($build.exitCode))" }
if ($failed.Count -gt 0) { $problems += "Headless checks failed: $($failed.name -join ', ')" }
# A failed plugin check already explains a non-zero parallel run; report the run only when none does.
# Strict mode rejects .Name on an empty array, which an App-only run has.
$pluginNames = @($pluginChecks | ForEach-Object { $_.Name })
$failedParallelPlugins = @($failed | Where-Object { $_.name -in $pluginNames -and $_.name -notin $serialPluginTests })
if ($pluginRunFailed -and $failedParallelPlugins.Count -eq 0) { $problems += "Plugin test run failed (exit code $($pluginRun.exitCode))" }
if ($problems.Count -gt 0) { throw "$($problems -join '. '). See $ResultsDirectory" }
Write-Host "Headless checks passed. Results: $ResultsDirectory"
