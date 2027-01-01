#!/usr/bin/env pwsh
# Copyright (c) marcschier. Licensed under the MIT License.
[CmdletBinding()]
param(
    [Alias('Projects')]
    [string[]]$Project,

    [Alias('Frameworks')]
    [string[]]$Framework,

    [Alias('Config')]
    [ValidateNotNullOrEmpty()]
    [string]$Configuration = 'Release',

    [ValidateRange(1, [int]::MaxValue)]
    [int]$MinimumExpectedTests = 1,

    [switch]$UseWindowsAppHost,

    [Alias('TestArgs')]
    [string[]]$TestArguments = @(),

    # Per test-host invocation. The slowest qualified invocation (Vulkan
    # conformance in the render gate) takes about 45 minutes; a host that is
    # still running after twice that is treated as hung, dumped, and killed.
    [ValidateRange(1, 1440)]
    [int]$HangTimeoutMinutes = 90
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if ($UseWindowsAppHost -and -not $IsWindows)
{
    throw 'The Windows native-loader test fixture requires a Windows application host.'
}
. (Join-Path $PSScriptRoot 'vulkan-test-runtime-registry.ps1')

# Resolve the repository-pinned host explicitly rather than trusting PATH.
#
# global.json pins the SDK and lists '.dotnet' ahead of '$host$' in its
# paths, so the whole point of the local install is a reproducible
# toolchain. But 'paths' governs SDK resolution only -- it does not change
# which dotnet host actually runs the tests. Invoking a bare 'dotnet' here
# resolved to the machine-wide host, which advertises runtimes the pinned
# install does not have, and that produced per-framework test counts for
# target frameworks the repository cannot actually execute. A test count
# that was never measured is the worst possible output from a test runner.
function Get-RepositoryDotnet
{
    param([Parameter(Mandatory = $true)][string]$RepositoryRoot)

    $localName = if ($IsWindows -or $env:OS -eq 'Windows_NT') { 'dotnet.exe' } else { 'dotnet' }
    $localPath = Join-Path (Join-Path $RepositoryRoot '.dotnet') $localName
    if (Test-Path -LiteralPath $localPath)
    {
        return $localPath
    }

    $command = Get-Command 'dotnet' -CommandType Application -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($null -eq $command)
    {
        throw 'No dotnet host was found on PATH and the repository has no .dotnet install.'
    }
    return $command.Source
}

$script:DotnetHost = Get-RepositoryDotnet -RepositoryRoot $repoRoot
Write-Host "[managed-tests] host=$script:DotnetHost"

$script:SkippedFrameworks = @()

# Which Microsoft.NETCore.App major versions the pinned host can actually
# launch. Queried once from the host itself rather than assumed.
$script:HostRuntimeMajors = @(
    & $script:DotnetHost --list-runtimes 2>&1 |
        Where-Object { $_ -match '^Microsoft\.NETCore\.App\s+(\d+)\.' } |
        ForEach-Object { [int]$Matches[1] } |
        Sort-Object -Unique)
if ($script:HostRuntimeMajors.Count -eq 0)
{
    throw "'$script:DotnetHost --list-runtimes' reported no Microsoft.NETCore.App runtimes."
}

function Get-FrameworkRuntimeVersion
{
    param([Parameter(Mandatory = $true)][string]$TargetFramework)

    if ($TargetFramework -match '^net(?<major>\d+)\.(?<minor>\d+)$')
    {
        return "$($Matches['major']).$($Matches['minor'])"
    }
    return $TargetFramework
}

function Test-FrameworkExecutable
{
    param([Parameter(Mandatory = $true)][string]$TargetFramework)

    if ($TargetFramework -notmatch '^net(?<major>\d+)\.\d+$')
    {
        # Not a .NET Core style framework; let the run itself decide.
        return $true
    }
    return ([int]$Matches['major']) -in $script:HostRuntimeMajors
}

function Get-ProjectProperties
{
    param(
        [Parameter(Mandatory = $true)][string]$ProjectPath,
        [Parameter(Mandatory = $true)][string[]]$Property,
        [string]$TargetFramework
    )

    $arguments = @(
        'msbuild',
        $ProjectPath,
        '-nologo',
        "-getProperty:$($Property -join ',')",
        "-p:Configuration=$Configuration"
    )
    if (-not [string]::IsNullOrWhiteSpace($TargetFramework))
    {
        $arguments += "-p:TargetFramework=$TargetFramework"
    }

    $output = & $script:DotnetHost @arguments 2>&1
    if ($LASTEXITCODE -ne 0)
    {
        throw "MSBuild could not evaluate '$ProjectPath':$([Environment]::NewLine)$($output -join [Environment]::NewLine)"
    }

    if ($Property.Count -eq 1)
    {
        $properties = [pscustomobject]@{}
        $properties | Add-Member `
            -MemberType NoteProperty `
            -Name $Property[0] `
            -Value (($output -join [Environment]::NewLine).Trim())
        return $properties
    }

    try
    {
        return (($output -join [Environment]::NewLine) | ConvertFrom-Json).Properties
    }
    catch
    {
        throw "MSBuild returned invalid property data for '$ProjectPath':$([Environment]::NewLine)$($output -join [Environment]::NewLine)"
    }
}

function Resolve-ProjectPath
{
    param([Parameter(Mandatory = $true)][string]$Path)

    $candidate = if ([System.IO.Path]::IsPathRooted($Path))
    {
        $Path
    }
    else
    {
        Join-Path $repoRoot $Path
    }

    if (-not (Test-Path -LiteralPath $candidate -PathType Leaf))
    {
        throw "Test project does not exist: $Path"
    }

    $resolved = (Resolve-Path -LiteralPath $candidate).Path
    if ([System.IO.Path]::GetExtension($resolved) -ne '.csproj')
    {
        throw "Test project must be a .csproj file: $Path"
    }

    return $resolved
}

function Prepare-PackagedSwiftShaderIcd
{
    param(
        [Parameter(Mandatory = $true)][string]$AssemblyName,
        [Parameter(Mandatory = $true)][string]$TestDll
    )

    if ($AssemblyName -cne 'OpenUsd.Rendering.ConformanceTests' -or
        (-not $IsWindows -and -not $IsLinux) -or
        -not [string]::IsNullOrWhiteSpace($env:VK_DRIVER_FILES) -or
        -not [string]::IsNullOrWhiteSpace($env:VK_ICD_FILENAMES))
    {
        return $null
    }

    $rid = [System.Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
    return & (Join-Path $PSScriptRoot 'prepare-vulkan-test-runtime.ps1') `
        -Root (Split-Path -Parent $TestDll) `
        -Rid $rid `
        -Activate
}

function Get-CreateDumpPath
{
    param([Parameter(Mandatory = $true)][string]$TargetFramework)

    if ($TargetFramework -notmatch '^net(?<major>\d+)\.\d+$')
    {
        return $null
    }
    $major = $Matches['major']
    $hostFile = [IO.FileInfo]::new($script:DotnetHost)
    $resolved = $hostFile.ResolveLinkTarget($true)
    $dotnetRoot = if ($null -ne $resolved) { $resolved.DirectoryName } else { $hostFile.DirectoryName }
    $shared = Join-Path (Join-Path $dotnetRoot 'shared') 'Microsoft.NETCore.App'
    if (-not (Test-Path -LiteralPath $shared -PathType Container))
    {
        return $null
    }
    $name = if ($IsWindows) { 'createdump.exe' } else { 'createdump' }
    $candidate = Get-ChildItem -LiteralPath $shared -Directory |
        Where-Object { $_.Name -match "^$major\.\d+\.\d+$" } |
        Sort-Object { [version]$_.Name } -Descending |
        ForEach-Object { Join-Path $_.FullName $name } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
        Select-Object -First 1
    return $candidate
}

# Runs in a thread job beside the blocking test-host invocation, so it must not
# reference script functions or variables. It sleeps for the hang budget; if it
# is not stopped first, it asks the hung test host to write its own dump through
# the runtime diagnostics IPC channel (which works under Linux ptrace
# restrictions, because the runtime launches createdump as its own child), falls
# back to an external createdump, and then kills the test-host process tree so
# the invocation fails instead of consuming the whole job timeout.
$script:HangWatchdog = {
    param(
        [int]$ParentId,
        [string]$HostPath,
        [datetime]$StartedUtc,
        [int]$TimeoutSeconds,
        [string]$DiagnosticsDirectory,
        [string]$CreateDumpPath)

    $ErrorActionPreference = 'Stop'
    Start-Sleep -Seconds $TimeoutSeconds

    function Read-Exactly
    {
        param([IO.Stream]$Stream, [byte[]]$Buffer, [int]$TimeoutMilliseconds)

        $offset = 0
        while ($offset -lt $Buffer.Length)
        {
            $read = $Stream.ReadAsync($Buffer, $offset, $Buffer.Length - $offset)
            if (-not $read.Wait($TimeoutMilliseconds))
            {
                throw 'The runtime did not answer the dump request in time.'
            }
            if ($read.Result -eq 0)
            {
                throw 'The runtime closed the diagnostics channel before answering.'
            }
            $offset += $read.Result
        }
    }

    function Request-RuntimeDump
    {
        param([int]$ProcessId, [string]$Path)

        # Diagnostics IPC: Dump command set (0x01), GenerateCoreDump (0x01),
        # payload = UTF-16 dump path, dump type 2 (with heap), diagnostics 0.
        $nameChars = $Path + [char]0
        $payload = [IO.MemoryStream]::new()
        $payloadWriter = [IO.BinaryWriter]::new($payload)
        $payloadWriter.Write([uint32]$nameChars.Length)
        $payloadWriter.Write([Text.Encoding]::Unicode.GetBytes($nameChars))
        $payloadWriter.Write([uint32]2)
        $payloadWriter.Write([uint32]0)
        $payloadWriter.Flush()
        $body = $payload.ToArray()
        $message = [IO.MemoryStream]::new()
        $messageWriter = [IO.BinaryWriter]::new($message)
        $messageWriter.Write([Text.Encoding]::ASCII.GetBytes("DOTNET_IPC_V1`0"))
        $messageWriter.Write([uint16](20 + $body.Length))
        $messageWriter.Write([byte]1)
        $messageWriter.Write([byte]1)
        $messageWriter.Write([uint16]0)
        $messageWriter.Write($body)
        $messageWriter.Flush()
        $request = $message.ToArray()

        if ($IsWindows)
        {
            $stream = [IO.Pipes.NamedPipeClientStream]::new(
                '.',
                "dotnet-diagnostic-$ProcessId",
                [IO.Pipes.PipeDirection]::InOut,
                [IO.Pipes.PipeOptions]::Asynchronous)
            $stream.Connect(30000)
        }
        else
        {
            $endpoint = Get-ChildItem -LiteralPath ([IO.Path]::GetTempPath()) `
                -Filter "dotnet-diagnostic-$ProcessId-*-socket" -ErrorAction SilentlyContinue |
                Sort-Object LastWriteTimeUtc -Descending |
                Select-Object -First 1
            if ($null -eq $endpoint)
            {
                throw "No diagnostics socket was found for process $ProcessId."
            }
            $socket = [Net.Sockets.Socket]::new(
                [Net.Sockets.AddressFamily]::Unix,
                [Net.Sockets.SocketType]::Stream,
                [Net.Sockets.ProtocolType]::Unspecified)
            $socket.Connect([Net.Sockets.UnixDomainSocketEndPoint]::new($endpoint.FullName))
            $stream = [Net.Sockets.NetworkStream]::new($socket, $true)
        }
        try
        {
            $stream.Write($request, 0, $request.Length)
            $stream.Flush()
            $response = [byte[]]::new(24)
            Read-Exactly -Stream $stream -Buffer $response -TimeoutMilliseconds 600000
            $result = [BitConverter]::ToUInt32($response, 20)
            if ($response[16] -ne 0xFF -or $response[17] -ne 0 -or $result -ne 0)
            {
                throw ('The runtime refused the dump request: 0x{0:X8}.' -f $result)
            }
        }
        finally
        {
            $stream.Dispose()
        }
    }

    $hostName = [IO.Path]::GetFileNameWithoutExtension($HostPath)
    $candidates = @(Get-Process -Name $hostName -ErrorAction SilentlyContinue |
        Where-Object { $_.StartTime.ToUniversalTime() -ge $StartedUtc.AddSeconds(-5) })
    $targets = @($candidates | Where-Object { $null -ne $_.Parent -and $_.Parent.Id -eq $ParentId })
    if ($targets.Count -eq 0)
    {
        $targets = @($candidates | Where-Object { $_.Path -eq $HostPath })
    }

    New-Item -ItemType Directory -Force -Path $DiagnosticsDirectory | Out-Null
    $log = Join-Path $DiagnosticsDirectory 'hang.log'
    Add-Content -LiteralPath $log -Value (
        "Hang timeout of $TimeoutSeconds s expired at $([DateTime]::UtcNow.ToString('o')) " +
        "for '$HostPath' started at $($StartedUtc.ToString('o')); " +
        "test-host process(es): $(if ($targets.Count -gt 0) { $targets.Id -join ', ' } else { 'none found' }).")
    foreach ($target in $targets)
    {
        $dump = Join-Path $DiagnosticsDirectory "$hostName-$($target.Id).dmp"
        try
        {
            Request-RuntimeDump -ProcessId $target.Id -Path $dump
            Add-Content -LiteralPath $log -Value "Runtime wrote dump: $dump"
        }
        catch
        {
            Add-Content -LiteralPath $log -Value "Runtime dump request failed: $($_.Exception.Message)"
            if (-not [string]::IsNullOrWhiteSpace($CreateDumpPath))
            {
                $output = & $CreateDumpPath --withheap --name $dump ([string]$target.Id) 2>&1
                Add-Content -LiteralPath $log -Value (
                    "createdump exited with $LASTEXITCODE`: $($output -join [Environment]::NewLine)")
            }
            else
            {
                Add-Content -LiteralPath $log -Value 'No createdump fallback was found.'
            }
        }
        try
        {
            $target.Kill($true)
            Add-Content -LiteralPath $log -Value "Killed test-host process tree $($target.Id)."
        }
        catch
        {
            Add-Content -LiteralPath $log -Value "Could not kill process $($target.Id): $($_.Exception.Message)"
        }
    }
    [pscustomobject]@{ Fired = $true; Targets = @($targets.Id) }
}

function Get-ResultsDirectory
{
    param(
        [Parameter(Mandatory = $true)][string]$TestDll,
        [string[]]$Arguments = @()
    )

    for ($index = 0; $index -lt $Arguments.Count; $index++)
    {
        if ($Arguments[$index] -eq '--results-directory' -and $index + 1 -lt $Arguments.Count)
        {
            return $Arguments[$index + 1]
        }
        if ($Arguments[$index] -like '--results-directory=*')
        {
            return $Arguments[$index].Substring('--results-directory='.Length)
        }
    }
    return Join-Path (Split-Path -Parent $TestDll) 'TestResults'
}

if ($TestArguments -contains '--minimum-expected-tests' -or
    $TestArguments -match '^--minimum-expected-tests=')
{
    throw 'Use -MinimumExpectedTests instead of passing --minimum-expected-tests as a test argument.'
}

$projectPaths = [System.Collections.Generic.List[string]]::new()
if ($null -ne $Project -and $Project.Count -gt 0)
{
    foreach ($path in $Project)
    {
        $projectPaths.Add((Resolve-ProjectPath $path))
    }
}
else
{
    $testRoot = Join-Path $repoRoot 'tests'
    foreach ($candidate in Get-ChildItem -LiteralPath $testRoot -Recurse -Filter '*.csproj' -File |
        Sort-Object FullName)
    {
        $properties = Get-ProjectProperties `
            -ProjectPath $candidate.FullName `
            -Property @('IsTestProject', 'OpenUsdRequiresNativeRuntime')
        if ($properties.IsTestProject -eq 'true')
        {
            if ($properties.OpenUsdRequiresNativeRuntime -eq 'true')
            {
                Write-Host (
                    "[managed-tests] SKIPPED $($candidate.BaseName): " +
                    'the project requires a staged OpenUSD native runtime. ' +
                    'Run eng/run-native-managed-tests.ps1 for native-backed managed tests.')
                continue
            }
            $projectPaths.Add($candidate.FullName)
        }
    }
}

if ($projectPaths.Count -eq 0)
{
    throw 'No managed test projects were found.'
}

$runs = [System.Collections.Generic.List[object]]::new()
$failures = [System.Collections.Generic.List[string]]::new()
foreach ($projectPath in $projectPaths)
{
    try
    {
        $properties = Get-ProjectProperties `
            -ProjectPath $projectPath `
            -Property @(
                'IsTestProject',
                'TargetFrameworks',
                'TargetFramework',
                'AssemblyName'
            )
        if ($properties.IsTestProject -ne 'true')
        {
            throw "'$projectPath' is not a test project."
        }

        $declaredFrameworks = if (-not [string]::IsNullOrWhiteSpace($properties.TargetFrameworks))
        {
            @($properties.TargetFrameworks -split ';' |
                Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        }
        elseif (-not [string]::IsNullOrWhiteSpace($properties.TargetFramework))
        {
            @($properties.TargetFramework)
        }
        else
        {
            throw "'$projectPath' does not declare a target framework."
        }

        $selectedFrameworks = if ($null -ne $Framework -and $Framework.Count -gt 0)
        {
            foreach ($requestedFramework in $Framework)
            {
                if ($requestedFramework -notin $declaredFrameworks)
                {
                    throw "'$projectPath' does not target '$requestedFramework'."
                }
            }
            @($Framework)
        }
        else
        {
            $declaredFrameworks
        }

        foreach ($targetFramework in $selectedFrameworks)
        {
            # Refuse to report a count for a framework the pinned host cannot
            # launch. Skipping is fine -- CI installs all three framework runtimes
            # and runs all three -- but it must be stated, not inferred. A
            # silent skip that still prints a total is indistinguishable from a
            # passing run and has already produced test counts that were never
            # measured.
            if (-not (Test-FrameworkExecutable -TargetFramework $targetFramework))
            {
                $version = Get-FrameworkRuntimeVersion -TargetFramework $targetFramework
                Write-Host (
                    "[managed-tests] SKIPPED $([System.IO.Path]::GetFileNameWithoutExtension($projectPath)) ($targetFramework): " +
                    "the pinned host has no Microsoft.NETCore.App $version runtime, " +
                    'so this framework builds but cannot execute here. ' +
                    'It is executed by CI.')
                $script:SkippedFrameworks += "$([System.IO.Path]::GetFileNameWithoutExtension($projectPath)) ($targetFramework)"
                continue
            }

            $targetProperties = Get-ProjectProperties `
                -ProjectPath $projectPath `
                -Property @('AssemblyName', 'OutputPath', 'TargetPath') `
                -TargetFramework $targetFramework
            if ([string]::IsNullOrWhiteSpace($targetProperties.AssemblyName) -or
                [string]::IsNullOrWhiteSpace($targetProperties.OutputPath) -or
                [string]::IsNullOrWhiteSpace($targetProperties.TargetPath))
            {
                throw "Could not resolve the output DLL for '$projectPath' ($targetFramework)."
            }

            $expectedName = "$($targetProperties.AssemblyName).dll"
            if ([System.IO.Path]::GetFileName($targetProperties.TargetPath) -ne $expectedName)
            {
                throw "Resolved target '$($targetProperties.TargetPath)' does not match assembly '$expectedName'."
            }

            $runs.Add([pscustomobject]@{
                Project = $projectPath
                Framework = $targetFramework
                AssemblyName = $targetProperties.AssemblyName
                OutputPath = $targetProperties.OutputPath
                Dll = $targetProperties.TargetPath
            })
        }
    }
    catch
    {
        $failures.Add($_.Exception.Message)
    }
}

$passed = 0
$vulkanEnvironmentNames = @(
    'PATH',
    'LD_LIBRARY_PATH',
    'DYLD_LIBRARY_PATH',
    'VK_DRIVER_FILES',
    'VK_ICD_FILENAMES',
    'OPENUSD_REQUIRE_SWIFTSHADER',
    'OPENUSD_VULKAN_API_VERSION',
    'OPENUSD_VULKAN_DRIVER_PATH',
    'OPENUSD_VULKAN_DRIVER_SHA256',
    'OPENUSD_VULKAN_LOADER_PATH',
    'OPENUSD_VULKAN_LOADER_SHA256',
    'OPENUSD_VULKAN_MANIFEST_PATH'
)
foreach ($run in $runs)
{
    $label = "$($run.AssemblyName) ($($run.Framework))"
    if (-not (Test-Path -LiteralPath $run.Dll -PathType Leaf))
    {
        $failures.Add("$label is missing its built test DLL: $($run.Dll)")
        continue
    }

    Write-Host "[managed-tests] Running $label"
    $runStamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffZ')
    $arguments = @(
        $run.Dll,
        '--minimum-expected-tests',
        $MinimumExpectedTests,
        '--no-ansi',
        '--progress',
        'off'
    )
    if ($TestArguments -notcontains '--report-trx')
    {
        $arguments += @(
            '--report-trx',
            '--report-trx-filename',
            "$($run.AssemblyName)-$($run.Framework)-$runStamp.trx")
    }
    $arguments += $TestArguments
    $diagnosticsDirectory = Join-Path (Join-Path (Join-Path $repoRoot 'artifacts') 'managed-test-hangs') `
        "$($run.AssemblyName)-$($run.Framework)-$runStamp"
    $resultsDirectory = Get-ResultsDirectory -TestDll $run.Dll -Arguments $TestArguments
    $watchdog = $null
    $hang = $null
    $testHost = $script:DotnetHost
    if ($UseWindowsAppHost)
    {
        $testHost = [IO.Path]::ChangeExtension($run.Dll, '.exe')
        if (-not (Test-Path -LiteralPath $testHost -PathType Leaf))
        {
            throw "The original built Windows test application host is missing: $testHost"
        }
        $arguments = @($arguments | Select-Object -Skip 1)
        Write-Host "[managed-tests] Windows native-loader AppDir=$([IO.Path]::GetDirectoryName($testHost))"
    }
    $oldVulkanEnvironment = @{}
    $oldDotnetRootX64 = [Environment]::GetEnvironmentVariable('DOTNET_ROOT_X64', 'Process')
    $oldDotnetRoot = [Environment]::GetEnvironmentVariable('DOTNET_ROOT', 'Process')
    $driverRegistration = $null
    foreach ($name in $vulkanEnvironmentNames)
    {
        $oldVulkanEnvironment[$name] = [Environment]::GetEnvironmentVariable(
            $name,
            'Process')
    }
    try
    {
        if ($UseWindowsAppHost)
        {
            $selectedRuntimeRoot = [IO.Path]::GetDirectoryName($script:DotnetHost)
            [Environment]::SetEnvironmentVariable('DOTNET_ROOT_X64', $selectedRuntimeRoot, 'Process')
            [Environment]::SetEnvironmentVariable('DOTNET_ROOT', $selectedRuntimeRoot, 'Process')
        }
        try
        {
            $swiftShaderIcd = Prepare-PackagedSwiftShaderIcd `
                -AssemblyName $run.AssemblyName `
                -TestDll $run.Dll
            if (-not [string]::IsNullOrWhiteSpace($swiftShaderIcd))
            {
                $driverRegistration = Register-VulkanTestRuntimeDriver `
                    -ManifestPath $swiftShaderIcd
            }
        }
        catch
        {
            $failures.Add("$label could not configure Vulkan conformance: $($_.Exception.Message)")
            continue
        }

        if (-not [string]::IsNullOrWhiteSpace($swiftShaderIcd))
        {
            Write-Host "[managed-tests] Using packaged SwiftShader ICD: $swiftShaderIcd"
        }

        $startedUtc = [DateTime]::UtcNow
        $watchdog = Start-ThreadJob -ScriptBlock $script:HangWatchdog -ArgumentList @(
            $PID,
            [IO.Path]::GetFullPath($testHost),
            $startedUtc,
            ($HangTimeoutMinutes * 60),
            $diagnosticsDirectory,
            (Get-CreateDumpPath -TargetFramework $run.Framework))
        & $testHost @arguments
        $exitCode = $LASTEXITCODE
    }
    finally
    {
        if ($null -ne $watchdog)
        {
            Stop-Job -Job $watchdog
            $hang = Receive-Job -Job $watchdog -ErrorAction SilentlyContinue |
                Where-Object { $_.Fired } |
                Select-Object -First 1
            Remove-Job -Job $watchdog -Force
        }
        [Environment]::SetEnvironmentVariable('DOTNET_ROOT_X64', $oldDotnetRootX64, 'Process')
        [Environment]::SetEnvironmentVariable('DOTNET_ROOT', $oldDotnetRoot, 'Process')
        try
        {
            Restore-VulkanTestRuntimeDriver -State $driverRegistration
        }
        finally
        {
            foreach ($name in $vulkanEnvironmentNames)
            {
                if ($null -eq $oldVulkanEnvironment[$name])
                {
                    Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
                }
                else
                {
                    [Environment]::SetEnvironmentVariable(
                        $name,
                        $oldVulkanEnvironment[$name],
                        'Process')
                }
            }
        }
    }

    if ($null -ne $hang)
    {
        if (Test-Path -LiteralPath $resultsDirectory -PathType Container)
        {
            Get-ChildItem -LiteralPath $resultsDirectory -File |
                Where-Object { $_.LastWriteTimeUtc -ge $startedUtc } |
                Copy-Item -Destination $diagnosticsDirectory -ErrorAction SilentlyContinue
        }
        $message = "$label exceeded the $HangTimeoutMinutes-minute hang timeout; " +
            "the test host was dumped and killed. Diagnostics: $diagnosticsDirectory"
        Write-Host "::error title=Managed test host hang::$message"
        $failures.Add($message)
        continue
    }

    if ($exitCode -eq 0)
    {
        $passed++
        Write-Host "[managed-tests] Passed $label"
    }
    else
    {
        $failures.Add("$label exited with code $exitCode.")
    }
}

Write-Host "[managed-tests] Summary: $passed passed, $($failures.Count) failed."
if ($script:SkippedFrameworks.Count -gt 0)
{
    # State skips in the summary, not only where they happened. A reader who
    # sees only the pass count must not mistake it for full framework coverage.
    Write-Host (
        "[managed-tests] NOT EXECUTED here ($($script:SkippedFrameworks.Count)): " +
        ($script:SkippedFrameworks -join ', '))
    Write-Host (
        '[managed-tests] Those target frameworks build but have no matching ' +
        'runtime in the pinned host. CI installs all three framework runtimes ' +
        'and runs them there. Do not report a count for them from this run.')
}
if ($failures.Count -gt 0)
{
    foreach ($failure in $failures)
    {
        Write-Error "[managed-tests] $failure" -ErrorAction Continue
    }
    throw "[managed-tests] $($failures.Count) test run(s) failed; later commands must not replace this verdict."
}
