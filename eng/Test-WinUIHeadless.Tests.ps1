# Exercise the real runner with fixture projects and a fake dotnet command.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('headless-suites-test-' + [guid]::NewGuid().ToString('N'))
$appProjects = @(
    'tests/TypeWhisper.Core.Tests/TypeWhisper.Core.Tests.csproj',
    'tests/TypeWhisper.PluginSDK.Portable.Tests/TypeWhisper.PluginSDK.Portable.Tests.csproj',
    'tests/TypeWhisper.Cli.Tests/TypeWhisper.Cli.Tests.csproj',
    'tests/TypeWhisper.Presentation.Tests/TypeWhisper.Presentation.Tests.csproj'
)
$windowsProjects = @(
    'tests/TypeWhisper.Platform.Tests/TypeWhisper.Platform.Tests.csproj',
    'tests/TypeWhisper.Dictation.AudioTests/TypeWhisper.Dictation.AudioTests.csproj'
)
$parallelPluginProjects = @(
    'plugins/Fixture.Alpha/Tests/Fixture.Alpha.Tests.csproj',
    'plugins/Fixture.Beta/Tests/Fixture.Beta.Tests.csproj'
)
# Named like a suite the runner keeps out of the parallel run.
$serialPluginProject = 'plugins/TypeWhisper.Plugin.Zoom/Tests/TypeWhisper.Plugin.Zoom.Portable.Tests.csproj'
$pluginProjects = $parallelPluginProjects + @($serialPluginProject)
$expectedAppProjects = @($appProjects)
if ($IsWindows) { $expectedAppProjects += $windowsProjects }
# App tests build once through a generated solution and then run one by one without building.
$appRun = @("restore $($expectedAppProjects -join ' ')", "build $($expectedAppProjects -join ' ')") + $expectedAppProjects
# Plugin tests build once, run together in one dotnet test call, and then the serial suites run alone.
$pluginBuild = @("restore $($pluginProjects -join ' ')", "build $($pluginProjects -join ' ')")
$pluginRun = $pluginBuild + @("test $($parallelPluginProjects -join ' ')", $serialPluginProject)
$checks = 0

