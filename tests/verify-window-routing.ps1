$ErrorActionPreference = 'Stop'

$monitor = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '..\WindowMonitor.cs')
$menu = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '..\TeachMenu.cs')

if ($monitor -notmatch 'RescanExistingWindows\(') {
    throw 'WindowMonitor must rescan existing windows after monitoring starts.'
}

if ($monitor -notmatch 'RescanProcessWindows\(processName\)') {
    throw 'Teaching a rule must rescan all windows of the process.'
}

if ($menu -notmatch 'FindByDeviceName\(') {
    throw 'TeachMenu must resolve the selected screen by device name at execution time.'
}

if ($monitor -notmatch '教学复核|apply复核') {
    throw 'Window movement must have a delayed position verification log.'
}

Write-Output 'window routing regression checks passed'
