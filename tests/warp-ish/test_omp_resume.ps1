[CmdletBinding()]
param([string]$ScratchRoot)
$ErrorActionPreference = 'Stop'
$checkout = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$source = Join-Path $checkout 'app/assets/bundled/bootstrap/pwsh.ps1'
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($source, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw $errors[0] }
$implementations = $ast.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -match '^(Get|Invoke|Start|Resume)-WarpIsh.*Omp'
}, $true)
if ($implementations.Count -ne 6) { throw 'OMP restore functions missing from packaged shell bootstrap' }
foreach ($implementation in $implementations) { . ([scriptblock]::Create($implementation.Extent.Text)) }

if (!$ScratchRoot) { $ScratchRoot = Join-Path $checkout '.agent/tmp' }
$root = [IO.Directory]::CreateDirectory((Join-Path $ScratchRoot ('omp-resume-' + [guid]::NewGuid().ToString('N')))).FullName
$shim = Join-Path $root 'omp-fixture.ps1'
$agent = [IO.Directory]::CreateDirectory((Join-Path $root 'agent')).FullName
$maps = [IO.Directory]::CreateDirectory((Join-Path $agent 'terminal-sessions')).FullName
$location = [IO.Directory]::CreateDirectory((Join-Path $root 'a [shared] directory')).FullName
$profileName = 'isolated'
$launched = [Collections.Generic.List[string]]::new()
$calls = [Collections.Generic.List[string]]::new()

