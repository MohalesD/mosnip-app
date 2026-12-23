# Creates MoSnip shortcuts on the Desktop and in the Start menu, pointing at the MoSnip.exe beside this script.
$exe = Join-Path $PSScriptRoot 'MoSnip.exe'
$shell = New-Object -ComObject WScript.Shell
foreach ($folder in [Environment]::GetFolderPath('Desktop'), [Environment]::GetFolderPath('Programs')) {
    $link = $shell.CreateShortcut((Join-Path $folder 'MoSnip.lnk'))
    $link.TargetPath = $exe
    $link.WorkingDirectory = $PSScriptRoot
    $link.IconLocation = Join-Path $PSScriptRoot 'MoSnip.ico' # its own file, so Start can't cache a blank icon mid-update
    $link.Description = 'Snip a region of the screen'
    $link.Save()
    "created $($link.FullName)"
}
