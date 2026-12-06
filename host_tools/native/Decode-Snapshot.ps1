<#
.SYNOPSIS
Shows the firmware source and decoded value of each DEBUG_INFO snapshot word.
.DESCRIPTION
Pass the source file used to build the firmware that generated the log. With no
LogPath, the script lists the mapping only. It reads the indexed assignments,
fixed-size motor loop and FDCAN snapshot helper used by the recorder examples.
First limits how many records are shown per channel (1 by default, 0 for all).
.EXAMPLE
.\Decode-Snapshot.ps1 -FirmwareSource ..\..\User_add\USB\Task\log_task.c -LogPath E:\Rb11.txt -Channel imu
.EXAMPLE
.\Decode-Snapshot.ps1 -FirmwareSource ..\..\User_add\SPI\Task\log_task.c -Channel task
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$FirmwareSource,
    [string]$LogPath,
    [string]$Channel,
    [uint32]$Sequence,
    [ValidateRange(0, 47)]
    [int]$Word,
    [ValidateRange(0, [int]::MaxValue)]
    [int]$First = 1,
    [switch]$AsJson
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$wordCount = 48
$filterWord = $PSBoundParameters.ContainsKey('Word')
$filterSequence = $PSBoundParameters.ContainsKey('Sequence')
$culture = [Globalization.CultureInfo]::InvariantCulture

function Get-Block {
    param([string]$Text, [int]$Open)
    $depth = 0
    foreach ($brace in [regex]::Matches($Text.Substring($Open), '[{}]')) {
        if ($brace.Value -eq '{') {
            $depth++
        } else {
            $depth--
        }
        if ($depth -eq 0) {
            return [pscustomobject]@{
                Text = $Text.Substring($Open + 1, $brace.Index - 1)
                End = $Open + $brace.Index + 1
            }
        }
    }
    throw 'Unclosed block in snapshot source.'
}

function Add-Assignments {
    param([string]$Code, [hashtable]$Fields, [hashtable]$CanInputs, [int]$Iteration = -1)
    foreach ($statement in $Code.Split(';')) {
        if ([string]::IsNullOrWhiteSpace($statement)) { continue }
        $write = [regex]::Match($statement, '^\s*w\s*\[\s*(?:(?<slot>\d+)|i\s*\*\s*(?<stride>\d+)\s*\+\s*(?<offset>\d+))\s*\]\s*=\s*(?<source>.+?)\s*$', 'Singleline')
        if (!$write.Success) { throw "Unsupported snapshot statement: $($statement.Trim())" }

        if ($write.Groups['slot'].Success) {
            $index = [int]$write.Groups['slot'].Value
        } else {
            if ($Iteration -lt 0) { throw 'A loop index was used outside the supported motor loop.' }
            $index = $Iteration * [int]$write.Groups['stride'].Value + [int]$write.Groups['offset'].Value
        }
        if ($index -ge $wordCount -or $Fields.ContainsKey($index)) {
            throw "Out-of-range or duplicate snapshot assignment w[$index]."
        }

        $source = $write.Groups['source'].Value.Trim()
        $cast = [regex]::Match($source, '^\(uint32_t\)\s*\((?<inner>.*)\)$', 'Singleline')
        if ($cast.Success) { $source = $cast.Groups['inner'].Value.Trim() }
        $floatBits = [regex]::Match($source, '^(?:log|debug)_float_bits\((?<inner>.*)\)$', 'Singleline')
        if ($floatBits.Success) { $source = $floatBits.Groups['inner'].Value.Trim() }
        if ($Iteration -ge 0) { $source = [regex]::Replace($source, '\bi\b', [string]$Iteration) }

        $buffer = [regex]::Match($source, '^(?<name>\w+)\[(?<index>\d+)\]$')
        if ($buffer.Success -and $CanInputs.ContainsKey($buffer.Groups['name'].Value)) {
            $can = $CanInputs[$buffer.Groups['name'].Value]
            $registerIndex = [int]$buffer.Groups['index'].Value
            if ($registerIndex -ge $can.Count -or !$canRegisters.ContainsKey($registerIndex)) {
                throw "Unknown FDCAN word in $source."
            }
            $source = $can.Peripheral + '->' + $canRegisters[$registerIndex]
        }
        $Fields.Add($index, [pscustomobject]@{ Source = $source; Float = $floatBits.Success })
    }
}

