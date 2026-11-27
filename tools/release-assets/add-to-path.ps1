#Requires -Version 5.1
[CmdletBinding(SupportsShouldProcess = $true)]
param([switch] $AddToPath)
$ErrorActionPreference = 'Stop'
if (!$AddToPath) {
    Write-Output 'Opt in with: powershell -File .\add-to-path.ps1 -AddToPath'
    Write-Output 'Keep this extracted directory in its permanent location before opting in.'
    return
}
$directory = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd([IO.Path]::DirectorySeparatorChar)
if ($directory.Contains(';')) { throw 'A directory containing a semicolon cannot be added safely to Windows PATH.' }
$current = [Environment]::GetEnvironmentVariable('Path', 'User')
$alreadyPresent = @($current -split ';' | Where-Object { $_ } | Where-Object {
    [Environment]::ExpandEnvironmentVariables($_).TrimEnd('\') -ieq $directory
}).Count -gt 0
if ($alreadyPresent) { Write-Output 'This directory is already on your user PATH.'; return }
$updated = if ([string]::IsNullOrEmpty($current)) { $directory } else { $current.TrimEnd(';') + ';' + $directory }
if ($PSCmdlet.ShouldProcess('Current user PATH', "Add $directory")) {
    [Environment]::SetEnvironmentVariable('Path', $updated, 'User')
    Write-Output 'Added to your user PATH. Open a new terminal to use llm-huddle by name.'
}
