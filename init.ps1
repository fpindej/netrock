#Requires -Version 5.1
<#
.SYNOPSIS
    Turns the NETrock template into your own project.

.DESCRIPTION
    Turns the NETrock template into your own project: renames MyProject,
    sets ports and secrets, seeds a dev superuser, builds, creates the initial
    migration, runs the tests and commits the result. If a step fails, the
    project is rolled back to exactly how it was before.

    Environment:
      NETROCK_INIT_PASSWORD Dev superuser password (-Password wins)
      NO_COLOR, CI          Plain output: no colors, no live timers

    Exit codes:
      0 success, 1 internal error, 2 usage error, 3 preflight failed,
      4 aborted, 5 file changes failed, 6 restore failed, 7 build failed,
      8 migration failed, 9 tests failed, 10 placeholders remain,
      11 git commit failed, 130 interrupted

.PARAMETER Name
    Project name in PascalCase, e.g. Acme (prompted if omitted). Alias: -n.

.PARAMETER Port
    Base port 1024-65525 (default 13000); uses base to base+10:
    frontend +0, Aspire dashboard +1, API +2, pgAdmin +3,
    Postgres +4, RustFS +5, RustFS console +6,
    MailPit SMTP +7, MailPit +8, Aspire OTLP +9,
    Aspire resource service +10. Alias: -p.

.PARAMETER Email
    Dev superuser email (default superuser@test.com). Alias: -e.

.PARAMETER Password
    Dev superuser password (default Superuser123!).
    Prefer the NETROCK_INIT_PASSWORD environment variable.

.PARAMETER Multitenancy
    Start with multiple workspaces (default: single workspace).

.PARAMETER Yes
    No prompts: use flags and defaults (requires -Name). Alias: -y.

.PARAMETER DryRun
    Check prerequisites and show the plan; change nothing.

.PARAMETER NoMigration
    Do not create the initial database migration.

.PARAMETER NoBuild
    Do not run the tests (the build still runs for the migration).

.PARAMETER NoCommit
    Leave the changes uncommitted.

.PARAMETER NoAspire
    Do not offer to start the app at the end.

.PARAMETER KeepOnFailure
    On failure, keep the half-initialized tree instead of rolling back.

.PARAMETER Help
    Show this help. Alias: -h.

.PARAMETER ExtraArgs
    Collects unexpected arguments so they can be reported with a readable message.

.EXAMPLE
    .\init.ps1

.EXAMPLE
    .\init.ps1 -Name Acme -Yes

.EXAMPLE
    .\init.ps1 -Name Acme -Port 14000 -DryRun

.EXAMPLE
    .\init.ps1 -Name Acme -Port 14000 -Multitenancy -Yes

.EXAMPLE
    $env:NETROCK_INIT_PASSWORD = 'Str0ng-dev-pass'; .\init.ps1 -n Acme -y
#>
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Console tool: all output is for the user at the terminal, never for the pipeline.')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingPlainTextForPassword', 'Password', Justification = 'Dev-only seed password; the flag mirrors init.sh --password and the value is written into appsettings.Development.json as plain text anyway.')]
[CmdletBinding(PositionalBinding = $false)]
param (
    [Alias('n')][string]$Name,
    [Alias('p')][string]$Port,
    [Alias('e')][string]$Email,
    [string]$Password,
    [switch]$Multitenancy,
    [Alias('y')][switch]$Yes,
    [switch]$DryRun,
    [switch]$NoMigration,
    [switch]$NoBuild,
    [switch]$NoCommit,
    [switch]$NoAspire,
    [switch]$KeepOnFailure,
    [Alias('h')][switch]$Help,
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$ExtraArgs
)

$ErrorActionPreference = 'Stop'
Set-Variable -Name PSNativeCommandUseErrorActionPreference -Value $false -Scope Script
Set-StrictMode -Version 2.0

# =============================================================================
# Shared data (same order as the spec, so it can be diffed against init.sh)
# =============================================================================

$script:DefaultPort = '13000'
$script:DefaultEmail = 'superuser@test.com'
$script:DefaultPassword = 'Superuser123!'
$script:PasswordEnvVar = 'NETROCK_INIT_PASSWORD'
$script:MaxNameLength = 32
$script:ReservedNames = @('Program', 'Result', 'Task', 'Guid', 'Options', 'Serilog')
$script:NodeMinMajor = 26

$script:PruneNames = @('.git', 'bin', 'obj', 'node_modules')
$script:SkipFileNames = @('init.sh', 'init.ps1')
$script:SkipExtensions = @('.png', '.jpg', '.jpeg', '.gif', '.ico', '.webp', '.woff', '.woff2', '.ttf', '.otf', '.pdf', '.zip')

$script:StepTitles = [ordered]@{
    baseline  = 'Creating a git baseline commit'
    identity  = 'Replacing template identity files'
    rename    = 'Renaming MyProject to {0}'
    configure = 'Configuring ports, slug and secrets'
    seed      = 'Seeding the dev superuser'
    tools     = 'Restoring .NET tools'
    restore   = 'Restoring packages'
    build     = 'Building the solution (Release)'
    migration = 'Creating the initial migration'
    tests     = 'Running the tests'
    verify    = 'Verifying the result'
    cleanup   = 'Removing template files'
    commit    = 'Committing'
}
$script:BuildTitleForMigration = 'Building the solution (Release, needed for the migration)'
$script:StepExitCodes = @{
    baseline = 11; identity = 5; rename = 5; configure = 5; seed = 5; tools = 6; restore = 6
    build = 7; migration = 8; tests = 9; verify = 10; cleanup = 5; commit = 11
}

# Removed by step 12 (section 10.1). Kind: file, dir or sessions (docs/sessions/2*.md).
# Mirrored by the template-identity job in .github/workflows/init-scripts.yml.
$script:CleanupItems = @(
    @{ Path = 'init.sh'; Kind = 'file'; Required = $true },
    @{ Path = 'init.ps1'; Kind = 'file'; Required = $true },
    @{ Path = '.init'; Kind = 'dir'; Required = $true },
    @{ Path = 'docs/initialization.md'; Kind = 'file'; Required = $false },
    @{ Path = 'docs/sessions'; Kind = 'sessions'; Required = $false },
    @{ Path = 'docs/sessions/assets'; Kind = 'dir'; Required = $false },
    @{ Path = '.claude/skills/init-verify'; Kind = 'dir'; Required = $false },
    @{ Path = '.github/workflows/claude.yml'; Kind = 'file'; Required = $false },
    @{ Path = '.github/workflows/claude-code-review.yml'; Kind = 'file'; Required = $false },
    @{ Path = '.github/workflows/init-scripts.yml'; Kind = 'file'; Required = $false }
)

$script:GnuFlagMap = @(
    @('--name', '-Name'), @('--port', '-Port'), @('--email', '-Email'), @('--password', '-Password'),
    @('--multitenancy', '-Multitenancy'),
    @('--yes', '-Yes'), @('--dry-run', '-DryRun'), @('--no-migration', '-NoMigration'),
    @('--no-build', '-NoBuild'), @('--no-commit', '-NoCommit'), @('--no-aspire', '-NoAspire'),
    @('--keep-on-failure', '-KeepOnFailure'), @('--help', '-Help')
)

# Same markers as the template-identity job in .github/workflows/init-scripts.yml.
$script:TemplateLinkMarkers = @('fpindej/netrock', 'discord.gg/', 'pindej.cz')
$script:DotnetEnvironment = @{ DOTNET_NOLOGO = '1'; MSBUILDDISABLENODEREUSE = '1'; DOTNET_CLI_USE_MSBUILD_SERVER = '0' }
$script:GitEnvironment = @{ GIT_TERMINAL_PROMPT = '0' }

$script:HelpText = @'
Usage: .\init.ps1 [options]

Turns the NETrock template into your own project: renames MyProject,
sets ports and secrets, seeds a dev superuser, builds, creates the initial
migration, runs the tests and commits the result. If a step fails, the
project is rolled back to exactly how it was before.

Options:
  -Name, -n <Name>      Project name in PascalCase, e.g. Acme (prompted if omitted)
  -Port, -p <port>      Base port 1024-65525 (default 13000); uses base to base+10:
                        frontend +0, Aspire dashboard +1, API +2, pgAdmin +3,
                        Postgres +4, RustFS +5, RustFS console +6,
                        MailPit SMTP +7, MailPit +8, Aspire OTLP +9,
                        Aspire resource service +10
  -Email, -e <email>    Dev superuser email (default superuser@test.com)
  -Password <pw>        Dev superuser password (default Superuser123!)
                        Prefer the NETROCK_INIT_PASSWORD environment variable
  -Multitenancy         Start with multiple workspaces (default: single workspace)
  -Yes, -y              No prompts: use flags and defaults (requires -Name)
  -DryRun               Check prerequisites and show the plan; change nothing
  -NoMigration          Do not create the initial database migration
  -NoBuild              Do not run the tests (the build still runs for the migration)
  -NoCommit             Leave the changes uncommitted
  -NoAspire             Do not offer to start the app at the end
  -KeepOnFailure        On failure, keep the half-initialized tree instead of rolling back
  -Help, -h             Show this help

Environment:
  NETROCK_INIT_PASSWORD Dev superuser password (-Password wins)
  NO_COLOR, CI          Plain output: no colors, no live timers

Exit codes:
  0 success, 1 internal error, 2 usage error, 3 preflight failed,
  4 aborted, 5 file changes failed, 6 restore failed, 7 build failed,
  8 migration failed, 9 tests failed, 10 placeholders remain,
  11 git commit failed, 130 interrupted

Examples:
  .\init.ps1
  .\init.ps1 -Name Acme -Yes
  .\init.ps1 -Name Acme -Port 14000 -DryRun
  .\init.ps1 -Name Acme -Port 14000 -Multitenancy -Yes
  $env:NETROCK_INIT_PASSWORD = 'Str0ng-dev-pass'; .\init.ps1 -n Acme -y
'@

# =============================================================================
# Run state
# =============================================================================

$script:RepoRoot = $PSScriptRoot
$script:OnWindows = ($env:OS -eq 'Windows_NT')
$script:ExitCode = $null
$script:Phase = 'preflight'
$script:ResultText = ''
$script:Fancy = $false
$script:Interactive = $false
$script:StdoutIsTerminal = $false
$script:UnicodeGlyphs = $false
$script:CrossCount = 0
$script:LogPath = ''
$script:LogBuffer = New-Object 'System.Collections.Generic.List[string]'
$script:EmptyStdinPath = ''
$script:LastLineWidth = 0
$script:CtrlCCapture = $false
$script:SavedTreatCtrlC = $false
$script:SignalEvent = $null
$script:SignalRegistrations = @()
$script:ChildProcess = $null
$script:StepFailure = $null
$script:StepWarnings = New-Object 'System.Collections.Generic.List[string]'
$script:CurrentStep = $null
$script:StepStart = Get-Date
$script:RunStart = Get-Date
$script:Steps = @()
$script:SkippedSteps = @()
$script:CompletedTitles = New-Object 'System.Collections.Generic.List[string]'
$script:DotnetRan = $false
$script:HasRepo = $false
$script:HasCommits = $false
$script:CreatedRepo = $false
$script:StartSha = ''
$script:Branch = ''
$script:BaselineShortSha = ''
$script:SeededFiles = New-Object 'System.Collections.Generic.List[string]'
$script:IgnoreGitDir = ''
$script:ScanFailed = $false
$script:Ps1DeleteWarning = ''
$script:StrictUtf8 = New-Object System.Text.UTF8Encoding($false, $true)
$script:Utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$script:Latin1 = [System.Text.Encoding]::GetEncoding(28591)
$script:AnsiPattern = [string][char]27 + '\[[0-9;?]*[ -/]*[@-~]'

# Effective inputs, filled in during parsing and preflight.
$script:ProjectName = ''
$script:LowerName = ''
$script:Slug = ''
$script:BasePort = 0
$script:SuperuserEmail = ''
$script:SuperuserPassword = ''
$script:PasswordSource = 'default'
$script:Workspaces = 'single'
$script:WorkspacesGiven = $false
$script:NameGiven = $false
$script:PortGiven = $false
$script:EmailGiven = $false
$script:Opt = @{
    Yes = [bool]$Yes; DryRun = [bool]$DryRun; NoMigration = [bool]$NoMigration; NoBuild = [bool]$NoBuild
    NoCommit = [bool]$NoCommit; NoAspire = [bool]$NoAspire; KeepOnFailure = [bool]$KeepOnFailure
}

# =============================================================================
# Exit handling
# =============================================================================

# Every planned exit goes through here: it records the code and unwinds to the single
# exit at the bottom of the script, so the finally block can tell a planned exit from
# an interrupt (no code recorded).
function Exit-Init {
    param([int]$Code)
    $script:ExitCode = $Code
    $ex = New-Object System.Exception('netrock-init-exit')
    $ex.Data['NetrockInitExit'] = $Code
    throw $ex
}

function Test-ExitSignal {
    param($ErrorRecord)
    if ($null -eq $ErrorRecord) { return $false }
    $ex = $ErrorRecord.Exception
    while ($null -ne $ex) {
        if ($ex.Data.Contains('NetrockInitExit')) { return $true }
        $ex = $ex.InnerException
    }
    return $false
}

# =============================================================================
# Output
# =============================================================================

function Get-Glyph {
    param([string]$Kind)
    if ($script:UnicodeGlyphs) {
        switch ($Kind) {
            'ok' { return [string][char]0x2713 }
            'cross' { return [string][char]0x2717 }
            default { return [string][char]0x26A0 }
        }
    }
    switch ($Kind) {
        'ok' { return '+' }
        'cross' { return 'x' }
        default { return '!' }
    }
}

function Get-GlyphColor {
    param([string]$Kind)
    switch ($Kind) {
        'ok' { return 'Green' }
        'cross' { return 'Red' }
        default { return 'Yellow' }
    }
}

function Write-Text {
    param([string]$Text = '', [string]$Color = '')
    if ($script:Fancy -and $Color) { Write-Host $Text -ForegroundColor $Color }
    else { Write-Host $Text }
}

function Write-Heading {
    param([string]$Text)
    Write-Text $Text 'White'
}

function Write-Hint {
    param([string]$Text)
    Write-Text ('      ' + $Text) 'DarkGray'
    Write-InitLog ('      ' + $Text)
}

# Prints "<prefix><glyph> <text>" with the glyph colored in fancy mode.
function Write-GlyphLine {
    param([string]$Kind, [string]$Text, [string]$Prefix = '')
    $glyph = Get-Glyph $Kind
    if ($script:Fancy) {
        Write-Host -NoNewline $Prefix
        Write-Host -NoNewline $glyph -ForegroundColor (Get-GlyphColor $Kind)
        Write-Host (' ' + $Text)
    }
    else {
        Write-Host ($Prefix + $glyph + ' ' + $Text)
    }
}

# A preflight row; crosses are counted for the summary line.
function Write-Row {
    param([string]$Kind, [string]$Text, [string[]]$Hints = @(), [string]$LogText = '')
    Write-GlyphLine -Kind $Kind -Text $Text -Prefix '  '
    if ($LogText) { Write-InitLog ('  ' + (Get-Glyph $Kind) + ' ' + $LogText) }
    else { Write-InitLog ('  ' + (Get-Glyph $Kind) + ' ' + $Text) }
    foreach ($h in $Hints) { Write-Hint $h }
    if ($Kind -eq 'cross') { $script:CrossCount++ }
}

function Format-Duration {
    param([double]$Seconds)
    $s = [int][Math]::Floor($Seconds)
    if ($s -lt 60) { return ('{0}s' -f $s) }
    return ('{0}m {1}s' -f [int][Math]::Floor($s / 60), ($s % 60))
}

function Format-Clock {
    param([double]$Seconds)
    $s = [int][Math]::Floor($Seconds)
    return ('{0}:{1:00}' -f [int][Math]::Floor($s / 60), ($s % 60))
}

# Redraws the current step line in place (fancy mode only).
function Write-LiveLine {
    param([string]$Text)
    $pad = ''
    if ($script:LastLineWidth -gt $Text.Length) { $pad = ' ' * ($script:LastLineWidth - $Text.Length) }
    Write-Host -NoNewline ("`r" + $Text + $pad)
    $script:LastLineWidth = $Text.Length
}

# Wraps a comma-separated list under a 14-column label.
function Write-LabelList {
    param([string]$Label, [string[]]$Items)
    $indent = ' ' * 14
    $line = '  ' + $Label.PadRight(12)
    $first = $true
    for ($i = 0; $i -lt $Items.Count; $i++) {
        $item = $Items[$i]
        if ($i -lt $Items.Count - 1) { $item += ',' }
        if ($first) { $line += $item; $first = $false; continue }
        if (($line.Length + 1 + $Items[$i].Length) -gt 100) {
            Write-Host $line
            $line = $indent + $item
        }
        else {
            $line += ' ' + $item
        }
    }
    Write-Host $line
}

# =============================================================================
# Log
# =============================================================================

function Write-InitLog {
    param([string]$Text)
    if ($script:LogPath) {
        try { [System.IO.File]::AppendAllText($script:LogPath, $Text + "`n", $script:Utf8NoBom) }
        catch { $null = $_ }
    }
    elseif ($script:Phase -eq 'preflight') {
        $script:LogBuffer.Add($Text)
    }
}

function Get-Timestamp {
    return (Get-Date).ToString('yyyy-MM-ddTHH:mm:sszzz')
}

function Get-LogCandidatePath {
    $dir = [System.IO.Path]::GetTempPath()
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $path = [System.IO.Path]::Combine($dir, "netrock-init-$stamp.log")
    if ([System.IO.File]::Exists($path)) { $path = [System.IO.Path]::Combine($dir, "netrock-init-$stamp-$PID.log") }
    return $path
}