# Mock the single native program lookup. The fixture runs in this PowerShell
# process and records the arguments the product would pass to OMP.
function Get-Command([string]$Name, [string]$CommandType, [string]$ErrorAction) {
    if ($Name -ne 'omp.exe' -or $CommandType -ne 'Application') { throw "Unexpected lookup $Name" }
    return [pscustomobject]@{ Source = $shim }
}
@'
if ($args[0] -ne '--profile' -or $args[1] -ne $profileName) { throw 'Wrong OMP profile' }
$calls.Add(($args -join '|'))
if ($args[2] -eq 'config' -and $args[3] -eq 'path') { $global:LASTEXITCODE = 0; $agent; return }
if ($env:WARP_ISH_OMP_ACTIVE -and [IO.File]::Exists($env:WARP_ISH_OMP_ACTIVE)) {
    $stream = [IO.File]::Open($env:WARP_ISH_OMP_ACTIVE, 'Open', 'Read', [IO.FileShare]'ReadWrite, Delete')
    $reader = [IO.StreamReader]::new($stream)
    try { $registration = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
    if (!$env:TERM_SESSION_ID.EndsWith("-" + $registration.token)) { throw 'Wrong launch identity' }
    if ($args.Count -eq 4) { $launched.Add($args[3]) }
    elseif ($args.Count -ne 2) { throw 'Wrong initial arguments' }
    $logfile = Join-Path $location "managed-$($registration.token).jsonl"
    [IO.File]::WriteAllText($logfile, '{"type":"session"}')
    [IO.File]::WriteAllLines((Join-Path $maps ('apple-' + $env:TERM_SESSION_ID)), @($location,$logfile))
    if ($freeze) { [IO.File]::Move($env:WARP_ISH_OMP_ACTIVE,$env:WARP_ISH_OMP_PENDING) }
    if ($failedExit) { & $env:ComSpec /d /c 'exit 13' }
    return
}
if ($args[2] -ne '--resume' -or $args.Count -ne 4) { throw 'Unexpected resume arguments' }
$launched.Add($args[3])
'@ | Set-Content -LiteralPath $shim -Encoding UTF8
function Set-Pane([string]$id) {
    $env:WARP_TERMINAL_SESSION_UUID = $id
    $env:TERM_SESSION_ID = "dev.warpish.WarpIsh-$id"
}
function Assert-Refused([string]$pattern) {
    $count = $launched.Count
    try { Resume-WarpIshOmp -ProfileName $profileName }
    catch { if ($_.Exception.Message -like $pattern -and $launched.Count -eq $count) { return }; throw }
    throw 'An unresolved pane was launched'
}
$saved = @{}
$variables = @('WARP_TERMINAL_SESSION_UUID','TERM_SESSION_ID','ZELLIJ_PANE_ID','TMUX_PANE','CMUX_SURFACE_ID','KITTY_WINDOW_ID','WEZTERM_PANE','WARP_ISH_OMP_ACTIVE','WARP_ISH_OMP_PENDING')
foreach ($key in $variables) {
    $saved[$key] = [Environment]::GetEnvironmentVariable($key)
    [Environment]::SetEnvironmentVariable($key, $null)
}
Push-Location -LiteralPath $location
try {
    foreach ($id in @([guid]::NewGuid().ToString('N'), [guid]::NewGuid().ToString('N'))) {
        Set-Pane $id
        $session = Join-Path $location "session-$id.jsonl"
        [IO.File]::WriteAllText($session, '{"type":"session"}')
        $map = Join-Path $maps ('apple-' + $env:TERM_SESSION_ID)
        [IO.File]::WriteAllLines($map, @($location,$session))
        Resume-WarpIshOmp -ProfileName $profileName
        if ($launched[$launched.Count-1] -cne $session) { throw 'Resumed the wrong session' }
    }
    if ($launched.Count -ne 2 -or $launched[0] -eq $launched[1]) { throw 'Pane identity collision' }
    # Current OMP writes a fixed-width title slot before the session header.
    # Its title can change independently of the exact conversation we captured.
    $boundId = [guid]::NewGuid().ToString()
    $known = @{sessionId=$boundId; transcript=$session}
    $context = Get-WarpIshOmpContext $profileName
    foreach ($title in '', 'renamed by the user') {
        $slot = @{type='title';v=1;title=$title;pad='    '} | ConvertTo-Json -Compress
        $header = @{type='session';id=$boundId} | ConvertTo-Json -Compress
        [IO.File]::WriteAllLines($session, @($slot,$header))
        if ((Get-WarpIshOmpTranscript $context $env:TERM_SESSION_ID $known) -ne $session) {throw 'The named OMP transcript was lost'}
    }
    $known.sessionId = [guid]::NewGuid().ToString()
    try { Get-WarpIshOmpTranscript $context $env:TERM_SESSION_ID $known; throw 'Foreign conversation was accepted' }
    catch { if ($_.Exception.Message -notlike '*identity changed*') {throw} }
    [IO.File]::WriteAllLines($map, @($root,$session))
    Assert-Refused '*unavailable in this directory*'
    [IO.File]::WriteAllLines($map, @($location,(Join-Path $root 'missing.jsonl'),'fresh'))
    Assert-Refused '*unavailable in this directory*'
    Set-Pane ([guid]::NewGuid().ToString('N'))
    Assert-Refused '*no OMP session*'
    $env:TMUX_PANE = '%7'
    Assert-Refused '*nested terminal*'
    Remove-Item -LiteralPath Env:TMUX_PANE
    $env:WARP_ISH_OMP_ACTIVE = Join-Path $root 'pane.active'
    $env:WARP_ISH_OMP_PENDING = Join-Path $root 'pane.pending'
    $manualRetry = $env:WARP_ISH_OMP_PENDING + '.manual'
    $freeze = $false
    Start-WarpIshOmp -ProfileName $profileName -RestoreOnReopen
    if ([IO.File]::Exists($env:WARP_ISH_OMP_ACTIVE) -or [IO.File]::Exists($env:WARP_ISH_OMP_PENDING)) { throw 'Ordinary exit armed a restore' }
    $freeze = $true
    Start-WarpIshOmp -ProfileName $profileName -RestoreOnReopen
    $registration = [IO.File]::ReadAllText($env:WARP_ISH_OMP_PENDING) | ConvertFrom-Json
    $expected = Join-Path $location "managed-$($registration.token).jsonl"
    $freeze = $false
    $offline = Join-Path $root 'offline-agent'
    [IO.Directory]::Move($agent, $offline)
    try {
        try { Resume-WarpIshOmp -Pending; throw 'Disconnected profile was accepted' }
        catch { if ($_.Exception.Message -notlike '*no OMP session*') { throw } }
        $retained = [IO.File]::ReadAllText($manualRetry) | ConvertFrom-Json
        if ($retained.token -ne $registration.token) { throw 'Disconnected profile lost its pending launch' }
    } finally { [IO.Directory]::Move($offline, $agent) }
    Resume-WarpIshOmp
    if ($launched.Count -ne 3 -or $launched[2] -ne $expected) { throw 'Cold restore used the wrong launch' }
    $count = $calls.Count
    Resume-WarpIshOmp -Pending
    if ($calls.Count -ne $count) { throw 'Cold restore was delivered twice' }
    $failedExit = $true
    Start-WarpIshOmp -ProfileName $profileName -RestoreOnReopen
    $retry = [IO.File]::ReadAllText($manualRetry)
    if ($LASTEXITCODE -ne 13) { throw 'Nonzero fixture exit was not observed' }
    # The next automatic bootstrap takes no action; the new shell remains usable.
    $env:WARP_ISH_OMP_ACTIVE = Join-Path $root 'next-instance.active'
    $beforeReopen = $calls.Count
    Resume-WarpIshOmp -Pending
    if ($calls.Count -ne $beforeReopen -or [IO.File]::Exists($env:WARP_ISH_OMP_PENDING)) { throw 'Failed OMP was rearmed on cold startup' }
    Resume-WarpIshOmp
    if ($LASTEXITCODE -ne 13 -or $retry -cne [IO.File]::ReadAllText($manualRetry)) { throw 'Nonzero resume lost the binding' }
    $failedExit = $false
    Resume-WarpIshOmp
    if ([IO.File]::Exists($manualRetry) -or [IO.File]::Exists($env:WARP_ISH_OMP_PENDING)) { throw 'Successful retry stayed armed' }
    $count = $calls.Count
    $registration.program = Join-Path $root 'other-omp.exe'
    [IO.File]::WriteAllText($env:WARP_ISH_OMP_PENDING, ($registration | ConvertTo-Json -Compress))
    try { Resume-WarpIshOmp -Pending; throw 'Executable replacement accepted' }
    catch { if ($_.Exception.Message -notlike '*executable changed*') { throw } }
    if ($calls.Count -ne $count) { throw 'Unexpected executable received a request' }
    'PASS: distinct panes, cold restore once, normal exit, missing transcript, different directory, nested terminal, replaced executable, retry after the profile returns, and native nonzero exit on initial launch and resume.'
} finally {
    Pop-Location
    foreach ($key in $variables) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
    if ((Split-Path $root -Parent) -ne (Resolve-Path -LiteralPath $ScratchRoot).Path) { throw "Unexpected fixture root $root" }
    Remove-Item -LiteralPath $root -Recurse -Force
}