$sourcePath = (Resolve-Path -LiteralPath $FirmwareSource).ProviderPath
$sourceText = [IO.File]::ReadAllText($sourcePath)
$sourceText = [regex]::Replace($sourceText, '(?s)/\*.*?\*/|//[^\r\n]*', ' ')
$tagsDeclaration = [regex]::Match($sourceText, '\btags\s*\[[^\]]+\]\s*=\s*\{(?<tags>[^{}]+)\}')
$snapshotFunction = [regex]::Match($sourceText, '\b(?:log|debug)_snapshot\s*\(\s*uint8_t\s+channel\s*,\s*uint32_t\s*\*\s*w\s*\)\s*\{')
if (!$tagsDeclaration.Success -or !$snapshotFunction.Success) {
    throw 'Could not find the tags array and log_snapshot() or debug_snapshot() in this source file.'
}
$tags = @([regex]::Matches($tagsDeclaration.Groups['tags'].Value, '"([\w-]+)"') | ForEach-Object { $_.Groups[1].Value })
if (!$tags.Count -or @($tags | Select-Object -Unique).Count -ne $tags.Count) {
    throw 'The snapshot tags must be unique string literals.'
}

$canRegisters = @{}
$canFunction = [regex]::Match($sourceText, '\b(?:log|debug)_fdcan_snapshot\s*\([^)]*\)\s*\{')
if ($canFunction.Success) {
    $canCode = (Get-Block $sourceText ($canFunction.Index + $canFunction.Length - 1)).Text
    foreach ($write in [regex]::Matches($canCode, '\bwords\[(\d+)\]\s*=\s*can->(\w+)\s*;')) {
        $canRegisters.Add([int]$write.Groups[1].Value, $write.Groups[2].Value)
    }
}

$snapshotCode = (Get-Block $sourceText ($snapshotFunction.Index + $snapshotFunction.Length - 1)).Text
$switchStart = [regex]::Match($snapshotCode, '^\s*switch\s*\(\s*channel\s*\)\s*\{')
if (!$switchStart.Success) { throw 'Expected switch(channel) at the start of the snapshot function.' }
$switchBlock = Get-Block $snapshotCode ($switchStart.Length - 1)
$casePattern = '(?ms)^\s*case\s+(?<channel>\d+)[uU]?\s*:\s*(?<code>.*?)(?=^\s*(?:case\s+|default\s*:)|\z)'
$fieldsByChannel = @{}
foreach ($case in [regex]::Matches($switchBlock.Text, $casePattern)) {
    $channelId = [int]$case.Groups['channel'].Value
    if ($channelId -ge $tags.Count -or $fieldsByChannel.ContainsKey($channelId)) {
        throw "Out-of-range or duplicate snapshot channel $channelId."
    }
    $code = $case.Groups['code'].Value.Trim()
    if ($code -notmatch '\bbreak\s*;\s*$') { throw "Expected a break in channel $channelId." }
    $code = [regex]::Replace($code, '\bbreak\s*;\s*$', '').Trim()
    if ($code.StartsWith('{') -and $code.EndsWith('}')) { $code = $code.Substring(1, $code.Length - 2) }

    $canInputs = @{}
    $callPattern = '(?:log|debug)_fdcan_snapshot\(\s*(?<instance>\w+\.Instance)\s*,\s*(?<buffer>\w+)\s*,\s*(?<count>\d+)[uU]?\s*\)\s*;'
    foreach ($call in [regex]::Matches($code, $callPattern)) {
        $canInputs.Add($call.Groups['buffer'].Value, [pscustomobject]@{
            Peripheral = $call.Groups['instance'].Value
            Count = [int]$call.Groups['count'].Value
        })
    }
    if ($canInputs.Count) {
        $code = [regex]::Replace($code, $callPattern, '')
        $code = [regex]::Replace($code, '\buint32_t\s+\w+\[\d+\](?:\s*,\s*\w+\[\d+\])*\s*;', '').Trim()
    }

    $fields = @{}
    $loopPattern = '^\s*for\s*\(\s*uint8_t\s+i\s*=\s*0[uU]?\s*;\s*i\s*<\s*(?<count>\d+)[uU]?\s*;\s*i\+\+\s*\)\s*\{(?<code>.*)\}\s*$'
    $loop = [regex]::Match($code, $loopPattern, 'Singleline')
    if ($loop.Success) {
        $iterations = [int]$loop.Groups['count'].Value
        if ($iterations -gt $wordCount) { throw "Too many loop iterations in channel $channelId." }
        for ($i = 0; $i -lt $iterations; $i++) {
            Add-Assignments $loop.Groups['code'].Value $fields $canInputs $i
        }
    } else {
        Add-Assignments $code $fields $canInputs
    }
    Add-Assignments $snapshotCode.Substring($switchBlock.End) $fields @{}
    $fieldsByChannel.Add($channelId, $fields)
}

if ($fieldsByChannel.Count -ne $tags.Count) { throw 'Each snapshot tag must have an explicit case.' }
if ($Channel -and $Channel -notin $tags) { throw "Unknown channel '$Channel'. Available: $($tags -join ', ')." }
$selection = if ($filterWord) { $Word } else { 0..($wordCount - 1) }
$unassigned = if ($sourceText -match '\bwords\s*\[\s*48\s*\]\s*=\s*\{\s*0[uU]?\s*\}') { '(zero padding)' } else { '(unmapped)' }