function Initialize-Log {
    param([string]$Path)
    $dir = [System.IO.Path]::GetDirectoryName($Path)
    try {
        if ([System.IO.File]::Exists($Path)) {
            $Path = [System.IO.Path]::Combine($dir, [System.IO.Path]::GetFileNameWithoutExtension($Path) + "-$PID.log")
        }
        $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write)
        $fs.Dispose()
    }
    catch {
        Write-Host ('Cannot create the log file in {0}: {1}' -f $dir, $_.Exception.Message)
        Exit-Init 1
    }
    # Best effort: only the current user may read the log.
    if ($script:OnWindows) {
        try {
            $sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
            $null = Invoke-Probe -Command 'icacls' -Arguments ('"{0}" /inheritance:r /grant:r "*{1}:F"' -f $Path, $sid) -TimeoutMs 15000
        }
        catch { $null = $_ }
    }
    else {
        try { $null = Invoke-Probe -Command 'chmod' -Arguments ('600 "{0}"' -f $Path) -TimeoutMs 15000 }
        catch { $null = $_ }
    }
    $script:LogPath = $Path

    $osText = [System.Environment]::OSVersion.VersionString
    try { $osText = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription } catch { $null = $_ }
    $edition = 'Desktop'
    if ($PSVersionTable.ContainsKey('PSEdition')) { $edition = [string]$PSVersionTable.PSEdition }
    $gitText = 'no repository'
    if ($script:HasCommits) { $gitText = '{0} on {1}' -f $script:StartSha, (Get-BranchText) }
    elseif ($script:HasRepo) { $gitText = 'repository without commits' }

    Write-InitLog 'NETrock init log'
    Write-InitLog ('script:     init.ps1')
    Write-InitLog ('started:    ' + (Get-Timestamp))
    Write-InitLog ('os:         ' + $osText)
    Write-InitLog ('shell:      PowerShell {0} ({1})' -f $PSVersionTable.PSVersion.ToString(), $edition)
    Write-InitLog ('folder:     ' + $script:RepoRoot)
    Write-InitLog ('git:        ' + $gitText)
    Write-InitLog ''
    Write-InitLog 'options:'
    Write-InitLog ('  name:     ' + $script:ProjectName)
    Write-InitLog ('  slug:     ' + $script:Slug)
    Write-InitLog ('  ports:    ' + (Get-PortSummary))
    Write-InitLog '  email:    (redacted)'
    if ($script:SuperuserPassword -ceq $script:DefaultPassword) { Write-InitLog '  password: default' }
    else { Write-InitLog '  password: custom (redacted)' }
    Write-InitLog ('  workspaces: ' + $script:Workspaces)
    foreach ($k in @('Yes', 'DryRun', 'NoMigration', 'NoBuild', 'NoCommit', 'NoAspire', 'KeepOnFailure')) {
        Write-InitLog ('  -{0}: {1}' -f $k, $script:Opt[$k])
    }
    Write-InitLog ''
    Write-InitLog 'preflight:'
    foreach ($line in $script:LogBuffer) { Write-InitLog $line }
    $script:LogBuffer.Clear()
    Write-InitLog ''
}

# =============================================================================
# Validation (section 4)
# =============================================================================

function Get-NameError {
    param([string]$Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return 'Project name is required.' }
    if (-not ($Value -cmatch '^[A-Z][A-Za-z0-9]*\z')) {
        return 'Project name must start with an uppercase letter and contain only letters and digits (PascalCase), e.g. Acme or InvoiceHub.'
    }
    if ($Value.Length -gt $script:MaxNameLength) { return 'Project name must be at most 32 characters.' }
    if (($Value.ToLowerInvariant() -ceq 'myproject') -and ($Value -cne 'MyProject')) {
        return ('Project name {0} differs from MyProject only by letter case, which breaks renames on case-insensitive file systems. Pick a different name.' -f $Value)
    }
    if ($script:ReservedNames -ccontains $Value) {
        return ('Project name {0} clashes with a type the code uses and would not compile. Pick a different name, e.g. {0}App.' -f $Value)
    }
    return $null
}

function Get-PortError {
    param([string]$Value)
    if (-not ($Value -cmatch '^[1-9][0-9]*\z')) { return 'Base port must be a whole number without leading zeros, e.g. 13000.' }
    $n = [long]0
    if ($Value.Length -gt 6 -or -not [long]::TryParse($Value, [ref]$n) -or $n -lt 1024 -or $n -gt 65525) {
        return 'Base port must be between 1024 and 65525 (the stack uses the base port up to base + 10).'
    }
    return $null
}

function Get-EmailError {
    param([string]$Value)
    if (-not ($Value -cmatch '^[A-Za-z0-9._+-]+@[A-Za-z0-9._+-]+\z')) {
        return 'Superuser email must look like name@example.com and use only letters, digits and . _ + - (it is also the login username).'
    }
    if ($Value.Length -gt 255) { return 'Superuser email must be at most 255 characters.' }
    return $null
}

function Get-PasswordError {
    param([string]$Value)
    if ($Value -cmatch '[\x00-\x1F\x7F]') { return 'Superuser password must not contain control characters such as tabs or line breaks.' }
    if ($Value.Length -lt 6 -or $Value.Length -gt 255) { return 'Superuser password must be 6 to 255 characters long.' }
    if (-not (($Value -cmatch '[a-z]') -and ($Value -cmatch '[A-Z]') -and ($Value -cmatch '[0-9]'))) {
        return 'Superuser password needs at least one lowercase letter, one uppercase letter and one digit.'
    }
    return $null
}

function Get-Slug {
    param([string]$Value)
    return ([regex]::Replace($Value, '([a-z])([A-Z])', '$1-$2')).ToLowerInvariant()
}

