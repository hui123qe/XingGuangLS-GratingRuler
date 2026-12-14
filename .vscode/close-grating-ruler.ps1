param(
    [Parameter(Mandatory = $true)]
    [string]$ProjectDirectory,
    [ValidateRange(1, 120)]
    [int]$TimeoutSeconds = 30
)

$ErrorActionPreference = 'Stop'

try {
    $projectPath = (Resolve-Path -LiteralPath $ProjectDirectory).Path
    $binaryRoot = [IO.Path]::GetFullPath((Join-Path $projectPath 'bin')).TrimEnd('\') + '\'
    # Match only this workspace's apphost or an absolute DLL argument to dotnet.
    $dllArgument = '(?i)(?:^|\s)"?' + [regex]::Escape($binaryRoot) + '(?:[^"\r\n]*\\)?GratingRuler\.dll(?="|\s|$)'
    $candidates = Get-CimInstance Win32_Process -Filter "Name = 'GratingRuler.exe' OR Name = 'dotnet.exe'"
    $targets = @($candidates | Where-Object {
        if ($_.Name -ieq 'GratingRuler.exe') {
            $_.ExecutablePath -and $_.ExecutablePath.StartsWith($binaryRoot, [StringComparison]::OrdinalIgnoreCase)
        } else {
            $_.CommandLine -and ($_.CommandLine.Replace('/', '\') -match $dllArgument)
        }
    })

    foreach ($target in $targets) {
        $application = Get-Process -Id $target.ProcessId -ErrorAction SilentlyContinue
        if ($null -eq $application) { continue }
        try {
            # Do not send a close request if a process ID has been reused.
            if ([Math]::Abs(($application.StartTime - $target.CreationDate).TotalSeconds) -gt 1) {
                throw "Process identity changed for PID $($target.ProcessId); launch cancelled."
            }
            $application.Refresh()
            if ($application.HasExited) { continue }
            Write-Host "Closing previous GratingRuler instance (PID $($application.Id))..."
            if (-not $application.CloseMainWindow()) {
                if ($application.HasExited) { continue }
                throw "Cannot request a normal close. Close the application/dialog or stop its debugger, then retry."
            }
            if (-not $application.WaitForExit($TimeoutSeconds * 1000)) {
                throw "GratingRuler did not close within $TimeoutSeconds seconds. Check its shutdown message or debugger, then retry."
            }
        } finally {
            $application.Dispose()
        }
    }
    Write-Host 'Previous instances closed. Ready to build.'
    exit 0
} catch {
    Write-Error -Message $_.Exception.Message -ErrorAction Continue
    exit 1
}
