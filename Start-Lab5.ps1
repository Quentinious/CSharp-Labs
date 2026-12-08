param(
    [ValidateRange(1, 100)]
    [int]$Days = 100,
    [switch]$Inspect,
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$dotnet = (Get-Command dotnet).Source
$settings = Get-Content -Raw (Join-Path $PSScriptRoot 'Lab5.Student\lab5.settings.json') | ConvertFrom-Json
$teachers = $settings.teachers.PSObject.Properties
$services = @()

function Test-Lab5Port([uri]$Url) {
    $connection = [Net.Sockets.TcpClient]::new()
    try {
        $attempt = $connection.ConnectAsync($Url.Host, $Url.Port)
        return $attempt.Wait(150) -and $connection.Connected
    }
    catch {
        return $false
    }
    finally {
        $connection.Dispose()
    }
}

function Get-Lab5Dll([string]$Project) {
    Join-Path $PSScriptRoot "$Project\bin\Debug\net10.0\$Project.dll"
}

function Start-Lab5Service([string]$Project, [string]$Name, [string]$Url, [string[]]$Options) {
    $dll = Get-Lab5Dll $Project
    $log = Join-Path $logDirectory $Name
    $arguments = @(('"{0}"' -f $dll), '--urls', $Url, '--Logging:LogLevel:Default', 'Warning') + $Options
    $process = Start-Process -FilePath $dotnet -ArgumentList $arguments -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput "$log.out.log" -RedirectStandardError "$log.err.log"
    [pscustomobject]@{ Name = $Name; Url = $Url; Process = $process; Log = "$log.err.log" }
}

try {
    $addresses = @($settings.historyUrl) + @($teachers.Value)
    if (@($addresses | Select-Object -Unique).Count -ne 7) {
        throw 'Configure seven distinct service addresses in Lab5.Student/lab5.settings.json.'
    }
    foreach ($url in $addresses) {
        if (Test-Lab5Port $url) {
            throw "Port already in use at $url. Stop the existing service or change lab5.settings.json."
        }
    }

    if (!$NoBuild) {
        & $dotnet build (Join-Path $PSScriptRoot 'Csharp.sln')
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }

    $logDirectory = Join-Path $PSScriptRoot "Lab5.Student\bin\lab5-logs\$PID"
    New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
    $services += Start-Lab5Service 'Lab5.History' 'History' $settings.historyUrl @()
    foreach ($teacher in $teachers) {
        $options = @('--Subject', $teacher.Name, '--HistoryUrl', $settings.historyUrl)
        $services += Start-Lab5Service 'Lab5.Teacher' $teacher.Name $teacher.Value $options
    }

    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    foreach ($service in $services) {
        while (!(Test-Lab5Port $service.Url)) {
            if ($service.Process.HasExited -or [DateTime]::UtcNow -ge $deadline) {
                throw "$($service.Name) failed to start at $($service.Url). See $($service.Log)."
            }
            Start-Sleep -Milliseconds 100
        }
        Write-Host "$($service.Name) $($service.Url) (PID $($service.Process.Id))"
    }

    & $dotnet (Get-Lab5Dll 'Lab5.Student') $Days
    $studentExitCode = $LASTEXITCODE
    if ($Inspect) {
        Read-Host 'Check the HTTP API in another PowerShell window. Press Enter to stop the services' | Out-Null
    }
    exit $studentExitCode
}
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
finally {
    foreach ($service in $services) {
        if (!$service.Process.HasExited) {
            Stop-Process -InputObject $service.Process -ErrorAction SilentlyContinue
            $service.Process.WaitForExit()
        }
        $service.Process.Dispose()
    }
}