function Show-Snapshot {
    param([int]$ChannelId, [string[]]$Words, [string]$Caption)
    Write-Output $Caption
    foreach ($index in $selection) {
        $field = $fieldsByChannel[$ChannelId][$index]
        $name = if ($null -ne $field) { $field.Source } else { $unassigned }
        if ($Words.Count) {
            $raw = $Words[$index].ToUpperInvariant()
            $bits = [Convert]::ToUInt32($raw, 16)
            $value = if ($null -ne $field -and $field.Float) {
                [BitConverter]::ToSingle([BitConverter]::GetBytes($bits), 0).ToString('R', $culture) + ' (float32)'
            } else {
                $bits.ToString($culture) + ' (u32)'
            }
            Write-Output ('  w[{0,2}]  0x{1}  {2,-24} {3}' -f $index, $raw, $value, $name)
        } else {
            $type = if ($null -ne $field -and $field.Float) { 'float32' } else { 'u32' }
            Write-Output ('  w[{0,2}]  {1,-7}  {2}' -f $index, $type, $name)
        }
    }
}

if ($AsJson) {
    $schema = foreach ($id in 0..($tags.Count - 1)) {
        $fields = New-Object 'object[]' $wordCount
        for ($index = 0; $index -lt $wordCount; $index++) {
            $field = $fieldsByChannel[$id][$index]
            if ($null -ne $field) {
                $fields[$index] = $field
            } elseif ($unassigned -eq '(zero padding)') {
                $fields[$index] = @{ Source = '(zero padding)'; Float = $false }
            }
        }
        @{ Id = $id; Tag = $tags[$id]; Fields = $fields }
    }
    @{ Channels = @($schema) } | ConvertTo-Json -Depth 5 -Compress
    return
}
Write-Output "Firmware source: $sourcePath"
if (!$LogPath) {
    for ($channelId = 0; $channelId -lt $tags.Count; $channelId++) {
        if (!$Channel -or $tags[$channelId] -eq $Channel) {
            Show-Snapshot $channelId @() "[$($tags[$channelId])] ch=$channelId"
        }
    }
    return
}

$logFile = (Resolve-Path -LiteralPath $LogPath).ProviderPath
$linePattern = [regex]'^\s*(?:(?<stamp>\d{4}-\d{2}:\d{2}:\d{2}|\d+)\s+)?(?:INFO:\s*)?\[(?<tag>[\w-]+)\]\s+tick=(?<tick>\d+)\s+seq=(?<seq>\d+)\s+ch=(?<ch>\d+)\s+n=(?<n>\d+)\s+w=(?<words>\S*)\s*$'
$shown = @{}
$lineNumber = 0
$invalid = 0
$reader = [IO.StreamReader]::new($logFile, [Text.Encoding]::UTF8, $true)
try {
    while ($null -ne ($line = $reader.ReadLine())) {
        $lineNumber++
        $record = $linePattern.Match($line)
        if (!$record.Success) { continue }
        $tag = $record.Groups['tag'].Value
        if ($Channel -and $tag -ne $Channel) { continue }
        if ($filterSequence -and $record.Groups['seq'].Value -ne [string]$Sequence) { continue }

        $channelId = 0
        $words = $record.Groups['words'].Value.Split('/')
        if (![int]::TryParse($record.Groups['ch'].Value, [ref]$channelId) -or
            !$fieldsByChannel.ContainsKey($channelId) -or $tags[$channelId] -cne $tag -or
            $record.Groups['n'].Value -ne [string]$wordCount -or $words.Count -ne $wordCount -or
            @($words -notmatch '^[0-9A-Fa-f]{8}$').Count -ne 0) {
            $invalid++
            if ($invalid -le 5) { Write-Warning "Invalid snapshot at line $lineNumber (tag, channel or word count/format)." }
            continue
        }
        if ($First -and $shown[$channelId] -ge $First) { continue }
        $shown[$channelId]++
        $caption = 'Line {0}  {1}  [{2}] ch={3} tick={4} seq={5}' -f $lineNumber, $record.Groups['stamp'].Value,
            $tag, $channelId, $record.Groups['tick'].Value, $record.Groups['seq'].Value
        Show-Snapshot $channelId $words $caption
        $channelsWanted = if ($Channel) { 1 } else { $tags.Count }
        if ($First -and $shown.Count -eq $channelsWanted -and @($shown.Values | Where-Object { $_ -lt $First }).Count -eq 0) { break }
    }
} finally {
    $reader.Dispose()
}
if ($invalid -gt 5) { Write-Warning "$invalid invalid snapshots encountered." }
if (!$shown.Count) { Write-Warning 'No matching snapshots in this log.' }
