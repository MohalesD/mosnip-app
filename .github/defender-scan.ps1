# Scans the installer and the app with Microsoft Defender, using today's definitions.
# A harmless industry test file (EICAR) goes first, to prove the scanner is awake.
param([Parameter(Mandatory)][string[]]$Files)
$ErrorActionPreference = "Continue"
$mp = Get-ChildItem "$env:ProgramData\Microsoft\Windows Defender\Platform\*\MpCmdRun.exe" -ErrorAction SilentlyContinue | Sort-Object FullName | Select-Object -Last 1 -ExpandProperty FullName
if (-not $mp) { $mp = "$env:ProgramFiles\Windows Defender\MpCmdRun.exe" }
if (-not (Test-Path $mp)) { "FAIL  Defender isn't on this machine"; exit 1 }
Get-Service WinDefend | ForEach-Object { "INFO  Defender service: $($_.Status)" }
Set-MpPreference -MAPSReporting Advanced -SubmitSamplesConsent NeverSend -CloudBlockLevel High
& $mp -SignatureUpdate | Select-Object -Last 2
$s = Get-MpComputerStatus; "INFO  engine $($s.AMEngineVersion), definitions $($s.AntivirusSignatureVersion)"
function Scan($p) { $o = & $mp -Scan -ScanType 3 -File $p -DisableRemediation; [pscustomobject]@{ Code = $LASTEXITCODE; Text = ($o -join "`n") } }

$dir = Join-Path $env:TEMP "scan-check"; New-Item -ItemType Directory -Force $dir | Out-Null
$t = Join-Path $dir "eicar.txt"
[IO.File]::WriteAllText($t, 'X5O!P%@AP[4\PZX54(P^)7CC)7}$' + 'EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*')
$c = Scan $t; Remove-Item $t -Force -ErrorAction SilentlyContinue
if ($c.Code -ne 2 -or $c.Text -notmatch "EICAR") { "FAIL  the scanner missed its own test file, so a clean result would mean nothing"; $c.Text; exit 1 }
"PASS  scanner catches its test file"
$bad = 0
foreach ($f in $Files) {
  $p = (Resolve-Path $f | Select-Object -First 1).Path; $r = Scan $p
  "INFO  SHA-256 $((Get-FileHash $p).Hash) $(Split-Path $p -Leaf)"
  if ($r.Code -eq 0) { "PASS  no threats in $(Split-Path $p -Leaf)" } else { "FAIL  $(Split-Path $p -Leaf)"; $r.Text; $bad++ }
}
exit $bad