function Get-FixtureSolutionProjects([string]$Solution) {
    $solutionDirectory = Split-Path -Parent $Solution
    @(([xml](Get-Content -LiteralPath $Solution -Raw)).Solution.Project | ForEach-Object {
        [IO.Path]::GetRelativePath($fixture, [IO.Path]::GetFullPath((Join-Path $solutionDirectory $_.Path))).Replace('\', '/')
    })
}

function dotnet {
    $command = $args[0]
    $target = $args[1]
    $leaf = Split-Path -Leaf $target
    if ($command -in @('restore', 'build')) {
        if ($leaf -notin @('AppTests.slnx', 'PluginTests.slnx') -or -not (Test-Path -LiteralPath $target -PathType Leaf)) {
            throw "Unexpected dotnet invocation: $args"
        }
        if ($command -eq 'build' -and ($args -notcontains '--no-restore' -or $args -notcontains 'Release' -or
            $args -notcontains '-p:ShouldUnsetParentConfigurationAndPlatform=false')) {
            throw "The shared build must reuse the restore and keep the configuration for referenced projects: $args"
        }
        $headlessFixtureState.calls.Add("$command $((Get-FixtureSolutionProjects $target) -join ' ')")
        $global:LASTEXITCODE = if ($headlessFixtureState.buildFailure -eq "$command $leaf") { 1 } else { 0 }
        return
    }
    if ($command -ne 'test' -or -not (Test-Path -LiteralPath $target -PathType Leaf)) {
        throw "Unexpected dotnet invocation: $args"
    }
    if ($args -notcontains '--no-build') { throw "Tests must reuse the shared build: $args" }
    if ($leaf -eq 'PluginTests.Parallel.slnx') {
        if ($args -contains '--logger' -or $args -contains '--collect') { throw "The parallel plugin run must not share one logger or instrument plugins: $args" }
        $targets = @($args | Where-Object { $_ -like '-p:CustomAfterMicrosoftCommonTargets=*' }) -replace '^-p:CustomAfterMicrosoftCommonTargets=', ''
        if ($targets.Count -ne 1 -or -not (Test-Path -LiteralPath $targets[0] -PathType Leaf) -or
            (Get-Content -LiteralPath $targets[0] -Raw) -notlike '*<VSTestLogger>trx%3BLogFileName=$(MSBuildProjectName).trx</VSTestLogger>*') {
            throw "Each plugin project in the parallel run must write its own TRX file: $args"
        }
        $resultsDirectory = $args[[array]::IndexOf($args, '--results-directory') + 1]
        $projects = Get-FixtureSolutionProjects $target
        foreach ($project in $projects) {
            if ($project -in $headlessFixtureState.missing) { continue }
            if ($project -in $headlessFixtureState.truncated) {
                # VSTest interrupted while writing the file.
                Set-Content -LiteralPath (Join-Path $resultsDirectory "$([IO.Path]::GetFileNameWithoutExtension($project)).trx") -Value '<TestRun><Times start="2026-01-01'
                continue
            }
            $failedCount = [int]($project -in $headlessFixtureState.failures)
            $outcome = if ($failedCount) { 'Failed' } else { 'Completed' }
            Set-Content -LiteralPath (Join-Path $resultsDirectory "$([IO.Path]::GetFileNameWithoutExtension($project)).trx") -Value @(
                '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
                '  <Times start="2026-01-01T00:00:00.0000000+00:00" finish="2026-01-01T00:00:02.5000000+00:00" />'
                "  <ResultSummary outcome=""$outcome""><Counters total=""2"" passed=""$(2 - $failedCount)"" failed=""$failedCount"" error=""0"" /></ResultSummary>"
                '</TestRun>'
            )
        }
        $headlessFixtureState.calls.Add("test $($projects -join ' ')")
        $failing = @($projects | Where-Object { $_ -in $headlessFixtureState.failures -or $_ -in $headlessFixtureState.missing -or $_ -in $headlessFixtureState.truncated })
        $global:LASTEXITCODE = if ($failing.Count -gt 0 -or $headlessFixtureState.runFailure) { 1 } else { 0 }
        return
    }
    $project = [IO.Path]::GetRelativePath($fixture, $target).Replace('\', '/')
    $expectedCoverage = $headlessFixtureState.coverage -and $project -in @($appProjects[0], $appProjects[3])
    if (($args -contains '--collect') -ne $expectedCoverage) { throw "Unexpected coverage instrumentation for $project" }
    $headlessFixtureState.calls.Add($project)
    $global:LASTEXITCODE = if ($project -in $headlessFixtureState.failures) { 1 } else { 0 }
}

function Expect-Run([string]$Suite, [string[]]$Expected, [string[]]$Failures = @(), [string]$BuildFailure = '',
    [bool]$Coverage = $false, [string[]]$Missing = @(), [bool]$RunFailure = $false, [string[]]$Truncated = @()) {
    $headlessFixtureState = @{
        calls = [Collections.Generic.List[string]]::new(); failures = $Failures; missing = $Missing; truncated = $Truncated
        buildFailure = $BuildFailure; coverage = $Coverage; runFailure = $RunFailure
    }
    $resultsDirectory = Join-Path $fixture ('results-' + [guid]::NewGuid().ToString('N'))
    # A passing TRX file left from an earlier run must not stand in for a project that did not run.
    New-Item -ItemType Directory -Path $resultsDirectory | Out-Null
    foreach ($project in $Missing) {
        Set-Content -LiteralPath (Join-Path $resultsDirectory "$([IO.Path]::GetFileNameWithoutExtension($project)).trx") -Value @(
            '<TestRun><Times start="2026-01-01T00:00:00Z" finish="2026-01-01T00:00:01Z" />'
            '<ResultSummary outcome="Completed"><Counters failed="0" /></ResultSummary></TestRun>'
        )
    }
    $arguments = @{ Configuration = 'Release'; ResultsDirectory = $resultsDirectory }
    if ($Suite) { $arguments.Suite = $Suite }
    if ($Coverage) { $arguments.CollectCoverage = $true }
    $failure = $null
    try { & (Join-Path $fixture 'eng/Test-WinUIHeadless.ps1') @arguments }
    catch { $failure = $_.Exception.Message }

    if (($headlessFixtureState.calls -join '|') -cne ($Expected -join '|')) {
        throw "Wrong dotnet calls for '$Suite': $($headlessFixtureState.calls -join ', ')"
    }
    $expectedFailures = @($Failures) + @($Missing) + @($Truncated)
    $expectsFailure = $expectedFailures.Count -gt 0 -or $BuildFailure -ne '' -or $RunFailure
    if (-not $expectsFailure -and $null -ne $failure) { throw $failure }
    if ($BuildFailure -like '* AppTests.slnx' -and $failure -notlike 'App test build failed*') {
        throw "The runner must report a failed app build without running app tests; got '$failure'."
    }
    if ($BuildFailure -like '* PluginTests.slnx' -and $failure -notlike '*Plugin test build failed*') {
        throw "The runner must report a failed plugin build without running plugin tests; got '$failure'."
    }
    if (-not $BuildFailure -and $expectedFailures.Count -gt 0 -and $failure -notlike 'Headless checks failed:*') {
        throw "The runner must report failed suites after running every project; got '$failure'."
    }
    $failedParallel = @($expectedFailures | Where-Object { $_ -in $parallelPluginProjects })
    if ($RunFailure -and $failedParallel.Count -eq 0 -and $failure -notlike '*Plugin test run failed*') {
        throw "The runner must report a failed parallel run that no failed plugin project explains; got '$failure'."
    }
    $summary = Get-Content -LiteralPath (Join-Path $resultsDirectory 'summary.json') -Raw | ConvertFrom-Json
    $expectedSuite = if ($Suite) { $Suite } else { 'All' }
    $expectedChecks = 0
    foreach ($call in $Expected) {
        if ($call -match '^(restore|build) ') { continue }
        $expectedChecks += if ($call -like 'test *') { @($call.Substring(5).Split(' ')).Count } else { 1 }
    }
    if ($summary.suite -ne $expectedSuite -or $summary.configuration -ne 'Release' -or
        $summary.passed -ne (-not $expectsFailure) -or $summary.checks.Count -ne $expectedChecks) {
        throw "Incorrect summary for '$Suite'."
    }
    foreach ($solution in @('AppTests.slnx', 'PluginTests.slnx')) {
        $property = if ($solution -eq 'AppTests.slnx') { 'appBuild' } else { 'pluginBuild' }
        $projects = if ($solution -eq 'AppTests.slnx') { $expectedAppProjects } else { $pluginProjects }
        $built = $Expected -contains "restore $($projects -join ' ')"
        $recorded = $summary.$property
        if ($built -ne ($null -ne $recorded)) { throw "The summary must record the $property only when it ran ('$Suite')." }
        if ($built -and ($recorded.exitCode -ne [int]($BuildFailure -like "* $solution") -or -not $recorded.solution.EndsWith($solution))) {
            throw "Incorrect $property summary for '$Suite'."
        }
    }
    $ranParallel = @($Expected | Where-Object { $_ -like 'test *' }).Count -gt 0
    if ($ranParallel -ne ($null -ne $summary.pluginTestRun)) { throw "The summary must record the parallel plugin run only when it ran ('$Suite')." }
    $failedChecks = @($summary.checks | Where-Object exitCode -ne 0)
    if ($failedChecks.Count -ne $expectedFailures.Count) { throw "The summary lost a failed project ('$Suite')." }
    foreach ($failedCheck in $failedChecks) {
        if (-not $failure.Contains($failedCheck.name)) { throw "The error omitted $($failedCheck.name)." }
    }
    $script:checks++
}

try {
    New-Item -ItemType Directory -Path (Join-Path $fixture 'eng') -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Test-WinUIHeadless.ps1') -Destination (Join-Path $fixture 'eng')
    foreach ($project in @($appProjects) + @($windowsProjects) + $pluginProjects + @('plugins/Fixture.Alpha/Fixture.Alpha.csproj')) {
        $path = Join-Path $fixture $project
        New-Item -ItemType Directory -Path (Split-Path -Parent $path) -Force | Out-Null
        Set-Content -LiteralPath $path -Value '<Project />'
    }
    Expect-Run '' ($appRun + $pluginRun)
    Expect-Run 'All' ($appRun + $pluginRun)
    Expect-Run 'App' $appRun
    Expect-Run 'App' $appRun @($appProjects[0])
    Expect-Run 'All' ($appRun + $pluginRun) -Coverage $true
    Expect-Run 'Plugins' $pluginRun
    Expect-Run 'All' ($appRun + $pluginRun) @($appProjects[0], $parallelPluginProjects[0], $serialPluginProject)
    Expect-Run 'Plugins' $pluginRun @($parallelPluginProjects[1])
    Expect-Run 'Plugins' $pluginRun -Missing @($parallelPluginProjects[0])
    Expect-Run 'Plugins' $pluginRun -RunFailure $true
    Expect-Run 'All' ($appRun + $pluginRun) @($appProjects[0]) -RunFailure $true
    Expect-Run 'Plugins' $pluginRun -Truncated @($parallelPluginProjects[1])
    Expect-Run 'Plugins' @($pluginBuild[0]) -BuildFailure 'restore PluginTests.slnx'
    Expect-Run 'App' @($appRun[0], $appRun[1]) -BuildFailure 'build AppTests.slnx'
    Expect-Run 'All' (@($appRun[0], $appRun[1]) + $pluginRun) -BuildFailure 'build AppTests.slnx'
    Expect-Run 'All' ($appRun + $pluginBuild) @($appProjects[0]) -BuildFailure 'build PluginTests.slnx'
    Write-Host "$checks headless suite selection and failure-reporting checks passed."
} finally {
    $global:LASTEXITCODE = 0
    $resolved = [IO.Path]::GetFullPath($fixture)
    $temporary = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not $resolved.StartsWith($temporary, [StringComparison]::OrdinalIgnoreCase) -or
        (Split-Path -Leaf $resolved) -notlike 'headless-suites-test-*') { throw 'Unexpected fixture path' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