function ConvertTo-JsonStringContent {
    param([string]$Value)
    return $Value.Replace('\', '\\').Replace('"', '\"')
}

function Write-UsageError {
    param([string[]]$Lines)
    foreach ($l in $Lines) { Write-Host $l }
    Exit-Init 2
}

# =============================================================================
# Paths and file system helpers
# =============================================================================

function Get-FullPath {
    param([string]$Rel)
    if (-not $Rel) { return $script:RepoRoot }
    return [System.IO.Path]::Combine($script:RepoRoot, $Rel.Replace('/', [string][System.IO.Path]::DirectorySeparatorChar))
}

function Test-RepoFile {
    param([string]$Rel)
    return [System.IO.File]::Exists((Get-FullPath $Rel))
}

function Test-RepoDir {
    param([string]$Rel)
    return [System.IO.Directory]::Exists((Get-FullPath $Rel))
}

function Test-SamePath {
    param([string]$A, [string]$B)
    $sep = [System.IO.Path]::DirectorySeparatorChar
    $x = [System.IO.Path]::GetFullPath($A).TrimEnd($sep)
    $y = [System.IO.Path]::GetFullPath($B).TrimEnd($sep)
    if ($script:OnWindows) { return [string]::Equals($x, $y, [System.StringComparison]::OrdinalIgnoreCase) }
    return [string]::Equals($x, $y, [System.StringComparison]::Ordinal)
}

function Test-ContainsOrdinal {
    param([string]$Text, [string]$Token)
    return ($Text.IndexOf($Token, [System.StringComparison]::Ordinal) -ge 0)
}

# Files in scope for the content scan and the rename plan (3.6 / 9.1). Inside a repository
# only files git does not ignore are in scope (git ls-files), so init never edits or renames
# ignored files such as .env.local or IDE folders, and a rollback restores everything it
# touched. Without a repository yet (a ZIP copy before step 1) the same .gitignore rules
# apply through an empty scratch git directory in the temp folder, so the plan matches what
# the steps do after step 1. Skips .git, bin, obj and node_modules anywhere, the root .init
# and anything that is not a regular file (links, reparse points). Dirs are the folders of
# the listed files. Returns repo-relative paths with '/' separators; Failed is set when git
# could not list the files (the lists are then empty).
function Get-RepoTree {
    $files = New-Object 'System.Collections.Generic.List[string]'
    $dirs = New-Object 'System.Collections.Generic.List[string]'
    $tree = @{ Files = $files; Dirs = $dirs; Failed = $true }
    $gitArgs = ''
    if (-not $script:HasRepo) {
        if (Test-Path -LiteralPath (Get-FullPath '.git')) { return $tree }
        if (-not $script:IgnoreGitDir -or -not [System.IO.Directory]::Exists($script:IgnoreGitDir)) {
            $script:IgnoreGitDir = ''
            $dir = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), ('netrock-init-scan.' + [System.IO.Path]::GetRandomFileName()))
            if ($dir.Contains('"')) { return $tree }
            try { $null = [System.IO.Directory]::CreateDirectory($dir) } catch { Write-InitLog ('could not create ' + $dir + ': ' + $_.Exception.Message); return $tree }
            $script:IgnoreGitDir = $dir
            $init = Invoke-Git ('init -q --bare "{0}"' -f $dir)
            if ($init.Code -ne 0) {
                if ($init.Err) { Write-InitLog $init.Err.TrimEnd() }
                return $tree
            }
        }
        $gitArgs = '--git-dir="{0}" --work-tree=. ' -f $script:IgnoreGitDir
    }
    $r = Invoke-Probe -Command 'git' -Arguments ($gitArgs + 'ls-files -z --cached --others --exclude-standard') -Environment $script:GitEnvironment -TimeoutMs 120000 -StdoutEncoding $script:Utf8NoBom
    if ($r.Code -ne 0) {
        Write-InitLog ('git ls-files failed (exit {0})' -f $r.Code)
        if ($r.Err) { Write-InitLog $r.Err.TrimEnd() }
        return $tree
    }
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
    foreach ($p in $r.Out.Split([char]0)) {
        if (-not $p) { continue }
        $rel = $p
        if ($rel.StartsWith('./', [System.StringComparison]::Ordinal)) { $rel = $rel.Substring(2) }
        if ($rel -ceq '.init' -or $rel.StartsWith('.init/', [System.StringComparison]::Ordinal)) { continue }
        $segments = $rel.Split('/')
        $pruned = $false
        foreach ($seg in $segments) { if ($script:PruneNames -ccontains $seg) { $pruned = $true; break } }
        if ($pruned) { continue }
        $info = New-Object System.IO.FileInfo((Get-FullPath $rel))
        if (-not $info.Exists) { continue }
        if (($info.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
        $files.Add($rel)
        $parent = Get-ParentRel $rel
        while ($parent -and $seen.Add($parent)) {
            $dirs.Add($parent)
            $parent = Get-ParentRel $parent
        }
    }
    $tree.Failed = $false
    return $tree
}

function Get-BaseName {
    param([string]$Rel)
    $i = $Rel.LastIndexOf('/')
    if ($i -lt 0) { return $Rel }
    return $Rel.Substring($i + 1)
}

function Get-ParentRel {
    param([string]$Rel)
    $i = $Rel.LastIndexOf('/')
    if ($i -lt 0) { return '' }
    return $Rel.Substring(0, $i)
}

# Files of the content scan (9.1): text files only, init scripts and binary extensions skipped.
# Returns the files whose bytes contain any of the tokens (ordinal, byte-level match). Sets
# $script:ScanFailed when the files could not be listed or a file could not be read (the
# details go to the log), so a step never treats an unreadable file as having no tokens.
function Find-TokenFile {
    param([string[]]$Tokens, $Tree = $null)
    if ($null -eq $Tree) { $Tree = Get-RepoTree }
    $script:ScanFailed = [bool]$Tree.Failed
    $hits = New-Object 'System.Collections.Generic.List[string]'
    foreach ($rel in $Tree.Files) {
        $base = Get-BaseName $rel
        if ($script:SkipFileNames -ccontains $base) { continue }
        $ext = [System.IO.Path]::GetExtension($base).ToLowerInvariant()
        if ($script:SkipExtensions -ccontains $ext) { continue }
        $full = Get-FullPath $rel
        $bytes = $null
        try { $bytes = [System.IO.File]::ReadAllBytes($full) }
        catch {
            $script:ScanFailed = $true
            Write-InitLog ('cannot read {0}: {1}' -f $rel, $_.Exception.Message)
            continue
        }
        $probe = [Math]::Min($bytes.Length, 8192)
        if ($probe -gt 0 -and ([Array]::IndexOf($bytes, [byte]0, 0, $probe) -ge 0)) { continue }
        $text = $script:Latin1.GetString($bytes)
        foreach ($t in $Tokens) {
            if (Test-ContainsOrdinal $text $t) { $hits.Add($rel); break }
        }
    }
    return , $hits
}

# Reads a project file for rewriting: keeps the BOM flag, strict UTF-8 decode.
function Read-ProjectText {
    param([string]$Full)
    $bytes = [System.IO.File]::ReadAllBytes($Full)
    $bom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
    $offset = 0
    if ($bom) { $offset = 3 }
    $text = $script:StrictUtf8.GetString($bytes, $offset, $bytes.Length - $offset)
    return @{ Bom = $bom; Text = $text }
}

function Write-ProjectText {
    param([string]$Full, [bool]$Bom, [string]$Text)
    $body = $script:Utf8NoBom.GetBytes($Text)
    if ($Bom) {
        $all = New-Object byte[] ($body.Length + 3)
        $all[0] = 0xEF; $all[1] = 0xBB; $all[2] = 0xBF
        [Array]::Copy($body, 0, $all, 3, $body.Length)
        $body = $all
    }
    [System.IO.File]::WriteAllBytes($Full, $body)
}

# Applies ordered literal replacements to every listed file; only changed files are
# written. Returns the problems (path: error).
function Edit-ProjectFile {
    param($Files, [object[]]$Pairs, [string]$LogSuffix = '', $Edited = $null, [string[]]$DropLineTokens = @())
    $problems = New-Object 'System.Collections.Generic.List[string]'
    foreach ($rel in $Files) {
        $full = Get-FullPath $rel
        $doc = $null
        try { $doc = Read-ProjectText $full }
        catch [System.Text.DecoderFallbackException] { $problems.Add("${rel}: not valid UTF-8, cannot rewrite safely"); continue }
        catch { $problems.Add(('{0}: {1}' -f $rel, $_.Exception.Message)); continue }
        $text = $doc.Text
        # Removes each whole line holding the token with its line ending, as sed's d does.
        foreach ($token in $DropLineTokens) { $text = [regex]::Replace($text, '(?m)^[^\r\n]*' + [regex]::Escape($token) + '[^\r\n]*(\r?\n|\z)', '') }
        foreach ($pair in $Pairs) { $text = $text.Replace([string]$pair[0], [string]$pair[1]) }
        if ([string]::Equals($text, $doc.Text, [System.StringComparison]::Ordinal)) { continue }
        try {
            Write-ProjectText -Full $full -Bom $doc.Bom -Text $text
            Write-InitLog ('edit {0}{1}' -f $rel, $LogSuffix)
            if ($null -ne $Edited) { $Edited.Add($rel) }
        }
        catch { $problems.Add(('{0}: {1}' -f $rel, $_.Exception.Message)) }
    }
    return , $problems
}

# Rename plan (3.6): deepest first, ordinal ties; targets keep the old parent path.
function Get-RenamePlan {
    param($Tree = $null)
    if ($null -eq $Tree) { $Tree = Get-RepoTree }
    $list = New-Object 'System.Collections.Generic.List[object]'
    $all = New-Object 'System.Collections.Generic.List[object]'
    foreach ($f in $Tree.Files) { $all.Add(@{ Rel = $f; IsDir = $false }) }
    foreach ($d in $Tree.Dirs) { $all.Add(@{ Rel = $d; IsDir = $true }) }
    foreach ($e in $all) {
        $base = Get-BaseName $e.Rel
        if ($script:SkipFileNames -ccontains $base) { continue }
        if (-not ((Test-ContainsOrdinal $base 'MyProject') -or (Test-ContainsOrdinal $base 'myproject'))) { continue }
        $newBase = $base.Replace('myproject', $script:LowerName).Replace('MyProject', $script:ProjectName)
        $parent = Get-ParentRel $e.Rel
        $target = $newBase
        if ($parent) { $target = $parent + '/' + $newBase }
        $depth = $e.Rel.Split('/').Length
        $list.Add([pscustomobject]@{ Old = $e.Rel; New = $target; IsDir = $e.IsDir; Depth = $depth })
    }
    $list.Sort([System.Comparison[object]] {
            param($a, $b)
            if ($a.Depth -ne $b.Depth) { return ($b.Depth - $a.Depth) }
            return [string]::CompareOrdinal($a.Old, $b.Old)
        })
    return , $list
}

function Test-CleanupPath {
    param([string]$Rel)
    foreach ($item in $script:CleanupItems) {
        $p = $item.Path
        switch ($item.Kind) {
            'file' { if ($Rel -ceq $p) { return $true } }
            'dir' { if ($Rel -ceq $p -or $Rel.StartsWith($p + '/', [System.StringComparison]::Ordinal)) { return $true } }
            'sessions' {
                if ($Rel.StartsWith($p + '/', [System.StringComparison]::Ordinal)) {
                    $rest = $Rel.Substring($p.Length + 1)
                    if ($rest.IndexOf('/') -lt 0 -and $rest.StartsWith('2', [System.StringComparison]::Ordinal) -and $rest.EndsWith('.md', [System.StringComparison]::Ordinal)) { return $true }
                }
            }
        }
    }
    return $false
}

function Get-SessionDoc {
    $result = New-Object 'System.Collections.Generic.List[string]'
    $dir = Get-FullPath 'docs/sessions'
    if (-not [System.IO.Directory]::Exists($dir)) { return , $result }
    $names = New-Object 'System.Collections.Generic.List[string]'
    foreach ($f in (New-Object System.IO.DirectoryInfo($dir)).GetFiles()) {
        if ($f.Name.StartsWith('2', [System.StringComparison]::Ordinal) -and $f.Name.EndsWith('.md', [System.StringComparison]::Ordinal)) { $names.Add($f.Name) }
    }
    $arr = $names.ToArray()
    [Array]::Sort($arr, [System.StringComparer]::Ordinal)
    foreach ($n in $arr) { $result.Add('docs/sessions/' + $n) }
    return , $result
}

function Get-OverlayFile {
    $result = New-Object 'System.Collections.Generic.List[string]'
    $root = Get-FullPath '.init/overlay'
    if (-not [System.IO.Directory]::Exists($root)) { return , $result }
    $stack = New-Object 'System.Collections.Generic.Stack[string]'
    $stack.Push('')
    $found = New-Object 'System.Collections.Generic.List[string]'
    while ($stack.Count -gt 0) {
        $rel = $stack.Pop()
        $full = $root
        if ($rel) { $full = [System.IO.Path]::Combine($root, $rel.Replace('/', [string][System.IO.Path]::DirectorySeparatorChar)) }
        foreach ($entry in (New-Object System.IO.DirectoryInfo($full)).GetFileSystemInfos()) {
            $childRel = $entry.Name
            if ($rel) { $childRel = $rel + '/' + $entry.Name }
            if ($entry -is [System.IO.DirectoryInfo]) {
                if (($entry.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -eq 0) { $stack.Push($childRel) }
            }
            else { $found.Add($childRel) }
        }
    }
    $arr = $found.ToArray()
    [Array]::Sort($arr, [System.StringComparer]::Ordinal)
    foreach ($a in $arr) { $result.Add($a) }
    return , $result
}

# A .init/remove.txt entry must be relative, without '..' segments, and resolve
# to a path strictly inside the project folder (same refusal as init.sh).
function Test-InsideProjectPath {
    param([string]$Rel)
    $p = $Rel.Replace('\', '/')
    if ($p.StartsWith('/', [System.StringComparison]::Ordinal) -or $p -match '^[A-Za-z]:' -or [System.IO.Path]::IsPathRooted($Rel)) { return $false }
    if (@($p -split '/') -contains '..') { return $false }
    $sep = [string][System.IO.Path]::DirectorySeparatorChar
    $root = $script:RepoRoot.TrimEnd([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar) + $sep
    $full = [System.IO.Path]::GetFullPath((Get-FullPath $Rel))
    $comparison = [System.StringComparison]::Ordinal
    if ($script:OnWindows) { $comparison = [System.StringComparison]::OrdinalIgnoreCase }
    return $full.StartsWith($root, $comparison)
}

function Get-RemoveList {
    $result = New-Object 'System.Collections.Generic.List[string]'
    $path = Get-FullPath '.init/remove.txt'
    if (-not [System.IO.File]::Exists($path)) { return , $result }
    $text = [System.IO.File]::ReadAllText($path)
    foreach ($line in ($text -split "`n")) {
        # Same rule as init.sh: only the CR is stripped, so a path keeps its spaces and
        # a comment starts in column 1; whitespace-only lines count as blank.
        $l = $line.TrimEnd("`r")
        if ([string]::IsNullOrWhiteSpace($l) -or $l.StartsWith('#', [System.StringComparison]::Ordinal)) { continue }
        $result.Add($l)
    }
    return , $result
}

# Display list for "Clean up": existing optional items, required items always.
function Get-CleanupDisplay {
    $items = New-Object 'System.Collections.Generic.List[string]'
    foreach ($item in $script:CleanupItems) {
        switch ($item.Kind) {
            'file' { if ($item.Required -or (Test-RepoFile $item.Path)) { $items.Add($item.Path) } }
            'dir' { if ($item.Required -or (Test-RepoDir $item.Path)) { $items.Add($item.Path + '/') } }
            'sessions' {
                $docs = Get-SessionDoc
                if ($script:Opt.DryRun) { foreach ($f in $docs) { $items.Add($f) } }
                elseif ($docs.Count -gt 0) { $items.Add(('{0}/2*.md ({1} files)' -f $item.Path, $docs.Count)) }
            }
        }
    }
    return , $items
}

# =============================================================================
# External commands
# =============================================================================

function Resolve-Exe {
    param([string]$Command)
    $cmd = Get-Command -Name $Command -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $cmd) { return $null }
    $src = [string]$cmd.Source
    if (-not $src) { $src = [string]$cmd.Path }
    $ext = [System.IO.Path]::GetExtension($src).ToLowerInvariant()
    if ($ext -eq '.cmd' -or $ext -eq '.bat') {
        $shell = $env:ComSpec
        if (-not $shell) { $shell = 'cmd.exe' }
        return @{ File = $shell; Prefix = "/d /c $Command " }
    }
    return @{ File = $src; Prefix = '' }
}

function Invoke-ProcessTreeKill {
    param($Process)
    if ($null -eq $Process) { return }
    try { if ($Process.HasExited) { return } } catch { return }
    if ($script:OnWindows) {
        try { $null = Invoke-Probe -Command 'taskkill' -Arguments ('/PID {0} /T /F' -f $Process.Id) -TimeoutMs 15000 } catch { $null = $_ }
    }
    else {
        try { $Process.Kill($true) }
        catch {
            try { $Process.Kill() } catch { $null = $_ }
        }
    }
    try { $null = $Process.WaitForExit(10000) } catch { $null = $_ }
}

# Read-only probe: in-memory capture, empty stdin, optional timeout. Used for the
# preflight checks and for git bookkeeping; never writes a file.
function Invoke-Probe {
    param([string]$Command, [string]$Arguments, [string]$WorkingDirectory = '', [hashtable]$Environment = $null, [int]$TimeoutMs = 60000, [System.Text.Encoding]$StdoutEncoding = $null)
    $result = @{ Code = -1; Out = ''; Err = ''; Missing = $false; TimedOut = $false }
    $exe = Resolve-Exe $Command
    if ($null -eq $exe) { $result.Missing = $true; return $result }
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exe.File
    $psi.Arguments = $exe.Prefix + $Arguments
    if ($WorkingDirectory) { $psi.WorkingDirectory = $WorkingDirectory } else { $psi.WorkingDirectory = $script:RepoRoot }
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    if ($null -ne $StdoutEncoding) { $psi.StandardOutputEncoding = $StdoutEncoding }
    if ($null -ne $Environment) {
        foreach ($k in $Environment.Keys) { $psi.EnvironmentVariables[[string]$k] = [string]$Environment[$k] }
    }
    $p = $null
    try {
        $p = [System.Diagnostics.Process]::Start($psi)
        try { $p.StandardInput.Close() } catch { $null = $_ }
        $outTask = $p.StandardOutput.ReadToEndAsync()
        $errTask = $p.StandardError.ReadToEndAsync()
        if (-not $p.WaitForExit($TimeoutMs)) {
            Invoke-ProcessTreeKill $p
            $result.TimedOut = $true
            return $result
        }
        if ($outTask.Wait(5000)) { $result.Out = [string]$outTask.Result }
        if ($errTask.Wait(5000)) { $result.Err = [string]$errTask.Result }
        $result.Code = $p.ExitCode
    }
    catch {
        $result.Err = $_.Exception.Message
    }
    finally {
        if ($null -ne $p) { $p.Dispose() }
    }
    return $result
}

function Invoke-Git {
    param([string]$Arguments)
    return Invoke-Probe -Command 'git' -Arguments $Arguments -Environment $script:GitEnvironment
}

# Git bookkeeping that belongs in the log (rollback).
function Invoke-LoggedGit {
    param([string]$Arguments)
    Write-InitLog ('$ git ' + $Arguments)
    $r = Invoke-Git $Arguments
    if ($r.Out) { Write-InitLog $r.Out.TrimEnd() }
    if ($r.Err) { Write-InitLog ('--- stderr ---' + "`n" + $r.Err.TrimEnd()) }
    Write-InitLog ('<== exit {0}' -f $r.Code)
    return $r
}

function Get-FirstLine {
    param([string]$Text)
    if (-not $Text) { return '' }
    foreach ($l in ($Text -split "`n")) {
        $t = $l.Trim()
        if ($t) { return $t }
    }
    return ''
}

function Get-LastLine {
    param([string]$Text)
    if (-not $Text) { return '' }
    $lines = @($Text -split "`n")
    for ($i = $lines.Count - 1; $i -ge 0; $i--) {
        $t = $lines[$i].Trim()
        if ($t) { return $t }
    }
    return ''
}

# Ctrl+C arrives as a key while TreatControlCAsInput is on (Windows console first).
function Test-CtrlC {
    if ($null -ne $script:SignalEvent -and $script:SignalEvent.IsSet) {
        $script:SignalEvent.Reset()
        return $true
    }
    if (-not $script:CtrlCCapture) { return $false }
    try {
        while ([Console]::KeyAvailable) {
            $key = [Console]::ReadKey($true)
            if (($key.Key -eq [ConsoleKey]::C) -and (($key.Modifiers -band [ConsoleModifiers]::Control) -ne 0)) { return $true }
        }
    }
    catch {
        Disable-CtrlCCapture
    }
    return $false
}

function Enable-CtrlCCapture {
    if ($script:CtrlCCapture) { return }
    try {
        if ([Console]::IsInputRedirected) { return }
        $script:SavedTreatCtrlC = [Console]::TreatControlCAsInput
        [Console]::TreatControlCAsInput = $true
        $script:CtrlCCapture = $true
    }
    catch { $script:CtrlCCapture = $false }
}

# Spec 7.3: SIGTERM and SIGHUP are interrupts too (PowerShell 7 on macOS/Linux).
# The handler only cancels the default termination and sets a flag; Test-CtrlC
# reports it, so the normal interrupt path (kill child, rollback, exit 130) runs.
# Registered only while execution runs, so the process stays killable otherwise.
function Enable-SignalCapture {
    if ($script:SignalRegistrations.Count -gt 0) { return }
    try {
        if ($PSVersionTable.PSVersion.Major -lt 7) { return }
        if ([System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([System.Runtime.InteropServices.OSPlatform]::Windows)) { return }
        $regType = 'System.Runtime.InteropServices.PosixSignalRegistration' -as [type]
        $ctxType = 'System.Runtime.InteropServices.PosixSignalContext' -as [type]
        if ($null -eq $regType -or $null -eq $ctxType) { return }
        # A compiled expression, not a scriptblock: the handler runs on a thread with no runspace.
        $ev = New-Object System.Threading.ManualResetEventSlim($false)
        $expr = [System.Linq.Expressions.Expression]
        $ctx = $expr::Parameter($ctxType, 'ctx')
        $body = $expr::Block($expr::Assign($expr::Property($ctx, 'Cancel'), $expr::Constant($true)), $expr::Call($expr::Constant($ev), 'Set', [Type[]]@()))
        $handler = $expr::Lambda([Action[System.Runtime.InteropServices.PosixSignalContext]], $body, $ctx).Compile()
        $regs = @()
        foreach ($sig in @([System.Runtime.InteropServices.PosixSignal]::SIGTERM, [System.Runtime.InteropServices.PosixSignal]::SIGHUP)) {
            $regs += $regType::Create($sig, $handler)
        }
        $script:SignalEvent = $ev
        $script:SignalRegistrations = $regs
    }
    catch {
        Write-InitLog ('signal handlers not registered: ' + $_.Exception.Message)
        Disable-SignalCapture
    }
}

function Disable-SignalCapture {
    foreach ($r in $script:SignalRegistrations) {
        try { $r.Dispose() } catch { $null = $_ }
    }
    $script:SignalRegistrations = @()
    $script:SignalEvent = $null
}

function Disable-CtrlCCapture {
    if (-not $script:CtrlCCapture) { return }
    $script:CtrlCCapture = $false
    try { [Console]::TreatControlCAsInput = $script:SavedTreatCtrlC } catch { $null = $_ }
}

function Get-CaptureTail {
    param([string[]]$Paths)
    $lines = New-Object 'System.Collections.Generic.List[string]'
    foreach ($path in $Paths) {
        if (-not [System.IO.File]::Exists($path)) { continue }
        $text = [System.IO.File]::ReadAllText($path)
        if (-not $text) { continue }
        foreach ($l in ($text -split "`n")) {
            $lines.Add(([regex]::Replace($l, $script:AnsiPattern, '')).TrimEnd("`r"))
        }
        while ($lines.Count -gt 0 -and $lines[$lines.Count - 1] -eq '') { $lines.RemoveAt($lines.Count - 1) }
    }
    $start = [Math]::Max(0, $lines.Count - 30)
    $tail = New-Object 'System.Collections.Generic.List[string]'
    for ($i = $start; $i -lt $lines.Count; $i++) { $tail.Add($lines[$i]) }
    return , $tail
}

# The command runner (section 7.1): Start-Process with output redirected to files in the
# log folder, empty stdin, a live timer, Ctrl+C polling and an optional timeout.
function Invoke-StepCommand {
    param([string]$Command, [string]$Arguments, [hashtable]$Environment, [string]$Label = '', [int]$TimeoutSeconds = 0)
    $display = $Command + ' ' + $Arguments
    $result = @{ Code = 0; Tail = (New-Object 'System.Collections.Generic.List[string]'); Command = $display; Interrupted = $false; TimedOut = $false }
    if (-not $Label -and $null -ne $script:CurrentStep) { $Label = '[{0}/{1}] {2}' -f $script:CurrentStep.Index, $script:Steps.Count, $script:CurrentStep.Title }
    Write-InitLog ('==> ' + $Label)
    Write-InitLog ('$ ' + $display)
    Write-InitLog ('(cwd: {0})' -f $script:RepoRoot)
    Write-InitLog (Get-Timestamp)

    $exe = Resolve-Exe $Command
    if ($null -eq $exe) {
        $result.Code = 127
        $result.Tail.Add(('{0}: command not found' -f $Command))
        Write-InitLog ('{0}: command not found' -f $Command)
        Write-InitLog '<== exit 127 after 0s'
        return $result
    }
    if ($Command -eq 'dotnet') { $script:DotnetRan = $true }

    $tempDir = [System.IO.Path]::GetDirectoryName($script:LogPath)
    $id = [guid]::NewGuid().ToString('N').Substring(0, 12)
    $outPath = [System.IO.Path]::Combine($tempDir, "netrock-init-$id.out")
    $errPath = [System.IO.Path]::Combine($tempDir, "netrock-init-$id.err")
    $saved = @{}
    foreach ($k in $Environment.Keys) {
        $saved[$k] = [System.Environment]::GetEnvironmentVariable($k)
        [System.Environment]::SetEnvironmentVariable($k, [string]$Environment[$k])
    }
    $started = Get-Date
    $p = $null
    try {
        # -WorkingDirectory is wildcard-resolved: escape it so paths with [ ] work.
        $p = Start-Process -FilePath $exe.File -ArgumentList ($exe.Prefix + $Arguments) -WorkingDirectory ([System.Management.Automation.WildcardPattern]::Escape($script:RepoRoot)) `
            -RedirectStandardOutput $outPath -RedirectStandardError $errPath -RedirectStandardInput $script:EmptyStdinPath `
            -NoNewWindow -PassThru
        $null = $p.Handle
        $script:ChildProcess = $p
        $lastDrawn = -1
        # During the rollback Ctrl+C is ignored (8.2), so the best-effort commands there are not cut short.
        $isRollback = $Label.StartsWith('rollback', [System.StringComparison]::Ordinal)
        while (-not $p.WaitForExit(250)) {
            if (-not $isRollback -and (Test-CtrlC)) {
                $result.Interrupted = $true
                Invoke-ProcessTreeKill $p
                break
            }
            $elapsed = ((Get-Date) - $started).TotalSeconds
            if ($TimeoutSeconds -gt 0 -and $elapsed -ge $TimeoutSeconds) {
                $result.TimedOut = $true
                Invoke-ProcessTreeKill $p
                break
            }
            if ($script:Fancy -and $null -ne $script:CurrentStep -and -not $isRollback) {
                $stepElapsed = [int][Math]::Floor(((Get-Date) - $script:StepStart).TotalSeconds)
                if ($stepElapsed -ne $lastDrawn) {
                    $lastDrawn = $stepElapsed
                    Write-LiveLine ('  [{0}/{1}] {2}  {3}' -f $script:CurrentStep.Index, $script:Steps.Count, $script:CurrentStep.Title, (Format-Clock $stepElapsed))
                }
            }
        }
        if ($result.Interrupted) { $result.Code = 130 }
        elseif ($result.TimedOut) { $result.Code = 124 }
        else {
            $p.WaitForExit()
            $result.Code = $p.ExitCode
        }
    }
    finally {
        # A pipeline stop (8.4 fallback) unwinds through here without the poll loop's kill:
        # end the child now, before the reference is cleared and the rollback starts.
        try { Invoke-ProcessTreeKill $p } catch { $null = $_ }
        $script:ChildProcess = $null
        foreach ($k in $saved.Keys) { [System.Environment]::SetEnvironmentVariable($k, $saved[$k]) }
        $duration = Format-Duration ((Get-Date) - $started).TotalSeconds
        try {
            if ([System.IO.File]::Exists($outPath)) {
                $o = [System.IO.File]::ReadAllText($outPath)
                if ($o) { Write-InitLog $o.TrimEnd() }
            }
            if ([System.IO.File]::Exists($errPath)) {
                $e = [System.IO.File]::ReadAllText($errPath)
                if ($e) { Write-InitLog '--- stderr ---'; Write-InitLog $e.TrimEnd() }
            }
            $result.Tail = Get-CaptureTail @($outPath, $errPath)
        }
        catch { $null = $_ }
        if ($result.Interrupted) { Write-InitLog ('<== interrupted after {0}' -f $duration) }
        elseif ($result.TimedOut) { Write-InitLog ('<== timed out after {0}' -f $duration) }
        else { Write-InitLog ('<== exit {0} after {1}' -f $result.Code, $duration) }
        foreach ($f in @($outPath, $errPath)) {
            try { if ([System.IO.File]::Exists($f)) { [System.IO.File]::Delete($f) } } catch { $null = $_ }
        }
    }
    return $result
}

# =============================================================================
# Preflight (section 3)
# =============================================================================

function Get-BranchText {
    if ($script:Branch) { return $script:Branch }
    return 'detached HEAD'
}

function Get-PortSummary {
    $b = $script:BasePort
    return ('frontend {0}, Aspire dashboard {1}, API {2}, pgAdmin {3}, Postgres {4}, RustFS {5}, RustFS console {6}, MailPit SMTP {7}, MailPit {8}, Aspire OTLP {9}, Aspire resource service {10}' -f $b, ($b + 1), ($b + 2), ($b + 3), ($b + 4), ($b + 5), ($b + 6), ($b + 7), ($b + 8), ($b + 9), ($b + 10))
}

function Get-PlaceholderHostState {
    $hosts = New-Object 'System.Collections.Generic.List[string]'
    $backend = Get-FullPath 'src/backend'
    if ([System.IO.Directory]::Exists($backend)) {
        foreach ($d in (New-Object System.IO.DirectoryInfo($backend)).GetDirectories()) {
            foreach ($f in @('appsettings.json', 'appsettings.Development.json')) {
                $p = [System.IO.Path]::Combine($d.FullName, $f)
                if ([System.IO.File]::Exists($p)) { $hosts.Add($p) }
            }
        }
    }
    $envExample = Get-FullPath 'src/frontend/.env.example'
    if ([System.IO.File]::Exists($envExample)) { $hosts.Add($envExample) }
    foreach ($h in $hosts) {
        try {
            if (Test-ContainsOrdinal ([System.IO.File]::ReadAllText($h)) '{INIT_') { return $true }
        }
        catch { $null = $_ }
    }
    return $false
}

function Get-InitializedName {
    $backend = Get-FullPath 'src/backend'
    if ([System.IO.Directory]::Exists($backend)) {
        $slnx = @((New-Object System.IO.DirectoryInfo($backend)).GetFiles('*.slnx'))
        if ($slnx.Count -eq 1) { return [System.IO.Path]::GetFileNameWithoutExtension($slnx[0].Name) }
    }
    if ($script:ProjectName) { return $script:ProjectName }
    return '<Name>'
}

function Test-TemplateLayout {
    $hasSlnx = Test-RepoFile 'src/backend/MyProject.slnx'
    $hasFrontend = Test-RepoDir 'src/frontend'
    $hasPlaceholders = Get-PlaceholderHostState
    $hasInit = Test-RepoDir '.init'
    if ($hasSlnx -and $hasFrontend -and $hasPlaceholders) {
        Write-Row 'ok' 'NETrock template (src/backend/MyProject.slnx)'
        return $true
    }
    if ((-not $hasPlaceholders) -and (-not $hasInit)) {
        $n = Get-InitializedName
        Write-Row 'cross' 'This project is already initialized (no {INIT_ placeholders left)' @(
            'init only runs on a fresh NETrock template. Nothing to do.',
            'If a previous run said "initialized but not committed", commit it now:',
            '  git add -A',
            ('  git commit -m "chore: initialize {0} from the NETrock template"' -f $n))
        return $false
    }
    Write-Row 'cross' 'The template looks incomplete or partially initialized' @(
        'Fix: roll back with git (git reset --hard <your last commit>, then remove untracked files) or start from a fresh copy.')
    return $false
}

function Test-GitState {
    $git = Resolve-Exe 'git'
    if ($null -eq $git) {
        Write-Row 'cross' 'git not found' @('Install: https://git-scm.com/downloads (macOS: xcode-select --install, Windows: winget install --id Git.Git -e)')
        return $false
    }
    $v = Invoke-Git '--version'
    $version = (Get-FirstLine $v.Out) -replace '^git version\s+', ''
    Write-Row 'ok' ('git {0}' -f $version)

    $top = Invoke-Git 'rev-parse --show-toplevel'
    if ($top.Code -ne 0) {
        if ((Test-Path -LiteralPath (Get-FullPath '.git'))) {
            # A .git exists but git cannot use it (for example safe.directory): never re-init it.
            Write-Row 'cross' 'Git cannot read the repository in this folder' @(('git says: {0}' -f (Get-FirstLine $top.Err)))
            return $false
        }
        $script:HasRepo = $false
        Write-Row 'warn' 'Not a git repository: init will create one with a baseline commit first'
        return $true
    }
    $prefix = Invoke-Git 'rev-parse --show-prefix'
    if ($prefix.Code -ne 0 -or (Get-FirstLine $prefix.Out)) {
        $topPath = Get-FirstLine $top.Out
        if ($script:OnWindows) { $topPath = $topPath.Replace('/', '\') }
        Write-Row 'cross' ('This folder is inside another git repository ({0})' -f $topPath) @(
            'Fix: copy the template into its own folder, outside any other repository, and run init there.')
        return $false
    }
    $script:HasRepo = $true
    $head = Invoke-Git 'rev-parse --verify -q HEAD'
    $sha = Get-FirstLine $head.Out
    if ($head.Code -ne 0) {
        $script:HasCommits = $false
        Write-Row 'warn' 'Repository has no commits: init will create a baseline commit first'
        return $true
    }
    $script:HasCommits = $true
    $script:StartSha = $sha
    $branch = Invoke-Git 'symbolic-ref --short -q HEAD'
    $script:Branch = ''
    if ($branch.Code -eq 0) { $script:Branch = Get-FirstLine $branch.Out }
    if ($script:Branch) { Write-Row 'ok' ('Git repository (HEAD {0} on {1})' -f $sha.Substring(0, 7), $script:Branch) }
    else { Write-Row 'ok' ('Git repository (HEAD {0} on detached HEAD)' -f $sha.Substring(0, 7)) }

    $status = Invoke-Git 'status --porcelain --untracked-files=normal'
    $changed = @(($status.Out -split "`n") | Where-Object { $_.Trim() -ne '' })
    if ($status.Code -ne 0) {
        Write-Row 'cross' 'Working tree status could not be read' @(('git says: {0}' -f (Get-FirstLine $status.Err)))
    }
    elseif ($changed.Count -gt 0) {
        Write-Row 'cross' ('Working tree has uncommitted changes ({0} paths)' -f $changed.Count) @(
            'Fix: commit or stash them (git stash -u). Ignored files are fine.',
            'If an earlier init run stopped with -KeepOnFailure, roll back with the commands it printed.')
    }
    else {
        Write-Row 'ok' 'Working tree is clean'
    }
    return $true
}

function Test-GitIdentity {
    $userName = Get-FirstLine (Invoke-Git 'config --get user.name').Out
    $userEmail = Get-FirstLine (Invoke-Git 'config --get user.email').Out
    if ($userName -and $userEmail) { Write-Row 'ok' ('Git identity {0} <{1}>' -f $userName, $userEmail) }
    else {
        Write-Row 'cross' 'Git user.name or user.email is not set' @(
            'Fix: git config --global user.name "Your Name"',
            '     git config --global user.email you@example.com')
    }
    $sign = Get-FirstLine (Invoke-Git 'config --get --type=bool commit.gpgsign').Out
    if ($sign -ceq 'true') { Write-Row 'warn' 'Commits will be signed (commit.gpgsign): keep your signing key or agent unlocked' }
}

function Compare-VersionTuple {
    param([int[]]$A, [int[]]$B)
    for ($i = 0; $i -lt 3; $i++) {
        if ($A[$i] -ne $B[$i]) { return ($A[$i] - $B[$i]) }
    }
    return 0
}

function Test-DotnetSdk {
    $globalJson = Get-FullPath 'global.json'
    $pinned = $null
    if ([System.IO.File]::Exists($globalJson)) {
        $text = [System.IO.File]::ReadAllText($globalJson)
        $m = [regex]::Match($text, '"version"\s*:\s*"([0-9]+)\.([0-9]+)\.([0-9]+)"')
        if ($m.Success) { $pinned = @([int]$m.Groups[1].Value, [int]$m.Groups[2].Value, [int]$m.Groups[3].Value) }
    }
    if ($null -eq $pinned) {
        Write-Row 'cross' '.NET SDK version not found in global.json (sdk.version)' @('Fix: restore global.json from the template (git checkout -- global.json).')
        return
    }
    $major = $pinned[0]
    $pinnedText = '{0}.{1}.{2}' -f $pinned[0], $pinned[1], $pinned[2]
    $installHint = 'Install: https://dotnet.microsoft.com/download/dotnet/{0}.0 (Windows: winget install Microsoft.DotNet.SDK.{0}, macOS: brew install --cask dotnet-sdk)' -f $major
    $list = Invoke-Probe -Command 'dotnet' -Arguments '--list-sdks'
    if ($list.Missing -or $list.Code -ne 0) {
        Write-Row 'cross' ('.NET SDK {0}.x >= {1} not found (installed: none)' -f $major, $pinnedText) @($installHint)
        return
    }
    $installed = New-Object 'System.Collections.Generic.List[string]'
    $best = $null
    $bestTuple = $null
    $bestPre = $true
    foreach ($line in ($list.Out -split "`n")) {
        $m = [regex]::Match($line.Trim(), '^([0-9]+)\.([0-9]+)\.([0-9]+)(\S*)')
        if (-not $m.Success) { continue }
        $installed.Add(($m.Groups[1].Value + '.' + $m.Groups[2].Value + '.' + $m.Groups[3].Value + $m.Groups[4].Value))
        $tuple = @([int]$m.Groups[1].Value, [int]$m.Groups[2].Value, [int]$m.Groups[3].Value)
        $pre = [bool]$m.Groups[4].Value
        if ($tuple[0] -ne $major) { continue }
        $cmp = Compare-VersionTuple $tuple $pinned
        if ($cmp -lt 0 -or ($cmp -eq 0 -and $pre)) { continue }
        $better = $false
        if ($null -eq $bestTuple) { $better = $true }
        else {
            $c = Compare-VersionTuple $tuple $bestTuple
            if ($c -gt 0 -or ($c -eq 0 -and $bestPre -and -not $pre)) { $better = $true }
        }
        if ($better) { $best = $installed[$installed.Count - 1]; $bestTuple = $tuple; $bestPre = $pre }
    }
    if ($null -eq $best) {
        $have = 'none'
        if ($installed.Count -gt 0) { $have = $installed -join ', ' }
        Write-Row 'cross' ('.NET SDK {0}.x >= {1} not found (installed: {2})' -f $major, $pinnedText, $have) @($installHint)
        return
    }
    Write-Row 'ok' ('.NET SDK {0} (global.json requires {1}.x >= {2})' -f $best, $major, $pinnedText)
    $active = Get-FirstLine (Invoke-Probe -Command 'dotnet' -Arguments '--version').Out
    $am = [regex]::Match($active, '^([0-9]+)\.')
    if ($am.Success -and [int]$am.Groups[1].Value -ne $major) {
        Write-Row 'warn' ('dotnet will use SDK {0} here (global.json rollForward); the build targets {1}.x' -f $active, $major)
    }
}

function Test-Node {
    $r = Invoke-Probe -Command 'node' -Arguments '--version'
    $v = ''
    if (-not $r.Missing -and $r.Code -eq 0) { $v = Get-FirstLine $r.Out }
    $m = [regex]::Match($v, '^v([0-9]+)\.')
    if ($m.Success -and [int]$m.Groups[1].Value -ge $script:NodeMinMajor) { Write-Row 'ok' ('Node.js {0}' -f $v) }
    else {
        $found = 'nothing'
        if ($v) { $found = $v }
        Write-Row 'cross' ('Node.js {0} or later not found (found {1})' -f $script:NodeMinMajor, $found) @('Install: https://nodejs.org/ (Windows: winget install OpenJS.NodeJS.LTS, macOS: brew install node)')
    }
}

function Test-Pnpm {
    $pinned = ''
    $pinnedMajor = ''
    $pkg = Get-FullPath 'src/frontend/package.json'
    if ([System.IO.File]::Exists($pkg)) {
        $m = [regex]::Match([System.IO.File]::ReadAllText($pkg), '"packageManager"\s*:\s*"pnpm@(([0-9]+)\.[0-9]+\.[0-9]+)')
        if ($m.Success) { $pinned = $m.Groups[1].Value; $pinnedMajor = $m.Groups[2].Value }
    }
    $r = Invoke-Probe -Command 'pnpm' -Arguments '--version' -WorkingDirectory (Get-FullPath 'src/frontend') -Environment @{ COREPACK_ENABLE_DOWNLOAD_PROMPT = '0' } -TimeoutMs 120000
    $v = ''
    if (-not $r.Missing -and -not $r.TimedOut -and $r.Code -eq 0) { $v = Get-LastLine $r.Out }
    $m2 = [regex]::Match($v, '^([0-9]+)\.[0-9]+\.[0-9]+')
    if ($m2.Success -and $pinnedMajor -and ($m2.Groups[1].Value -ceq $pinnedMajor)) {
        Write-Row 'ok' ('pnpm {0} (package.json pins pnpm@{1})' -f $v, $pinned)
    }
    else {
        $found = 'nothing'
        if ($v) { $found = $v }
        $want = $pinnedMajor
        if (-not $want) { $want = '?' }
        Write-Row 'cross' ('pnpm {0}.x not found (found {1})' -f $want, $found) @('Fix: npm install -g corepack, then corepack enable (Node 25+ no longer bundles corepack)')
    }
}

function Test-EfManifest {
    $manifest = Get-FullPath '.config/dotnet-tools.json'
    $text = ''
    if ([System.IO.File]::Exists($manifest)) { $text = [System.IO.File]::ReadAllText($manifest) }
    if (Test-ContainsOrdinal $text '"dotnet-ef"') {
        $m = [regex]::Match($text, '"dotnet-ef"\s*:\s*\{\s*"version"\s*:\s*"([^"]+)"')
        $ver = 'unknown version'
        if ($m.Success) { $ver = $m.Groups[1].Value }
        Write-Row 'ok' ('dotnet-ef {0} (local tool, restored during init)' -f $ver)
    }
    else {
        Write-Row 'cross' '.config/dotnet-tools.json with dotnet-ef not found' @('Fix: restore it from the template (git checkout -- .config/dotnet-tools.json) or pass -NoMigration')
    }
}

function Get-DockerState {
    $r = Invoke-Probe -Command 'docker' -Arguments 'info --format {{.ServerVersion}}' -TimeoutMs 10000
    if ($r.Missing) { return @{ State = 'missing'; Version = '' } }
    $v = Get-FirstLine $r.Out
    if ($r.TimedOut -or $r.Code -ne 0 -or -not $v) { return @{ State = 'stopped'; Version = '' } }
    return @{ State = 'running'; Version = $v }
}

function Test-Docker {
    $d = Get-DockerState
    switch ($d.State) {
        'running' { Write-Row 'ok' ('Docker {0} is running' -f $d.Version) }
        'missing' { Write-Row 'warn' 'Docker not found: you need it to run the app, not to initialize it' @('Install: https://docs.docker.com/get-docker/') }
        default { Write-Row 'warn' 'Docker is not running: you need it to run the app, not to initialize it' @('Fix: start Docker Desktop (or the docker service) before you start the app.') }
    }
}

function Test-PortBusy {
    param([int]$PortNumber)
    $targets = @(
        @([System.Net.IPAddress]::Loopback, [System.Net.Sockets.AddressFamily]::InterNetwork),
        @([System.Net.IPAddress]::IPv6Loopback, [System.Net.Sockets.AddressFamily]::InterNetworkV6)
    )
    foreach ($t in $targets) {
        $c = $null
        try {
            $c = New-Object System.Net.Sockets.TcpClient($t[1])
            $ar = $c.BeginConnect($t[0], $PortNumber, $null, $null)
            $ok = $ar.AsyncWaitHandle.WaitOne(300)
            if ($ok -and $c.Connected) { return $true }
        }
        catch { $null = $_ }
        finally { if ($null -ne $c) { $c.Close() } }
    }
    return $false
}

function Get-StackPort {
    param([int]$Base)
    return @(0..10 | ForEach-Object { $Base + $_ })
}

function Test-Port {
    $busy = @(Get-StackPort $script:BasePort | Where-Object { Test-PortBusy $_ })
    $last = $script:BasePort + 10
    if ($busy.Count -eq 0) {
        Write-Row 'ok' ('Ports {0}-{1} are free' -f $script:BasePort, $last)
        return
    }
    $suggestion = 0
    for ($i = 1; $i -le 20; $i++) {
        $candidate = $script:BasePort + (20 * $i)
        if ($candidate -gt 65525) { break }
        $candBusy = @(Get-StackPort $candidate | Where-Object { Test-PortBusy $_ })
        if ($candBusy.Count -eq 0) { $suggestion = $candidate; break }
    }
    $hint = 'Fix: stop what uses them, or pick another base port.'
    if ($suggestion -gt 0) { $hint = 'Fix: stop what uses them, or pick another base port, e.g. -Port {0}' -f $suggestion }
    Write-Row 'cross' ('Ports in use: {0}' -f ($busy -join ', ')) @($hint)
}

function Test-RenameTarget {
    param($Plan)
    $taken = New-Object 'System.Collections.Generic.List[string]'
    foreach ($e in $Plan) {
        $full = Get-FullPath $e.New
        if ([System.IO.File]::Exists($full) -or [System.IO.Directory]::Exists($full)) { $taken.Add($e.New) }
    }
    if ($taken.Count -eq 0) { Write-Row 'ok' 'Rename targets are free'; return }
    Write-Row 'cross' 'These paths already exist and would block the rename:'
    foreach ($t in $taken) {
        Write-Host ('        ' + $t)
        Write-InitLog ('        ' + $t)
    }
    Write-Hint 'Fix: delete them (leftovers from an earlier run), or roll back with the commands an earlier run printed.'
}

# =============================================================================
# Prompts (section 4.6)
# =============================================================================

function Read-Line {
    param([string]$Prompt)
    Write-Host -NoNewline $Prompt
    $answer = Read-Host
    if ($null -eq $answer) {
        Write-Host ''
        Write-UsageError @('Input ended before all answers were given. To run unattended, pass -Yes and -Name.')
    }
    return [string]$answer
}

function Read-SecretLine {
    param([string]$Prompt)
    Write-Host -NoNewline $Prompt
    $secure = Read-Host -AsSecureString
    if ($null -eq $secure) {
        Write-Host ''
        Write-UsageError @('Input ended before all answers were given. To run unattended, pass -Yes and -Name.')
    }
    return (New-Object System.Net.NetworkCredential('', $secure)).Password
}

# Returns $true for yes, $false for no, $null at end of input.
function Read-YesNo {
    param([string]$Prompt)
    while ($true) {
        Write-Host -NoNewline $Prompt
        $answer = Read-Host
        if ($null -eq $answer) { Write-Host ''; return $null }
        # Used verbatim (spec 4.6): no trimming; all-whitespace counts as empty.
        if ([string]::IsNullOrWhiteSpace($answer)) { return $true }
        $a = $answer.ToLowerInvariant()
        if ($a -ceq 'y' -or $a -ceq 'yes') { return $true }
        if ($a -ceq 'n' -or $a -ceq 'no') { return $false }
        Write-Host '  Please answer y or n.'
    }
}

function Read-Input {
    if (-not $script:NameGiven) {
        while ($true) {
            $v = Read-Line 'Project name (PascalCase, e.g. Acme): '
            $err = Get-NameError $v
            if ($null -eq $err) { $script:ProjectName = $v; break }
            Write-Host ('  ' + $err)
        }
    }
    if (-not $script:PortGiven) {
        while ($true) {
            $v = Read-Line ('Base port [{0}]: ' -f $script:DefaultPort)
            if ([string]::IsNullOrWhiteSpace($v)) { $v = $script:DefaultPort }
            $err = Get-PortError $v
            if ($null -eq $err) { $script:BasePort = [int]$v; break }
            Write-Host ('  ' + $err)
        }
    }
    if (-not $script:EmailGiven) {
        while ($true) {
            $v = Read-Line ('Dev superuser email [{0}]: ' -f $script:DefaultEmail)
            if ([string]::IsNullOrWhiteSpace($v)) { $v = $script:DefaultEmail }
            $err = Get-EmailError $v
            if ($null -eq $err) { $script:SuperuserEmail = $v; break }
            Write-Host ('  ' + $err)
        }
    }
    if ($script:PasswordSource -eq 'default') {
        while ($true) {
            # Read-Host -AsSecureString echoes the newline itself (like Read-Host).
            $v = Read-SecretLine 'Dev superuser password (Enter keeps the default): '
            if ([string]::IsNullOrWhiteSpace($v)) { break }
            $err = Get-PasswordError $v
            if ($null -eq $err) { $script:SuperuserPassword = $v; $script:PasswordSource = 'prompt'; break }
            Write-Host ('  ' + $err)
        }
    }
    if (-not $script:WorkspacesGiven) {
        Write-Host 'Workspaces:'
        Write-Host '  1) Single workspace (default): one workspace for the whole app'
        Write-Host '  2) Multiple workspaces: separate memberships and invitations per workspace'
        while ($true) {
            $v = Read-Line 'Workspaces [1]: '
            if ([string]::IsNullOrWhiteSpace($v)) { $script:Workspaces = 'single'; break }
            $a = $v.ToLowerInvariant()
            if ($a -ceq '1' -or $a -ceq 'single') { $script:Workspaces = 'single'; break }
            if ($a -ceq '2' -or $a -ceq 'multiple') { $script:Workspaces = 'multiple'; break }
            Write-Host '  Please answer 1 or 2.'
        }
    }
}

# The selected mode as shown in the plan and the summary.
function Get-WorkspacesText {
    if ($script:Workspaces -eq 'multiple') { return ('multiple (stored in src/backend/{0}.AppHost/appsettings.json)' -f $script:ProjectName) }
    return 'single (default)'
}

# =============================================================================
# Steps and plan (sections 1.2 and 5)
# =============================================================================

function Initialize-Step {
    $renameRuns = ($script:ProjectName -cne 'MyProject')
    $migration = -not $script:Opt.NoMigration
    $tests = -not $script:Opt.NoBuild
    $build = $tests -or $migration
    $plan = @(
        @{ Key = 'baseline'; Run = (-not $script:HasCommits); Reason = '' },
        @{ Key = 'identity'; Run = $true; Reason = '' },
        @{ Key = 'rename'; Run = $renameRuns; Reason = 'the name stays MyProject' },
        @{ Key = 'configure'; Run = $true; Reason = '' },
        @{ Key = 'seed'; Run = $true; Reason = '' },
        @{ Key = 'tools'; Run = $migration; Reason = '-NoMigration' },
        @{ Key = 'restore'; Run = $build; Reason = '-NoBuild -NoMigration' },
        @{ Key = 'build'; Run = $build; Reason = '-NoBuild -NoMigration' },
        @{ Key = 'migration'; Run = $migration; Reason = '-NoMigration' },
        @{ Key = 'tests'; Run = $tests; Reason = '-NoBuild' },
        @{ Key = 'verify'; Run = $true; Reason = '' },
        @{ Key = 'cleanup'; Run = $true; Reason = '' },
        @{ Key = 'commit'; Run = (-not $script:Opt.NoCommit); Reason = '-NoCommit' }
    )
    $steps = New-Object 'System.Collections.Generic.List[object]'
    $skipped = New-Object 'System.Collections.Generic.List[string]'
    foreach ($s in $plan) {
        $title = [string]$script:StepTitles[$s.Key]
        if ($s.Key -eq 'rename') { $title = $title -f $script:ProjectName }
        if ($s.Key -eq 'build' -and $s.Run -and $script:Opt.NoBuild) { $title = $script:BuildTitleForMigration }
        if ($s.Run) {
            $steps.Add(@{ Key = $s.Key; Title = $title; Index = $steps.Count + 1 })
        }
        elseif ($s.Key -eq 'rename') {
            $skipped.Add('Renaming (the name stays MyProject)')
        }
        elseif ($s.Key -ne 'baseline') {
            $skipped.Add(('{0} ({1})' -f $title, $s.Reason))
        }
    }
    $script:Steps = $steps.ToArray()
    $script:SkippedSteps = $skipped.ToArray()
}

function Test-StepPlanned {
    param([string]$Key)
    foreach ($s in $script:Steps) { if ($s.Key -eq $Key) { return $true } }
    return $false
}

function Get-EditPlan {
    param($Tree)
    $tokens = @('{INIT_')
    if (Test-StepPlanned 'rename') { $tokens = @('MyProject', 'myproject', '{INIT_') }
    $set = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
    foreach ($f in (Find-TokenFile -Tokens $tokens -Tree $Tree)) {
        if (-not (Test-CleanupPath $f)) { $null = $set.Add($f) }
    }
    foreach ($f in (Get-OverlayFile)) { $null = $set.Add($f) }
    $arr = New-Object string[] $set.Count
    $set.CopyTo($arr)
    [Array]::Sort($arr, [System.StringComparer]::Ordinal)
    return , $arr
}

function Write-Plan {
    param($RenamePlan, $Tree, [string]$LogPath)
    $b = $script:BasePort
    Write-Host ''
    Write-Heading 'Plan'
    Write-Host ('  Project     {0} (slug {1})' -f $script:ProjectName, $script:Slug)
    Write-Host ('  Folder      {0}' -f $script:RepoRoot)
    Write-Host ('  Ports       frontend {0}, Aspire dashboard {1}, API {2}, pgAdmin {3},' -f $b, ($b + 1), ($b + 2), ($b + 3))
    Write-Host ('              Postgres {0}, RustFS {1}, RustFS console {2}, MailPit SMTP {3},' -f ($b + 4), ($b + 5), ($b + 6), ($b + 7))
    Write-Host ('              MailPit {0}, Aspire OTLP {1}, Aspire resource service {2}' -f ($b + 8), ($b + 9), ($b + 10))
    $pw = '(as entered, dev only)'
    if ($script:SuperuserPassword -ceq $script:DefaultPassword) { $pw = '{0} (default, dev only)' -f $script:DefaultPassword }
    elseif ($script:PasswordSource -eq 'env') { $pw = '(from NETROCK_INIT_PASSWORD, dev only)' }
    Write-Host ('  Superuser   {0} / {1}' -f $script:SuperuserEmail, $pw)
    $onFailure = 'rolled back on failure'
    $onFailureBaseline = 'rolled back to the baseline on failure'
    if ($script:Opt.KeepOnFailure) { $onFailure = 'kept as is on failure (-KeepOnFailure)'; $onFailureBaseline = $onFailure }
    if (-not $script:HasRepo) {
        if ($script:Opt.NoCommit) { $gitText = 'creates a repository with a baseline commit; changes stay uncommitted; ' + $onFailureBaseline }
        else { $gitText = 'creates a repository with a baseline commit, then one commit at the end; ' + $onFailureBaseline }
    }
    elseif (-not $script:HasCommits) {
        if ($script:Opt.NoCommit) { $gitText = 'creates a baseline commit; changes stay uncommitted; ' + $onFailureBaseline }
        else { $gitText = 'creates a baseline commit, then one commit at the end; ' + $onFailureBaseline }
    }
    elseif ($script:Opt.NoCommit) { $gitText = 'no commit (-NoCommit); ' + $onFailure }
    else { $gitText = 'one commit at the end on {0} (now at {1}); {2}' -f (Get-BranchText), $script:StartSha.Substring(0, 7), $onFailure }
    Write-Host ('  Workspaces  {0}' -f (Get-WorkspacesText))
    Write-Host ('  Git         {0}' -f $gitText)
    if ($script:Opt.DryRun) { Write-Host '  Log         (not written in a dry run)' }
    else { Write-Host ('  Log         {0}' -f $LogPath) }

    Write-Host ''
    Write-Heading 'Steps'
    $total = $script:Steps.Count
    $width = ('[{0}/{0}]' -f $total).Length
    foreach ($s in $script:Steps) {
        Write-Host ('  {0} {1}' -f ('[{0}/{1}]' -f $s.Index, $total).PadRight($width), $s.Title)
    }
    if ($script:SkippedSteps.Count -gt 0) { Write-LabelList 'Skipped' $script:SkippedSteps }
    else { Write-Host '  Skipped none' }

    Write-Host ''
    Write-Heading 'Changes'
    $overlay = Get-OverlayFile
    if ($overlay.Count -gt 0) { Write-LabelList 'Replace' $overlay }
    $removals = Get-RemoveList
    if ($removals.Count -gt 0) { Write-LabelList 'Remove' $removals }
    if (Test-StepPlanned 'rename') {
        Write-Host ('  Rename      {0} paths' -f $RenamePlan.Count)
        if ($script:Opt.DryRun) {
            foreach ($e in $RenamePlan) { Write-Host ('              {0} -> {1}' -f $e.Old, $e.New) }
        }
    }
    else {
        Write-Host '  Rename      none (the name stays MyProject)'
    }
    $edits = Get-EditPlan $Tree
    Write-Host ('  Edit        {0} files' -f $edits.Count)
    if ($script:Opt.DryRun) {
        foreach ($e in $edits) { Write-Host ('              ' + $e) }
    }
    Write-LabelList 'Clean up' (Get-CleanupDisplay)
}

# =============================================================================
# Step framework, failure, recovery (sections 6, 7, 8)
# =============================================================================

function Get-StepByKey {
    param([string]$Key)
    foreach ($s in $script:Steps) { if ($s.Key -eq $Key) { return $s } }
    return $null
}

function Write-StepStart {
    $s = $script:CurrentStep
    $script:StepStart = Get-Date
    $script:LastLineWidth = 0
    Write-InitLog ''
    Write-InitLog ('==> [{0}/{1}] {2} (started {3})' -f $s.Index, $script:Steps.Count, $s.Title, (Get-Timestamp))
    if ($script:Fancy) { Write-LiveLine ('  [{0}/{1}] {2}  0:00' -f $s.Index, $script:Steps.Count, $s.Title) }
    else { Write-Host ('[{0}/{1}] {2}...' -f $s.Index, $script:Steps.Count, $s.Title) }
}

function Write-StepEnd {
    param([bool]$Ok)
    $s = $script:CurrentStep
    $label = '[{0}/{1}]' -f $s.Index, $script:Steps.Count
    $duration = Format-Duration ((Get-Date) - $script:StepStart).TotalSeconds
    if ($script:Fancy) {
        $text = '{0} {1}  {2}' -f $label, $s.Title, $duration
        $kind = 'ok'
        if (-not $Ok) { $text = '{0} {1} failed after {2}' -f $label, $s.Title, $duration; $kind = 'cross' }
        $pad = ''
        $width = 4 + $text.Length
        if ($script:LastLineWidth -gt $width) { $pad = ' ' * ($script:LastLineWidth - $width) }
        Write-Host -NoNewline "`r"
        Write-GlyphLine -Kind $kind -Text ($text + $pad) -Prefix '  '
        $script:LastLineWidth = 0
    }
    elseif ($Ok) { Write-Host ('{0} done in {1}' -f $label, $duration) }
    else { Write-Host ('{0} failed after {1}' -f $label, $duration) }
    if ($Ok) { Write-InitLog ('<== {0} done in {1}' -f $label, $duration) }
    else { Write-InitLog ('<== {0} failed after {1}' -f $label, $duration) }
    if (-not $Ok) { return }
    foreach ($w in $script:StepWarnings) {
        Write-GlyphLine -Kind 'warn' -Text $w -Prefix '      '
        Write-InitLog ('warning: ' + $w)
    }
}

function Get-CommandFailure {
    param($Run)
    if ($Run.Interrupted) { return @{ Kind = 'interrupted' } }
    return @{ Kind = 'command'; Tail = $Run.Tail; Command = $Run.Command }
}

function Get-ProblemFailure {
    param($Problems)
    return @{ Kind = 'inscript'; Problems = @($Problems) }
}

function Invoke-Step {
    param([string]$Key, [scriptblock]$Action)
    $step = Get-StepByKey $Key
    if ($null -eq $step) { return }
    $script:CurrentStep = $step
    $script:StepFailure = $null
    $script:StepWarnings.Clear()
    Write-StepStart
    $null = & $Action
    $failure = $script:StepFailure
    if ($null -eq $failure -and (Test-CtrlC)) { $failure = @{ Kind = 'interrupted' } }
    if ($null -ne $failure -and $failure.Kind -eq 'interrupted') {
        # Spec 8.4: no step result line. Invoke-StepFailure ends the live line and prints only 'Interrupted during ...'.
        Write-InitLog ('<== [{0}/{1}] interrupted after {2}' -f $step.Index, $script:Steps.Count, (Format-Duration ((Get-Date) - $script:StepStart).TotalSeconds))
    }
    else { Write-StepEnd -Ok ($null -eq $failure) }
    if ($null -ne $failure) { Invoke-StepFailure -Step $step -Failure $failure }
    $script:CompletedTitles.Add($step.Title)
}

function Get-RetryCommand {
    $parts = @('.\init.ps1', '-Name', $script:ProjectName, '-Port', [string]$script:BasePort, '-Email', $script:SuperuserEmail, '-Yes')
    if ($script:Workspaces -eq 'multiple') { $parts += '-Multitenancy' }
    foreach ($k in @('NoMigration', 'NoBuild', 'NoCommit', 'NoAspire', 'KeepOnFailure')) {
        if ($script:Opt[$k]) { $parts += ('-' + $k) }
    }
    return ($parts -join ' ')
}

function Write-RetryCommandLine {
    if ($script:SuperuserPassword -cne $script:DefaultPassword) {
        Write-Host ('  $env:{0} = ''<your password>''' -f $script:PasswordEnvVar)
    }
    Write-Host ('  ' + (Get-RetryCommand))
}

function Write-RetryBlock {
    Write-Host ''
    Write-Host 'To try again after fixing the problem:'
    Write-RetryCommandLine
}

function Get-ManualRollbackCommand {
    $cmds = @(('git reset --hard {0}' -f $script:StartSha), 'git clean -fd')
    if ($script:ProjectName -cne 'MyProject') {
        $cmds += ('Remove-Item -Recurse -Force src/backend/{0}.*, src/backend/tests/{0}.*' -f $script:ProjectName)
    }
    return $cmds
}

function Write-CommitFailureHelp {
    Write-Host ''
    Write-Host 'Your project is initialized but not committed: git commit failed.'
    Write-Host 'Fix the cause (for example unlock your signing key), then run:'
    Write-Host '  git add -A'
    Write-Host ('  git commit -m "chore: initialize {0} from the NETrock template"' -f $script:ProjectName)
}

# A full commit id: 40 hex (SHA-1) or 64 hex (SHA-256 repositories).
function Test-FullSha {
    param([string]$Sha)
    return ($Sha -cmatch '^[0-9a-f]{40}([0-9a-f]{24})?\z')
}

# Section 16.8: destructive commands only with a validated name, a full START_SHA
# recorded by this run, and the script folder as the current directory.
function Get-DestructiveGuardError {
    param([switch]$NoShaNeeded)
    if (-not $script:ProjectName -or $null -ne (Get-NameError $script:ProjectName)) { return 'the project name is not valid' }
    if (-not $NoShaNeeded -and -not (Test-FullSha $script:StartSha)) { return 'no start commit was recorded' }
    $here = (Get-Location).ProviderPath
    if (-not (Test-SamePath $here $script:RepoRoot)) { return 'the working directory is not the project folder' }
    if (-not (Test-SamePath ([System.Environment]::CurrentDirectory) $script:RepoRoot)) { return 'the process working directory is not the project folder' }
    return $null
}

# Item 6 of 8.2: ignored build output left in renamed project folders.
function Clear-RenamedProjectOutput {
    $leftovers = New-Object 'System.Collections.Generic.List[string]'
    if ($script:ProjectName -ceq 'MyProject') { return , $leftovers }
    $guard = Get-DestructiveGuardError
    if ($null -ne $guard) { throw ('refusing to delete renamed folders: ' + $guard) }
    $prefix = $script:ProjectName + '.'
    foreach ($baseRel in @('src/backend', 'src/backend/tests')) {
        $baseFull = Get-FullPath $baseRel
        if (-not [System.IO.Directory]::Exists($baseFull)) { continue }
        foreach ($d in (New-Object System.IO.DirectoryInfo($baseFull)).GetDirectories()) {
            if (-not $d.Name.StartsWith($prefix, [System.StringComparison]::Ordinal)) { continue }
            if (($d.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
            Clear-BuildOutputDir -Dir $d
            Clear-EmptyDir -Dir $d
            $rel = $baseRel + '/' + $d.Name
            if ([System.IO.Directory]::Exists($d.FullName)) {
                foreach ($f in $d.GetFiles('*', [System.IO.SearchOption]::AllDirectories)) {
                    $leftovers.Add($rel + '/' + $f.FullName.Substring($d.FullName.Length + 1).Replace('\', '/'))
                }
            }
        }
    }
    return , $leftovers
}

# Deletes a file, a link or a directory tree without following links, like rm -rf in
# init.sh. A junction or symlink is deleted as a link and never entered: Windows
# PowerShell 5.1 Remove-Item -Recurse follows links out of the repository.
function Invoke-LinkSafeDelete {
    param([System.IO.FileSystemInfo]$Entry)
    $isLink = ($Entry.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0
    $readOnly = [System.IO.FileAttributes]::ReadOnly
    if ($Entry -is [System.IO.DirectoryInfo]) {
        if (-not $isLink) {
            foreach ($child in $Entry.GetFileSystemInfos()) { Invoke-LinkSafeDelete -Entry $child }
            if (($Entry.Attributes -band $readOnly) -ne 0) { $Entry.Attributes = $Entry.Attributes -band (-bnot $readOnly) }
        }
        [System.IO.Directory]::Delete($Entry.FullName, $false)
        return
    }
    if (-not $isLink -and ($Entry.Attributes -band $readOnly) -ne 0) { $Entry.Attributes = $Entry.Attributes -band (-bnot $readOnly) }
    [System.IO.File]::Delete($Entry.FullName)
}

function Clear-BuildOutputDir {
    param([System.IO.DirectoryInfo]$Dir)
    foreach ($child in $Dir.GetDirectories()) {
        if (($child.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
        if (@('bin', 'obj', 'TestResults') -ccontains $child.Name) {
            try {
                Invoke-LinkSafeDelete -Entry $child
                Write-InitLog ('remove ' + $child.FullName)
            }
            catch { Write-InitLog ('could not remove {0}: {1}' -f $child.FullName, $_.Exception.Message) }
        }
        else {
            Clear-BuildOutputDir -Dir $child
        }
    }
}

function Clear-EmptyDir {
    param([System.IO.DirectoryInfo]$Dir)
    foreach ($child in $Dir.GetDirectories()) {
        if (($child.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
        Clear-EmptyDir -Dir $child
    }
    try {
        if (@($Dir.GetFileSystemInfos()).Count -eq 0) { $Dir.Delete() }
    }
    catch { $null = $_ }
}

function Invoke-Rollback {
    Enable-CtrlCCapture
    Write-Host ''
    Write-Host 'Rolling back (Ctrl+C is ignored until this finishes)...'
    Write-InitLog ''
    Write-InitLog ('==> rollback (started {0})' -f (Get-Timestamp))
    Invoke-ProcessTreeKill $script:ChildProcess
    $reason = Get-DestructiveGuardError
    $leftovers = @()
    if ($null -eq $reason -and $script:DotnetRan) {
        # Best effort: releases compiler server locks on bin/obj (Windows).
        try { $null = Invoke-StepCommand -Command 'dotnet' -Arguments 'build-server shutdown' -Environment $script:DotnetEnvironment -Label 'rollback: dotnet build-server shutdown' -TimeoutSeconds 30 }
        catch { Write-InitLog ('dotnet build-server shutdown failed: ' + $_.Exception.Message) }
    }
    if ($null -eq $reason) {
        $reason = Get-DestructiveGuardError
        if ($null -eq $reason) {
            $r = Invoke-LoggedGit ('reset --hard -q {0}' -f $script:StartSha)
            if ($r.Code -ne 0) { $reason = 'git reset exited with {0}' -f $r.Code }
        }
    }
    if ($null -eq $reason) {
        $reason = Get-DestructiveGuardError
        if ($null -eq $reason) {
            $r = Invoke-LoggedGit 'clean -fd'
            if ($r.Code -ne 0) { $reason = 'git clean exited with {0}' -f $r.Code }
        }
    }
    if ($null -eq $reason) {
        try { $leftovers = Clear-RenamedProjectOutput }
        catch { $reason = $_.Exception.Message }
    }
    if ($null -eq $reason) {
        $head = Get-FirstLine (Invoke-Git 'rev-parse HEAD').Out
        $status = Invoke-Git 'status --porcelain --untracked-files=normal'
        if ($head -cne $script:StartSha) { $reason = 'HEAD does not match the start commit after the reset' }
        elseif ($status.Code -ne 0 -or $status.Out.Trim() -ne '') { $reason = 'the working tree is not clean after the reset' }
    }
    if ($null -eq $reason) {
        Write-InitLog 'rollback: success'
        Write-GlyphLine -Kind 'ok' -Text ('Rolled back: the project is exactly as it was before init (HEAD {0}).' -f $script:StartSha.Substring(0, 7))
        if ($script:CreatedRepo) { Write-Host '  The git repository and its baseline commit were kept, so a rerun works the same way.' }
        if ($leftovers.Count -gt 0) {
            Write-GlyphLine -Kind 'warn' -Text 'Left in place (ignored files that were inside renamed folders):'
            foreach ($l in $leftovers) { Write-Host ('      ' + $l) }
        }
        return $true
    }
    Write-InitLog ('rollback: failed: ' + $reason)
    Write-GlyphLine -Kind 'cross' -Text ('ROLLBACK FAILED: {0}.' -f $reason)
    Write-Host ('  The project is half-initialized. Restore it by hand from {0}:' -f $script:RepoRoot)
    foreach ($c in (Get-ManualRollbackCommand)) { Write-Host ('    ' + $c) }
    Write-Host '  Then check that git status shows a clean tree.'
    Write-Host ('  Full log: {0}' -f $script:LogPath)
    return $false
}

function Write-KeepBlock {
    param([string]$FailedTitle)
    Write-InitLog 'kept the half-initialized tree (-KeepOnFailure)'
    Write-Host ''
    Write-Host 'Left the project as it is (-KeepOnFailure). It is half-initialized:'
    $done = 'none'
    if ($script:CompletedTitles.Count -gt 0) { $done = $script:CompletedTitles -join ', ' }
    Write-Host ('  completed: ' + $done)
    Write-Host ('  failed:    ' + $FailedTitle)
    Write-Host ('To roll back, run from {0}:' -f $script:RepoRoot)
    foreach ($c in (Get-ManualRollbackCommand)) { Write-Host ('    ' + $c) }
}

# Rollback or keep, then the retry block (shared by step failures, interrupts and
# internal errors after the baseline). The keep block always ends with the retry
# lines (7.4); -NoRetry only drops the retry block after a rollback.
function Invoke-Recovery {
    param([string]$FailedTitle, [switch]$NoRetry)
    if ($script:Opt.KeepOnFailure) {
        Write-KeepBlock -FailedTitle $FailedTitle
        Write-Host 'Then run init again.'
        Write-RetryCommandLine
        return
    }
    $ok = Invoke-Rollback
    if ($ok -and -not $NoRetry) { Write-RetryBlock }
}

# Step 1 failed: remove the repository this run created (8.5).
function Undo-RepositoryCreation {
    if (-not $script:CreatedRepo) { return $false }
    $guard = Get-DestructiveGuardError -NoShaNeeded
    if ($null -ne $guard) { Write-InitLog ('not removing .git: ' + $guard); return $false }
    $gitDir = Get-FullPath '.git'
    if (-not [System.IO.Directory]::Exists($gitDir)) { return $false }
    try {
        Invoke-LinkSafeDelete -Entry (New-Object System.IO.DirectoryInfo($gitDir))
        Write-InitLog 'remove .git (created by this run)'
        return $true
    }
    catch {
        Write-InitLog ('could not remove .git: ' + $_.Exception.Message)
        return $false
    }
}

function Invoke-StepFailure {
    param($Step, $Failure)
    $code = [int]$script:StepExitCodes[$Step.Key]
    $label = '[{0}/{1}] {2}' -f $Step.Index, $script:Steps.Count, $Step.Title
    if ($Failure.Kind -eq 'interrupted') {
        $code = 130
        Write-InitLog ('interrupted during ' + $label)
        Write-Host ''
        Write-Host ('Interrupted during {0}.' -f $label)
    }
    else {
        Write-Host ''
        if ($Failure.Kind -eq 'command') {
            if ($Failure.Tail.Count -gt 0) {
                Write-Host '  Last 30 lines of output:'
                foreach ($l in $Failure.Tail) { Write-Host ('    ' + $l) }
            }
            else {
                Write-Host '  The command printed nothing.'
            }
            Write-Host ('  Command:  {0}' -f $Failure.Command)
        }
        elseif ($Failure.Kind -eq 'verify') {
            foreach ($l in $Failure.Lines) { Write-Host $l }
        }
        else {
            Write-Host '  Problems:'
            foreach ($p in $Failure.Problems) { Write-Host ('    ' + $p) }
        }
        Write-Host ('  Full log: {0}' -f $script:LogPath)
    }

    if ($Step.Key -eq 'commit') {
        Write-CommitFailureHelp
        $script:ResultText = 'failed (exit {0})' -f $code
        if ($code -eq 130) { $script:ResultText = 'interrupted' }
        Exit-Init $code
    }
    if ($Step.Key -eq 'baseline') {
        if (Undo-RepositoryCreation) { Write-Host 'Removed the git repository this run created. Nothing else was changed.' }
        if ($code -eq 11) { Write-Host 'Fix: check git user.name/user.email and your signing setup, then run init again.' }
        $script:ResultText = 'failed (exit {0})' -f $code
        if ($code -eq 130) { $script:ResultText = 'interrupted' }
        Exit-Init $code
    }
    Invoke-Recovery -FailedTitle $Step.Title
    $script:ResultText = 'failed (exit {0})' -f $code
    if ($code -eq 130) { $script:ResultText = 'interrupted' }
    Exit-Init $code
}

# =============================================================================
# Step implementations (sections 8.1, 9, 10)
# =============================================================================

function Invoke-CommandSequence {
    param([object[]]$Commands)
    foreach ($c in $Commands) {
        $run = Invoke-StepCommand -Command $c[0] -Arguments $c[1] -Environment $c[2]
        if ($run.Interrupted -or $run.Code -ne 0) {
            $script:StepFailure = Get-CommandFailure $run
            return $false
        }
    }
    return $true
}

function Invoke-BaselineStep {
    if (-not $script:HasRepo) {
        $hadGit = Test-Path -LiteralPath (Get-FullPath '.git')
        $run = Invoke-StepCommand -Command 'git' -Arguments 'init' -Environment $script:GitEnvironment
        if (-not $hadGit -and (Test-Path -LiteralPath (Get-FullPath '.git'))) { $script:CreatedRepo = $true }
        if ($run.Interrupted -or $run.Code -ne 0) { $script:StepFailure = Get-CommandFailure $run; return }
    }
    $ok = Invoke-CommandSequence @(
        @('git', 'add -A', $script:GitEnvironment),
        @('git', 'commit -m "chore: import NETrock template"', $script:GitEnvironment))
    if (-not $ok) { return }
    $sha = Get-FirstLine (Invoke-Git 'rev-parse HEAD').Out
    if (-not (Test-FullSha $sha)) {
        $script:StepFailure = Get-ProblemFailure @('git: the baseline commit could not be read back (git rev-parse HEAD)')
        return
    }
    $script:StartSha = $sha
    $script:BaselineShortSha = $sha.Substring(0, 7)
    $script:HasRepo = $true
    $script:HasCommits = $true
    $branch = Invoke-Git 'symbolic-ref --short -q HEAD'
    if ($branch.Code -eq 0) { $script:Branch = Get-FirstLine $branch.Out }
}

function Invoke-IdentityStep {
    $problems = New-Object 'System.Collections.Generic.List[string]'
    $overlayRoot = Get-FullPath '.init/overlay'
    if (-not (Test-RepoDir '.init/overlay')) { $problems.Add('.init/overlay: not found') }
    foreach ($rel in (Get-OverlayFile)) {
        $src = [System.IO.Path]::Combine($overlayRoot, $rel.Replace('/', [string][System.IO.Path]::DirectorySeparatorChar))
        $dst = Get-FullPath $rel
        try {
            $null = [System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($dst))
            [System.IO.File]::Copy($src, $dst, $true)
            Write-InitLog ('copy .init/overlay/{0} -> {0}' -f $rel)
        }
        catch { $problems.Add(('{0}: {1}' -f $rel, $_.Exception.Message)) }
    }
    if (-not (Test-RepoFile '.init/remove.txt')) { $problems.Add('.init/remove.txt: not found') }
    foreach ($rel in (Get-RemoveList)) {
        if (-not (Test-InsideProjectPath $rel)) { $problems.Add(('{0}: not a path inside the project' -f $rel)); continue }
        $full = Get-FullPath $rel
        try {
            # Files and links only, like rm -f in init.sh: a directory entry is a problem, never a recursive delete.
            if ([System.IO.File]::Exists($full)) { [System.IO.File]::Delete($full); Write-InitLog ('remove ' + $rel) }
            elseif ([System.IO.Directory]::Exists($full)) {
                $attributes = (New-Object System.IO.DirectoryInfo($full)).Attributes
                if (($attributes -band [System.IO.FileAttributes]::ReparsePoint) -eq 0) { $problems.Add(('{0}: is a directory, only files can be removed' -f $rel)); continue }
                [System.IO.Directory]::Delete($full, $false)
                Write-InitLog ('remove ' + $rel)
            }
            else { $problems.Add(('{0}: listed in .init/remove.txt but not found' -f $rel)) }
        }
        catch { $problems.Add(('{0}: {1}' -f $rel, $_.Exception.Message)) }
    }
    if ($problems.Count -gt 0) { $script:StepFailure = Get-ProblemFailure $problems }
}

function Invoke-RenameStep {
    $tree = Get-RepoTree
    $files = Find-TokenFile -Tokens @('MyProject', 'myproject') -Tree $tree
    if ($script:ScanFailed) { $script:StepFailure = Get-ProblemFailure @('searching the files failed (see the log)'); return }
    $pairs = @(, @('myproject', $script:LowerName)) + @(, @('MyProject', $script:ProjectName))
    $problems = Edit-ProjectFile -Files $files -Pairs $pairs
    if ($problems.Count -gt 0) { $script:StepFailure = Get-ProblemFailure $problems; return }
    foreach ($e in (Get-RenamePlan $tree)) {
        $old = Get-FullPath $e.Old
        $new = Get-FullPath $e.New
        if ([System.IO.File]::Exists($new) -or [System.IO.Directory]::Exists($new)) {
            $script:StepFailure = Get-ProblemFailure @(('{0}: cannot rename, {1} already exists' -f $e.Old, $e.New))
            return
        }
        try {
            if ($e.IsDir) { [System.IO.Directory]::Move($old, $new) }
            else { [System.IO.File]::Move($old, $new) }
            Write-InitLog ('rename {0} -> {1}' -f $e.Old, $e.New)
        }
        catch {
            $script:StepFailure = Get-ProblemFailure @(('{0}: {1}' -f $e.Old, $_.Exception.Message))
            return
        }
    }
}

function Get-RandomSecret {
    $alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789'
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $sb = New-Object System.Text.StringBuilder
    try {
        $buffer = New-Object byte[] 128
        while ($sb.Length -lt 64) {
            $rng.GetBytes($buffer)
            foreach ($byte in $buffer) {
                if ($byte -lt 248) {
                    $null = $sb.Append($alphabet[$byte % 62])
                    if ($sb.Length -eq 64) { break }
                }
            }
        }
    }
    finally { $rng.Dispose() }
    return $sb.ToString()
}

function Invoke-ConfigureStep {
    $runtimePassword = Get-RandomSecret
    $script:UserSecretsId = Get-RandomSecret
    if ($runtimePassword -cnotmatch '^[A-Za-z0-9]{64}\z' -or $script:UserSecretsId -cnotmatch '^[A-Za-z0-9]{64}\z') {
        $script:StepFailure = Get-ProblemFailure @('secrets: could not generate a secret')
        return
    }
    $pairs = @(
        @('{INIT_FRONTEND_PORT}', [string]$script:BasePort),
        @('{INIT_DASHBOARD_PORT}', [string]($script:BasePort + 1)),
        @('{INIT_API_PORT}', [string]($script:BasePort + 2)),
        @('{INIT_DB_PORT}', [string]($script:BasePort + 4)),
        @('{INIT_STORAGE_PORT}', [string]($script:BasePort + 5)),
        @('{INIT_SMTP_PORT}', [string]($script:BasePort + 7)),
        @('{INIT_OTLP_PORT}', [string]($script:BasePort + 9)),
        @('{INIT_RESOURCE_SERVICE_PORT}', [string]($script:BasePort + 10)),
        @('{INIT_PROJECT_SLUG}', $script:Slug),
        @('{INIT_VOLUME_ID}', $script:UserSecretsId.Substring(0, 12).ToLowerInvariant()),
        @('{INIT_USER_SECRETS_ID}', $script:UserSecretsId),
        @('{INIT_RUNTIME_DB_PASSWORD}', $runtimePassword)
    )
    # Lines marked for the other workspace mode go first; the selected mode keeps its lines.
    $keep = '{INIT_IF_SINGLE}'
    $drop = '{INIT_IF_MULTIPLE}'
    if ($script:Workspaces -eq 'multiple') { $keep = '{INIT_IF_MULTIPLE}'; $drop = '{INIT_IF_SINGLE}' }
    $pairs = @(, @($keep, '')) + $pairs
    $files = Find-TokenFile -Tokens @('{INIT_')
    if ($script:ScanFailed) { $script:StepFailure = Get-ProblemFailure @('searching the files failed (see the log)'); return }
    $problems = Edit-ProjectFile -Files $files -Pairs $pairs -DropLineTokens @($drop)
    if ($problems.Count -gt 0) { $script:StepFailure = Get-ProblemFailure $problems }
}

function Invoke-SeedStep {
    $tokens = @('{INIT_SUPERUSER_EMAIL}', '{INIT_SUPERUSER_PASSWORD}')
    $files = Find-TokenFile -Tokens $tokens
    if ($script:ScanFailed) { $script:StepFailure = Get-ProblemFailure @('searching the files failed (see the log)'); return }
    $problems = New-Object 'System.Collections.Generic.List[string]'
    $jsonFiles = New-Object 'System.Collections.Generic.List[string]'
    foreach ($f in $files) {
        if ($f.EndsWith('.json', [System.StringComparison]::Ordinal)) { $jsonFiles.Add($f) }
        else { $problems.Add(('{0}: superuser placeholder outside a JSON file is not supported' -f $f)) }
    }
    if ($problems.Count -gt 0) { $script:StepFailure = Get-ProblemFailure $problems; return }
    $pairs = @(
        @('{INIT_SUPERUSER_EMAIL}', (ConvertTo-JsonStringContent $script:SuperuserEmail)),
        @('{INIT_SUPERUSER_PASSWORD}', (ConvertTo-JsonStringContent $script:SuperuserPassword))
    )
    $problems = Edit-ProjectFile -Files $jsonFiles -Pairs $pairs -LogSuffix ' (superuser credentials)' -Edited $script:SeededFiles
    if ($problems.Count -gt 0) { $script:StepFailure = Get-ProblemFailure $problems }
}

function Invoke-ToolsStep {
    $toolArgs = 'tool restore'
    if (Test-RepoFile 'src/backend/nuget.config') { $toolArgs = 'tool restore --configfile src/backend/nuget.config' }
    $null = Invoke-CommandSequence @(, @('dotnet', $toolArgs, $script:DotnetEnvironment))
}

function Invoke-RestoreStep {
    $null = Invoke-CommandSequence @(, @('dotnet', ('restore src/backend/{0}.slnx' -f $script:ProjectName), $script:DotnetEnvironment))
}

function Invoke-BuildStep {
    $null = Invoke-CommandSequence @(, @('dotnet', ('build src/backend/{0}.slnx -c Release --no-restore' -f $script:ProjectName), $script:DotnetEnvironment))
}

function Invoke-MigrationStep {
    $migRel = 'src/backend/{0}.Infrastructure/Persistence/Migrations' -f $script:ProjectName
    $migFull = Get-FullPath $migRel
    if ([System.IO.Directory]::Exists($migFull)) {
        try {
            foreach ($entry in (New-Object System.IO.DirectoryInfo($migFull)).GetFileSystemInfos()) {
                # A link entry is deleted as a link, never followed (as rm -rf in init.sh).
                Invoke-LinkSafeDelete -Entry $entry
                Write-InitLog ('remove {0}/{1}' -f $migRel, $entry.Name)
            }
        }
        catch {
            $script:StepFailure = Get-ProblemFailure @(('{0}: {1}' -f $migRel, $_.Exception.Message))
            return
        }
    }
    $n = $script:ProjectName
    $efArgs = 'ef migrations add Initial --project src/backend/{0}.Infrastructure --startup-project src/backend/{0}.WebApi --output-dir Persistence/Migrations --configuration Release --no-build' -f $n
    $null = Invoke-CommandSequence @(, @('dotnet', $efArgs, $script:DotnetEnvironment))
}

function Invoke-TestsStep {
    $null = Invoke-CommandSequence @(, @('dotnet', ('test src/backend/{0}.slnx -c Release --no-build' -f $script:ProjectName), $script:DotnetEnvironment))
}

function Invoke-VerifyStep {
    $tree = Get-RepoTree
    $renamed = (Test-StepPlanned 'rename')
    $checkPascal = $renamed -and -not (Test-ContainsOrdinal $script:ProjectName 'MyProject')
    $checkLower = $renamed -and -not (Test-ContainsOrdinal $script:LowerName 'myproject')
    $placeholders = New-Object 'System.Collections.Generic.List[string]'
    $stale = New-Object 'System.Collections.Generic.List[string]'
    $links = New-Object 'System.Collections.Generic.List[string]'
    $seeded = @(
        (ConvertTo-JsonStringContent $script:SuperuserEmail),
        (ConvertTo-JsonStringContent $script:SuperuserPassword))
    $tokens = @('{INIT_', 'MyProject', 'myproject') + $script:TemplateLinkMarkers
    $found = Find-TokenFile -Tokens $tokens -Tree $tree
    $scanFailed = $script:ScanFailed
    foreach ($rel in $found) {
        if (Test-CleanupPath $rel) { continue }
        $full = Get-FullPath $rel
        $text = $null
        try { $text = $script:Latin1.GetString([System.IO.File]::ReadAllBytes($full)) }
        catch {
            $scanFailed = $true
            Write-InitLog ('cannot read {0}: {1}' -f $rel, $_.Exception.Message)
            continue
        }
        if (Test-ContainsOrdinal $text '{INIT_') { $placeholders.Add($rel) }
        if ($checkPascal -or $checkLower) {
            $scan = $text
            if ($script:SeededFiles.Contains($rel)) {
                # 16.1: the seeded credentials may legitimately contain MyProject.
                try { $scan = (Read-ProjectText $full).Text } catch { $scan = $text }
                foreach ($v in $seeded) { if ($v) { $scan = $scan.Replace($v, '') } }
            }
            if (($checkPascal -and (Test-ContainsOrdinal $scan 'MyProject')) -or ($checkLower -and (Test-ContainsOrdinal $scan 'myproject'))) {
                $stale.Add($rel)
            }
        }
        foreach ($marker in $script:TemplateLinkMarkers) {
            if (Test-ContainsOrdinal $text $marker) { $links.Add($rel); break }
        }
    }
    if ($checkPascal -or $checkLower) {
        foreach ($p in (@($tree.Files) + @($tree.Dirs))) {
            if (Test-CleanupPath $p) { continue }
            $base = Get-BaseName $p
            if (($checkPascal -and (Test-ContainsOrdinal $base 'MyProject')) -or ($checkLower -and (Test-ContainsOrdinal $base 'myproject'))) {
                if (-not $stale.Contains($p)) { $stale.Add($p) }
            }
        }
    }
    if ($scanFailed) { $script:StepFailure = Get-ProblemFailure @('searching the files failed (see the log)'); return }
    foreach ($p in $placeholders) { Write-InitLog ('placeholder remains: ' + $p) }
    foreach ($p in $stale) { Write-InitLog ('stale reference: ' + $p) }
    $lines = New-Object 'System.Collections.Generic.List[string]'
    if ($placeholders.Count -gt 0) {
        $lines.Add(('  {{INIT_ placeholders remain in {0} file(s):' -f $placeholders.Count))
        foreach ($p in $placeholders) { $lines.Add('    ' + $p) }
        $lines.Add('  This is a bug in the template, not in your input.')
    }
    if ($stale.Count -gt 0) {
        if ($lines.Count -gt 0) { $lines.Add('') }
        $lines.Add(('  Stale MyProject references remain in {0} file(s):' -f $stale.Count))
        foreach ($p in $stale) { $lines.Add('    ' + $p) }
        $lines.Add('  This is a bug in the template, not in your input.')
    }
    if ($lines.Count -gt 0) {
        $script:StepFailure = @{ Kind = 'verify'; Lines = $lines.ToArray() }
    }
    elseif ($links.Count -gt 0) { $script:StepWarnings.Add(('Template links remain in: {0}' -f ($links -join ', '))) }
}

function Invoke-SelfDelete {
    param([string]$Full)
    for ($attempt = 0; $attempt -lt 6; $attempt++) {
        try {
            if (-not [System.IO.File]::Exists($Full)) { return $true }
            [System.IO.File]::Delete($Full)
            return $true
        }
        catch {
            if ($attempt -lt 5) { Start-Sleep -Seconds 1 }
        }
    }
    return $false
}

function Invoke-CleanupStep {
    $problems = New-Object 'System.Collections.Generic.List[string]'
    foreach ($item in $script:CleanupItems) {
        $rel = $item.Path
        $full = Get-FullPath $rel
        try {
            switch ($item.Kind) {
                'file' {
                    if (-not [System.IO.File]::Exists($full)) {
                        if ($item.Required) { $problems.Add(('{0}: not found' -f $rel)) } else { Write-InitLog ('skip {0} (not found)' -f $rel) }
                        break
                    }
                    if ($rel -ceq 'init.ps1') {
                        if (Invoke-SelfDelete -Full $full) { Write-InitLog 'remove init.ps1' }
                        else { Invoke-Ps1DeleteFallback -Full $full }
                        break
                    }
                    [System.IO.File]::Delete($full)
                    Write-InitLog ('remove ' + $rel)
                }
                'dir' {
                    # A junction or directory symlink counts as not found, as in init.sh.
                    # Links nested inside are deleted as links (Invoke-LinkSafeDelete).
                    $isDir = [System.IO.Directory]::Exists($full)
                    if ($isDir -and ((New-Object System.IO.DirectoryInfo($full)).Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { $isDir = $false }
                    if (-not $isDir) {
                        if ($item.Required) { $problems.Add(('{0}/: not found' -f $rel)) } else { Write-InitLog ('skip {0}/ (not found)' -f $rel) }
                        break
                    }
                    $guard = Get-DestructiveGuardError
                    if ($null -ne $guard) { $problems.Add(('{0}/: not removed, {1}' -f $rel, $guard)); break }
                    Invoke-LinkSafeDelete -Entry (New-Object System.IO.DirectoryInfo($full))
                    Write-InitLog ('remove {0}/' -f $rel)
                }
                'sessions' {
                    foreach ($doc in (Get-SessionDoc)) {
                        [System.IO.File]::Delete((Get-FullPath $doc))
                        Write-InitLog ('remove ' + $doc)
                    }
                }
            }
        }
        catch { $problems.Add(('{0}: {1}' -f $rel, $_.Exception.Message)) }
    }
    if ($problems.Count -gt 0) { $script:StepFailure = Get-ProblemFailure $problems }
}

# 10.1: init.ps1 is locked (Windows). The commit step records the deletion (git rm --cached
# after its git add -A, which would otherwise stage the still-present file again) and a
# detached process deletes the file once this one has exited.
function Invoke-Ps1DeleteFallback {
    param([string]$Full)
    Write-InitLog 'could not delete init.ps1 (locked); using the delayed delete'
    $script:Ps1DeleteWarning = 'Could not delete init.ps1 (locked): delete it by hand.'
    $script:StepWarnings.Add($script:Ps1DeleteWarning)
    try {
        $hostExe = (Get-Process -Id $PID).Path
        $escaped = [System.Management.Automation.Language.CodeGeneration]::EscapeSingleQuotedStringContent($Full)
        $cleanup = "Start-Sleep -Seconds 2; Remove-Item -LiteralPath '$escaped' -Force -ErrorAction SilentlyContinue"
        $encoded = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($cleanup))
        $startArgs = @{ FilePath = $hostExe; ArgumentList = @('-NoProfile', '-EncodedCommand', $encoded) }
        if ($env:OS -eq 'Windows_NT') { $startArgs.WindowStyle = 'Hidden' }
        $null = Start-Process @startArgs
    }
    catch { Write-InitLog ('delayed delete could not start: ' + $_.Exception.Message) }
}

function Invoke-CommitStep {
    $commands = New-Object 'System.Collections.Generic.List[object]'
    if ($script:Ps1DeleteWarning) {
        # init.ps1 is still on disk (locked): keep it out of the add (it may not even be readable)
        # and record its deletion instead.
        $commands.Add(@('git', 'add -A -- . :(exclude)init.ps1', $script:GitEnvironment))
        $commands.Add(@('git', 'rm --cached -q --ignore-unmatch -- init.ps1', $script:GitEnvironment))
    }
    else { $commands.Add(@('git', 'add -A', $script:GitEnvironment)) }
    $commands.Add(@('git', ('commit -m "chore: initialize {0} from the NETrock template"' -f $script:ProjectName), $script:GitEnvironment))
    $null = Invoke-CommandSequence $commands.ToArray()
}

# =============================================================================
# Summary and Aspire offer (section 11)
# =============================================================================

function Write-Summary {
    $n = $script:ProjectName
    $b = $script:BasePort
    $total = Format-Duration ((Get-Date) - $script:RunStart).TotalSeconds
    Write-Host ''
    Write-GlyphLine -Kind 'ok' -Text ('{0} is ready (initialized in {1})' -f $n, $total)
    Write-Host ''
    Write-Host 'Created'
    Write-Host ('  Solution    src/backend/{0}.slnx' -f $n)
    if ($script:Opt.NoMigration) { Write-Host '  Migration   skipped (-NoMigration)' }
    else { Write-Host ('  Migration   src/backend/{0}.Infrastructure/Persistence/Migrations (Initial)' -f $n) }
    if ($script:Opt.NoBuild) { Write-Host '  Tests       skipped (-NoBuild)' }
    else { Write-Host '  Tests       passed' }
    if ($script:Opt.NoCommit) {
        if ($script:BaselineShortSha) { Write-Host ('  Commit      {0} chore: import NETrock template' -f $script:BaselineShortSha); Write-Host '              not committed (-NoCommit): review with git status, then commit' }
        else { Write-Host '  Commit      not committed (-NoCommit): review with git status, then commit' }
    }
    else {
        $short = Get-FirstLine (Invoke-Git 'rev-parse --short=7 HEAD').Out
        $line = '{0} chore: initialize {1} from the NETrock template' -f $short, $n
        if ($script:BaselineShortSha) {
            Write-Host ('  Commit      {0} chore: import NETrock template' -f $script:BaselineShortSha)
            Write-Host ('              ' + $line)
        }
        else { Write-Host ('  Commit      ' + $line) }
    }
    Write-Host ('  Workspaces  {0}' -f (Get-WorkspacesText))
    Write-Host ''
    Write-Host 'Start the app (Docker must be running)'
    Write-Host ('  dotnet run --project src/backend/{0}.AppHost' -f $n)
    Write-Host ''
    Write-Host 'Then open'
    Write-Host ('  Frontend          http://localhost:{0}' -f $b)
    Write-Host ('  API reference     http://localhost:{0}/scalar' -f ($b + 2))
    Write-Host ('  MailPit           http://localhost:{0}' -f ($b + 8))
    Write-Host ('  pgAdmin           http://localhost:{0}' -f ($b + 3))
    Write-Host ('  Aspire dashboard  https://localhost:{0} (sign-in link is printed in the console)' -f ($b + 1))
    Write-Host ''
    Write-Host ('Dev-only login (seeded from src/backend/{0}.WebApi/appsettings.Development.json;' -f $n)
    Write-Host 'never use it outside local development)'
    Write-Host ('  Email      ' + $script:SuperuserEmail)
    if ($script:SuperuserPassword -ceq $script:DefaultPassword) { Write-Host ('  Password   ' + $script:DefaultPassword) }
    else { Write-Host '  Password   (as entered)' }
    Write-Host ''
    Write-Host 'Next'
    Write-Host '  docs/development.md       daily workflow and debugging'
    Write-Host '  docs/architecture.md      how the layers fit together'
    Write-Host '  docs/before-you-ship.md   checklist before any deployment'
    Write-Host '  CLAUDE.md                 conventions (also used by Claude Code)'
    Write-Host ''
    if ($script:Ps1DeleteWarning) { Write-GlyphLine -Kind 'warn' -Text $script:Ps1DeleteWarning }
    Write-Host ('Log: {0}' -f $script:LogPath)
}

function Invoke-AspireOffer {
    Disable-CtrlCCapture
    # Ctrl+C must reach the AppHost as a signal again (amendment 7), whatever the saved value was.
    try { [Console]::TreatControlCAsInput = $false } catch { $null = $_ }
    if (-not ($script:Interactive -and $script:StdoutIsTerminal -and -not $script:Opt.NoAspire -and -not $script:Opt.DryRun)) { return }
    $docker = Get-DockerState
    if ($docker.State -ne 'running') {
        Write-Host 'Docker is not running. Start it, then run the command above.'
        return
    }
    Write-Host ''
    $answer = Read-YesNo 'Start the app now? [Y/n] '
    if ($answer -ne $true) { return }
    Write-Host 'Starting Aspire (Ctrl+C stops it)...'
    $dotnet = Resolve-Exe 'dotnet'
    if ($null -eq $dotnet) { return }
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $dotnet.File run --project ('src/backend/{0}.AppHost' -f $script:ProjectName) }
    finally { $ErrorActionPreference = $previous }
}

# =============================================================================
# Main
# =============================================================================

# Emits the GNU spellings among the raw process arguments after the script path (-File start only).
function Get-FileModeGnuArgument {
    param([string]$ScriptPath)
    $raw = @()
    try { $raw = @([System.Environment]::GetCommandLineArgs()) } catch { return }
    $start = -1
    for ($i = 0; $i -lt $raw.Count; $i++) {
        $full = ''
        try { $full = [System.IO.Path]::GetFullPath([string]$raw[$i]) } catch { continue }
        if (Test-SamePath $full $ScriptPath) { $start = $i + 1; break }
    }
    if ($start -lt 0) { return }
    $valueFlags = @('-name', '-n', '-port', '-p', '-email', '-e', '-password')
    for ($i = $start; $i -lt $raw.Count; $i++) {
        $a = [string]$raw[$i]
        if ($i -gt $start -and $valueFlags -contains ([string]$raw[$i - 1]).ToLowerInvariant()) { continue }
        $flag = ($a -split '[=:]', 2)[0]
        foreach ($pair in $script:GnuFlagMap) {
            if ($flag -ceq $pair[0]) { $a; break }
        }
    }
}

function Read-Argument {
    if ($script:ArgHelp) {
        Write-Host $script:HelpText
        Exit-Init 0
    }
    # A -Name, -Port or -Email value that starts with '-' or '/' is a flag, not a value, as in
    # bash (2.2). -Password is exempt: a password may start with '-'.
    $leading = @()
    foreach ($pair in @(@($script:BoundName, $script:ArgName), @($script:BoundPort, $script:ArgPort), @($script:BoundEmail, $script:ArgEmail))) {
        $v = [string]$pair[1]
        if ($pair[0] -and $v -and ($v.StartsWith('-', [System.StringComparison]::Ordinal) -or $v.StartsWith('/', [System.StringComparison]::Ordinal))) {
            $leading += $v
        }
    }
    $offenders = @($leading) + @($script:ArgExtra)
    if ($offenders.Count -gt 0) {
        $a = [string]$offenders[0]
        if ($a.StartsWith('-', [System.StringComparison]::Ordinal) -or $a.StartsWith('/', [System.StringComparison]::Ordinal)) {
            $flag = ($a -split '[=:]', 2)[0]
            $hint = ''
            foreach ($pair in $script:GnuFlagMap) {
                if ($flag -ceq $pair[0]) { $hint = ' (in PowerShell use {0})' -f $pair[1] }
            }
            # Print only the flag part: a value after '=' or ':' may be a password.
            Write-UsageError @(('Unknown option: {0}{1}' -f $flag, $hint), 'Run .\init.ps1 -Help for usage.')
        }
        Write-UsageError @(('Unexpected argument: {0} (did you mean -Name {0}?)' -f $a))
    }
}

function Initialize-Mode {
    $script:StdoutIsTerminal = $false
    try { $script:StdoutIsTerminal = -not [Console]::IsOutputRedirected } catch { $script:StdoutIsTerminal = $false }
    $inputTerminal = $false
    if ($Host.Name -ne 'Windows PowerShell ISE Host') {
        try { $inputTerminal = -not [Console]::IsInputRedirected } catch { $inputTerminal = $false }
    }
    $script:Interactive = $inputTerminal -and -not $script:Opt.Yes
    $script:Fancy = $script:StdoutIsTerminal -and -not $env:NO_COLOR -and -not $env:CI -and ($env:TERM -ne 'dumb')
    try { $script:UnicodeGlyphs = ([Console]::OutputEncoding.CodePage -eq 65001) } catch { $script:UnicodeGlyphs = $false }

    if ($script:Opt.Yes -and -not $script:NameGiven) {
        Write-UsageError @('-Yes needs -Name. Example: .\init.ps1 -Name Acme -Yes')
    }
    if (-not $script:Interactive) {
        if (-not $script:Opt.Yes -and -not $script:Opt.DryRun) {
            Write-UsageError @('No interactive terminal. To run unattended, pass -Yes and -Name, for example: .\init.ps1 -Name Acme -Yes')
        }
        if ($script:Opt.DryRun -and -not $script:NameGiven) {
            Write-UsageError @('-DryRun without a terminal needs -Name.')
        }
    }
}

# Runs before Initialize-Mode: invalid flag values exit right after parsing (3.1 step 5).
function Initialize-Value {
    $script:NameGiven = $script:BoundName
    $script:PortGiven = $script:BoundPort
    $script:EmailGiven = $script:BoundEmail
    $script:WorkspacesGiven = $script:ArgMultitenancy
    if ($script:WorkspacesGiven) { $script:Workspaces = 'multiple' }
    if ($script:NameGiven) {
        $err = Get-NameError $script:ArgName
        if ($null -ne $err) { Write-UsageError @(('Invalid -Name: ' + $err), 'Run .\init.ps1 -Help for usage.') }
        $script:ProjectName = $script:ArgName
    }
    $script:BasePort = [int]$script:DefaultPort
    if ($script:PortGiven) {
        $err = Get-PortError $script:ArgPort
        if ($null -ne $err) { Write-UsageError @(('Invalid -Port: ' + $err), 'Run .\init.ps1 -Help for usage.') }
        $script:BasePort = [int]$script:ArgPort
    }
    $script:SuperuserEmail = $script:DefaultEmail
    if ($script:EmailGiven) {
        $err = Get-EmailError $script:ArgEmail
        if ($null -ne $err) { Write-UsageError @(('Invalid -Email: ' + $err), 'Run .\init.ps1 -Help for usage.') }
        $script:SuperuserEmail = $script:ArgEmail
    }
    $script:SuperuserPassword = $script:DefaultPassword
    $script:PasswordSource = 'default'
    $envPassword = [System.Environment]::GetEnvironmentVariable($script:PasswordEnvVar)
    if ($script:BoundPassword) {
        $err = Get-PasswordError $script:ArgPassword
        if ($null -ne $err) { Write-UsageError @(('Invalid -Password: ' + $err), 'Run .\init.ps1 -Help for usage.') }
        $script:SuperuserPassword = $script:ArgPassword
        $script:PasswordSource = 'flag'
    }
    elseif ($envPassword) {
        $err = Get-PasswordError $envPassword
        if ($null -ne $err) { Write-UsageError @(('Invalid {0}: {1}' -f $script:PasswordEnvVar, $err), 'Run .\init.ps1 -Help for usage.') }
        $script:SuperuserPassword = $envPassword
        $script:PasswordSource = 'env'
    }
}

function Invoke-Preflight {
    Write-Host 'NETrock project initialization'
    Write-Host ''
    Write-Heading 'Checking prerequisites'
    $layoutOk = Test-TemplateLayout
    if (-not $layoutOk) {
        Write-Host ''
        Write-Host ('Preflight failed: {0} problem(s). Nothing was changed.' -f $script:CrossCount)
        Exit-Init 3
    }
    $gitOk = Test-GitState
    $migration = -not $script:Opt.NoMigration
    $build = (-not $script:Opt.NoBuild) -or $migration
    $commitWillHappen = (-not $script:HasCommits) -or (-not $script:Opt.NoCommit)
    if ($gitOk -and $commitWillHappen -and $null -ne (Resolve-Exe 'git')) { Test-GitIdentity }
    if ($build) { Test-DotnetSdk }
    Test-Node
    Test-Pnpm
    if ($migration) { Test-EfManifest }
    if ($script:Interactive -and $script:StdoutIsTerminal -and -not $script:Opt.NoAspire -and -not $script:Opt.DryRun) { Test-Docker }
    if ($script:CrossCount -gt 0) {
        Write-Host ''
        Write-Host ('Preflight failed: {0} problem(s). Nothing was changed.' -f $script:CrossCount)
        Exit-Init 3
    }

    if ($script:Interactive) {
        if (-not ($script:NameGiven -and $script:PortGiven -and $script:EmailGiven -and $script:WorkspacesGiven) -or $script:PasswordSource -eq 'default') { Write-Host '' }
        Read-Input
    }
    $script:LowerName = $script:ProjectName.ToLowerInvariant()
    $script:Slug = Get-Slug $script:ProjectName
    Initialize-Step

    Write-Host ''
    Write-Heading 'Checking inputs'
    Write-Row 'ok' ('Project name {0} (slug {1})' -f $script:ProjectName, $script:Slug)
    $tree = Get-RepoTree
    $plan = Get-RenamePlan $tree
    if (Test-StepPlanned 'rename') { Test-RenameTarget $plan }
    Test-Port
    Write-Row 'ok' ('Dev superuser {0}' -f $script:SuperuserEmail) -LogText 'Dev superuser (redacted)'
    Write-Row 'ok' 'Dev superuser password meets the backend policy'
    if ($script:CrossCount -gt 0) {
        Write-Host ''
        Write-Host ('Preflight failed: {0} problem(s). Nothing was changed.' -f $script:CrossCount)
        Exit-Init 3
    }
    return @{ Tree = $tree; Plan = $plan }
}

function Initialize-DevelopmentSecrets {
    $id = "netrock-$script:UserSecretsId"
    $secrets = @{
        'Authentication:Jwt:Key' = Get-RandomSecret
        'Authentication:ExternalProviders:EncryptionKey' = Get-RandomSecret
        'Assistant:EncryptionKey' = Get-RandomSecret
    }
    foreach ($value in $secrets.Values) {
        if ($value -cnotmatch '^[A-Za-z0-9]{64}\z') { return $false }
    }
    $secrets['Assistant:Enabled'] = 'true'
    $json = ConvertTo-Json -InputObject $secrets -Compress
    if (-not $script:OnWindows) {
        $json | dotnet user-secrets set --id $id *> $null
        return ($LASTEXITCODE -eq 0)
    }

    # Windows PowerShell 5.1 cannot reliably pipe the JSON to dotnet. Use the
    # .NET User Secrets location and never replace an existing project's key.
    if (-not $env:APPDATA -or -not [IO.Path]::IsPathRooted($env:APPDATA)) { return $false }
    $dir = [IO.Path]::GetFullPath([IO.Path]::Combine($env:APPDATA, 'Microsoft', 'UserSecrets', $id))
    $sep = [IO.Path]::DirectorySeparatorChar
    $root = $script:RepoRoot.TrimEnd($sep) + $sep
    if (($dir + $sep).StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { return $false }
    $null = [IO.Directory]::CreateDirectory($dir)
    $path = [IO.Path]::Combine($dir, 'secrets.json')
    $stream = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $bytes = $script:Utf8NoBom.GetBytes($json)
        $stream.Write($bytes, 0, $bytes.Length)
    }
    finally { $stream.Dispose() }
    return $true
}

function Invoke-Main {
    Read-Argument
    Initialize-Value
    Initialize-Mode
    $pre = Invoke-Preflight

    $candidateLog = ''
    if (-not $script:Opt.DryRun) { $candidateLog = Get-LogCandidatePath }
    Write-Plan -RenamePlan $pre.Plan -Tree $pre.Tree -LogPath $candidateLog

    if ($script:Opt.DryRun) {
        Write-Host ''
        Write-Host 'Dry run complete. Nothing was changed.'
        Exit-Init 0
    }
    if ($script:Interactive) {
        Write-Host ''
        $answer = Read-YesNo 'Proceed? [Y/n] '
        if ($null -eq $answer) { Write-UsageError @('Input ended before all answers were given. To run unattended, pass -Yes and -Name.') }
        if (-not $answer) {
            Write-Host 'Aborted. Nothing was changed.'
            Exit-Init 4
        }
    }

    # ---- Execute ----
    Initialize-Log -Path $candidateLog
    $script:EmptyStdinPath = [System.IO.Path]::Combine([System.IO.Path]::GetDirectoryName($script:LogPath), ('netrock-init-{0}.stdin' -f [guid]::NewGuid().ToString('N').Substring(0, 12)))
    [System.IO.File]::WriteAllBytes($script:EmptyStdinPath, (New-Object byte[] 0))
    Write-Host ''
    Write-Host ('Initializing (log: {0})' -f $script:LogPath)
    $script:RunStart = Get-Date
    $script:Phase = 'execute'
    Enable-CtrlCCapture
    Enable-SignalCapture

    Invoke-Step 'baseline' { Invoke-BaselineStep }
    Write-InitLog ('baseline: {0} on {1}' -f $script:StartSha, (Get-BranchText))
    Invoke-Step 'identity' { Invoke-IdentityStep }
    Invoke-Step 'rename' { Invoke-RenameStep }
    Invoke-Step 'configure' { Invoke-ConfigureStep }
    Invoke-Step 'seed' { Invoke-SeedStep }
    Invoke-Step 'tools' { Invoke-ToolsStep }
    Invoke-Step 'restore' { Invoke-RestoreStep }
    Invoke-Step 'build' { Invoke-BuildStep }
    Invoke-Step 'migration' { Invoke-MigrationStep }
    Invoke-Step 'tests' { Invoke-TestsStep }
    Invoke-Step 'verify' { Invoke-VerifyStep }
    Invoke-Step 'cleanup' { Invoke-CleanupStep }
    $script:Phase = 'commit'
    Invoke-Step 'commit' { Invoke-CommitStep }

    $script:Phase = 'done'
    Disable-SignalCapture
    $script:ResultText = 'success'
    $script:ExitCode = 0
    Write-InitLog ''
    Write-InitLog 'result: success'
    # Only after successful initialization. Keep the key out of argv and the step log.
    try { $configured = Initialize-DevelopmentSecrets }
    catch { $configured = $false }
    if ($configured) {
        Write-Host 'Development assistant ready for setup in Platform > Assistant. Chat is off.'
    }
    else {
        Write-Host 'Could not save development User Secrets. Local authentication uses development defaults and the assistant stays off. See docs/development.md.'
    }
    Write-Summary
    Invoke-AspireOffer
}

# Interrupt without a console key (Ctrl+C stopped the pipeline): the finally block
# lands here with no recorded exit code.
function Invoke-InterruptFallback {
    switch ($script:Phase) {
        'preflight' {
            Write-Host ''
            Write-Host 'Interrupted. Nothing was changed.'
        }
        'execute' {
            Invoke-ProcessTreeKill $script:ChildProcess
            $title = ''
            if ($null -ne $script:CurrentStep) {
                $title = $script:CurrentStep.Title
                Write-Host ''
                Write-Host ('Interrupted during [{0}/{1}] {2}.' -f $script:CurrentStep.Index, $script:Steps.Count, $title)
            }
            Write-InitLog 'interrupted'
            if ($script:StartSha) { Invoke-Recovery -FailedTitle $title }
            elseif (Undo-RepositoryCreation) { Write-Host 'Removed the git repository this run created. Nothing else was changed.' }
            Write-InitLog 'result: interrupted'
        }
        'commit' {
            Invoke-ProcessTreeKill $script:ChildProcess
            if ($null -ne $script:CurrentStep) {
                Write-Host ''
                Write-Host ('Interrupted during [{0}/{1}] {2}.' -f $script:CurrentStep.Index, $script:Steps.Count, $script:CurrentStep.Title)
            }
            Write-InitLog 'interrupted during the commit'
            Write-CommitFailureHelp
            Write-InitLog 'result: interrupted'
        }
    }
}

# Bound values are copied here because functions cannot see $PSBoundParameters of the script.
$script:BoundName = $PSBoundParameters.ContainsKey('Name')
$script:BoundPort = $PSBoundParameters.ContainsKey('Port')
$script:BoundEmail = $PSBoundParameters.ContainsKey('Email')
$script:BoundPassword = $PSBoundParameters.ContainsKey('Password')
$script:ArgName = [string]$Name
$script:ArgPort = [string]$Port
$script:ArgEmail = [string]$Email
$script:ArgPassword = [string]$Password
$script:ArgHelp = [bool]$Help
$script:ArgMultitenancy = [bool]$Multitenancy
$script:ArgExtra = @()
if ($null -ne $ExtraArgs) { $script:ArgExtra = @($ExtraArgs) }
# Started with -File (powershell.exe -File init.ps1 --name Acme): the host turns "--name"
# into the parameter -name before the binder runs, so it never reaches $ExtraArgs. Read the
# raw process arguments instead so GNU spellings still get the usage error of section 2.2.
$script:StartedWithFile = -not $MyInvocation.Line
if ($script:StartedWithFile) { $script:ArgExtra = @(Get-FileModeGnuArgument $PSCommandPath) + $script:ArgExtra }

$savedProcessDir = [System.Environment]::CurrentDirectory
$pushed = $false
try {
    Push-Location -LiteralPath $script:RepoRoot
    $pushed = $true
    [System.Environment]::CurrentDirectory = $script:RepoRoot
    Invoke-Main
    if ($null -eq $script:ExitCode) { $script:ExitCode = 0 }
}
catch {
    if (-not (Test-ExitSignal $_)) {
        $line = 0
        if ($null -ne $_.InvocationInfo) { $line = $_.InvocationInfo.ScriptLineNumber }
        $message = $_.Exception.Message
        $script:ExitCode = 1
        Write-Host ''
        Write-Host ('Internal error: {0} (line {1})' -f $message, $line)
        Write-InitLog ('internal error: {0} (line {1})' -f $message, $line)
        if ($script:Phase -eq 'execute') {
            $failed = ''
            if ($null -ne $script:CurrentStep) { $failed = $script:CurrentStep.Title }
            try {
                if ($script:StartSha) { Invoke-Recovery -FailedTitle $failed -NoRetry }
                elseif (Undo-RepositoryCreation) { Write-Host 'Removed the git repository this run created. Nothing else was changed.' }
            }
            catch { Write-Host ('Rollback error: ' + $_.Exception.Message) }
        }
        elseif ($script:Phase -eq 'commit') {
            try { Write-CommitFailureHelp } catch { Write-InitLog ('commit help error: ' + $_.Exception.Message) }
        }
        Write-Host 'Please report this to the template maintainers and attach the log file.'
        $script:ResultText = 'failed (exit 1)'
    }
}
finally {
    $stoppedByInterrupt = ($null -eq $script:ExitCode)
    if ($stoppedByInterrupt) {
        try { Invoke-InterruptFallback } catch { Write-Host ('Rollback error: ' + $_.Exception.Message) }
    }
    elseif ($script:ResultText -and $script:ResultText -ne 'success') {
        Write-InitLog ('result: ' + $script:ResultText)
    }
    Disable-CtrlCCapture
    Disable-SignalCapture
    if ($script:IgnoreGitDir) {
        try { if ([System.IO.Directory]::Exists($script:IgnoreGitDir)) { [System.IO.Directory]::Delete($script:IgnoreGitDir, $true) } } catch { $null = $_ }
    }
    if ($script:EmptyStdinPath) {
        try { if ([System.IO.File]::Exists($script:EmptyStdinPath)) { [System.IO.File]::Delete($script:EmptyStdinPath) } } catch { $null = $_ }
    }
    try { [System.Environment]::CurrentDirectory = $savedProcessDir } catch { $null = $_ }
    if ($pushed) { Pop-Location }
    # Ctrl+C stopped the pipeline: the exit below is never reached and an exit statement
    # here is ignored in an advanced script, so pwsh -File would report success (0). The
    # process belongs to this script only when started with -File; never end a user's session.
    if ($stoppedByInterrupt) {
        $global:LASTEXITCODE = 130
        if ($script:StartedWithFile) { [System.Environment]::Exit(130) }
    }
}
exit $script:ExitCode
