#requires -version 5.1
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory, ParameterSetName = 'Install')][switch]$Install,
    [Parameter(Mandatory, ParameterSetName = 'Remove')][switch]$Remove,
    [Parameter(Mandatory)][guid]$Endpoint,
    [switch]$ShowResult
)

$ErrorActionPreference = 'Stop'
$apo = '{5D171204-D7B1-4C6D-9980-31C8BCD96497}'
$fxId = '{d04e05a6-594b-4fb6-a80d-01af5eed7d1d}'
$endpointFx = "$fxId,15"
$legacyFx = "$fxId,7"
$association = "$fxId,0"
$modeKey = '{d3993a3f-99c2-4402-b5ec-a92a0367664b},7'
$disableKey = '{1e99d4a8-6f5d-4170-a207-ae86976df3f6},0'
$publicDisableKey = '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5'
$formFactor = '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},0'
$target = 'SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture\' + $Endpoint.ToString('B')
$modes = @(
    '{C18E2F7E-933D-4965-B7D1-1EEF228D2AF3}',
    '{98951333-B9CD-48B1-A0A3-FF40682D73F7}'
)
$keys = @($endpointFx, $association, $modeKey, $disableKey, $publicDisableKey)

function Read-Setting($Key, [string]$Name) {
    if ($null -eq $Key -or $Key.GetValueNames() -notcontains $Name) { return $null }
    return [pscustomobject]@{ Kind = $Key.GetValueKind($Name).ToString(); Value = $Key.GetValue($Name) }
}

function Write-Setting($Key, [string]$Name, $Setting) {
    if ($null -eq $Setting) {
        $Key.DeleteValue($Name, $false)
        return
    }

    $value = switch ($Setting.Kind) {
        'MultiString' { ,([string[]]@($Setting.Value)) }
        'DWord' { [int]$Setting.Value }
        'String' { [string]$Setting.Value }
        default { throw "Unsupported value type for $Name" }
    }
    $Key.SetValue($Name, $value, [Microsoft.Win32.RegistryValueKind]$Setting.Kind)
}

function Same-Setting($Left, $Right) {
    return (ConvertTo-Json -Compress -InputObject $Left) -eq (ConvertTo-Json -Compress -InputObject $Right)
}

function Show-Result([string]$Message, [bool]$Success) {
    if ($ShowResult) {
        Add-Type -AssemblyName PresentationFramework
        $icon = if ($Success) { 'Information' } else { 'Error' }
        [void][System.Windows.MessageBox]::Show($Message, 'VMIC APO', 'OK', $icon)
    } elseif ($Success) {
        Write-Output $Message
    } else {
        [Console]::Error.WriteLine($Message)
    }
}

$machine = $null
$options = $null
$fx = $null
$writable = $null
try {
    if (-not [Environment]::Is64BitProcess) { throw 'Run this script in 64-bit Windows PowerShell.' }
    $machine = [Microsoft.Win32.RegistryKey]::OpenBaseKey(
        [Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    $options = $machine.OpenSubKey("$target\Properties")
    if ($null -eq $options) { throw 'The selected capture endpoint does not exist.' }
    if ($options.GetValue($formFactor, -1) -notin @(4, 5, 6)) {
        throw 'The selected endpoint is not a microphone or headset input.'
    }
    $fx = $machine.OpenSubKey("$target\FxProperties")
    if ($null -eq $fx) { throw 'This driver has no accessible endpoint effect property store.' }

    $before = [ordered]@{}
    foreach ($name in $keys) {
        $before[$name] = Read-Setting $fx $name
        if ($before[$name] -and $before[$name].Kind -notin @('String', 'MultiString', 'DWord')) {
            throw "The driver uses an unsupported value type for $name."
        }
    }
    $existing = @()
    if ($before[$endpointFx]) {
        if ($before[$endpointFx].Kind -ne 'MultiString') { throw 'Unsupported composite effect value type.' }
        $existing = @($before[$endpointFx].Value)
    }
    $attached = $existing -contains $apo
    $directory = Join-Path $env:ProgramFiles 'VMIC'
    $stateFile = Join-Path $directory ("endpoint-" + $Endpoint.ToString('D') + '.json')

    if ($Install) {
        if ($existing.Count -eq 0 -and $fx.GetValue($legacyFx)) {
            throw 'This device already uses a legacy endpoint effect. Its effect registration was not replaced.'
        }

        $after = [ordered]@{}
        foreach ($name in $keys) { $after[$name] = $before[$name] }
        if (-not $attached) {
            $after[$endpointFx] = [pscustomobject]@{ Kind = 'MultiString'; Value = @($existing + $apo) }
        }
        if ($null -eq $after[$association]) {
            $after[$association] = [pscustomobject]@{ Kind = 'String'; Value = '{00000000-0000-0000-0000-000000000000}' }
        }

        if ($before[$modeKey] -and $before[$modeKey].Kind -ne 'MultiString') { throw 'Unsupported processing mode value type.' }
        $existingModes = if ($before[$modeKey]) { @($before[$modeKey].Value) } else { @() }
        $after[$modeKey] = [pscustomobject]@{
            Kind = 'MultiString'; Value = @((@($existingModes) + $modes) | Where-Object { $_ } | Select-Object -Unique)
        }
        $after[$publicDisableKey] = [pscustomobject]@{ Kind = 'DWord'; Value = 0 }
        $dll = Join-Path $PSScriptRoot 'VmicApo.dll'
        if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) { throw 'VmicApo.dll is missing from the release directory.' }
    }
    else {
        if (-not $attached) { Show-Result 'VMIC APO is already detached from this microphone.' $true; exit 0 }
        $after = [ordered]@{}
        foreach ($name in $keys) { $after[$name] = $before[$name] }
        if (Test-Path -LiteralPath $stateFile -PathType Leaf) {
            $record = Get-Content -Raw -LiteralPath $stateFile | ConvertFrom-Json
            foreach ($name in $keys) {
                if (Same-Setting $before[$name] $record.Applied.PSObject.Properties[$name].Value) {
                    $after[$name] = $record.Previous.PSObject.Properties[$name].Value
                }
            }
        }
        if ($after[$endpointFx] -and $after[$endpointFx].Value -contains $apo) {
            $remaining = @($existing | Where-Object { $_ -ne $apo })
            $after[$endpointFx] = if ($remaining.Count) {
                [pscustomobject]@{ Kind = 'MultiString'; Value = $remaining }
            } else { $null }
        }
    }

    $description = if ($Install) { 'Register VMIC and attach it to the capture endpoint' } else { 'Detach VMIC and restore its endpoint settings' }
    if (-not $PSCmdlet.ShouldProcess($Endpoint.ToString('B'), $description)) { exit 0 }

    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Administrator rights are required to change this microphone effect.'
    }

    $rights = [Security.AccessControl.RegistryRights]::QueryValues -bor [Security.AccessControl.RegistryRights]::SetValue
    $writable = $machine.OpenSubKey("$target\FxProperties",
                                  [Microsoft.Win32.RegistryKeyPermissionCheck]::ReadWriteSubTree, $rights)
    if ($null -eq $writable) { throw 'No write access to the selected effect property store.' }
    foreach ($name in $keys) {
        if (-not (Same-Setting $before[$name] (Read-Setting $writable $name))) {
            throw 'The endpoint settings changed during setup. Please retry.'
        }
    }

    if ($Install) {
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
        $sourceHash = (Get-FileHash -LiteralPath $dll).Hash
        # audiodg can hold the previous DLL open until the audio graph reloads.
        $installedDll = Join-Path $directory ("VmicApo-" + $sourceHash.Substring(0, 16) + '.dll')
        if (-not (Test-Path -LiteralPath $installedDll -PathType Leaf)) {
            Copy-Item -LiteralPath $dll -Destination $installedDll
        } elseif ((Get-FileHash -LiteralPath $installedDll).Hash -ne $sourceHash) {
            throw 'The installed APO file does not match this build.'
        }

        $com = $machine.OpenSubKey("SOFTWARE\Classes\CLSID\$apo\InprocServer32")
        $metadata = $machine.OpenSubKey("SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\$apo")
        $registered = $com -and $metadata -and $com.GetValue('') -eq $installedDll
        if ($com) { $com.Dispose() }
        if ($metadata) { $metadata.Dispose() }
        if (-not $registered) {
            $regsvr = Join-Path $env:SystemRoot 'System32\regsvr32.exe'
            $registration = Start-Process -FilePath $regsvr -ArgumentList ('/s "' + $installedDll + '"') -Wait -PassThru -WindowStyle Hidden
            if ($registration.ExitCode -ne 0) { throw "APO registration failed (regsvr32 exit $($registration.ExitCode))." }
        }
        # Keep the original settings for values still owned by the previous VMIC setup.
        $original = [ordered]@{}
        foreach ($name in $keys) { $original[$name] = $before[$name] }
        if ($attached) {
            $withoutVmic = @($existing | Where-Object { $_ -ne $apo })
            $original[$endpointFx] = if ($withoutVmic.Count) {
                [pscustomobject]@{ Kind = 'MultiString'; Value = $withoutVmic }
            } else { $null }
            if (Test-Path -LiteralPath $stateFile -PathType Leaf) {
                $record = Get-Content -Raw -LiteralPath $stateFile | ConvertFrom-Json
                foreach ($name in $keys) {
                    if (Same-Setting $before[$name] $record.Applied.PSObject.Properties[$name].Value) {
                        $original[$name] = $record.Previous.PSObject.Properties[$name].Value
                    }
                }
            }
        }
        $nextState = Join-Path $directory ("endpoint-" + $Endpoint.ToString('D') + '.tmp')
        [pscustomobject]@{ Previous = $original; Applied = $after } |
            ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $nextState -Encoding UTF8
    }

    $changed = [System.Collections.Generic.List[string]]::new()
    try {
        foreach ($name in $keys) {
            if (Same-Setting $before[$name] $after[$name]) { continue }
            Write-Setting $writable $name $after[$name]
            $changed.Add($name)
        }
        if ($Install) {
            if (Test-Path -LiteralPath $stateFile -PathType Leaf) {
                [IO.File]::Replace($nextState, $stateFile, [NullString]::Value)
            } else {
                [IO.File]::Move($nextState, $stateFile)
            }
        }
    }
    catch {
        $setupError = $_
        foreach ($name in $changed) { Write-Setting $writable $name $before[$name] }
        throw $setupError
    }

    if ($ShowResult) {
        Add-Type -AssemblyName PresentationFramework
        $message = '配置已保存。现在重启 Windows Audio 服务并加载更改吗？当前播放和通话会短暂中断。'
        if ([System.Windows.MessageBox]::Show($message, 'VMIC APO', 'YesNo', 'Question') -eq 'Yes') {
            try {
                Restart-Service -Name Audiosrv -Force -ErrorAction Stop
                (Get-Service Audiosrv).WaitForStatus('Running', [TimeSpan]::FromSeconds(12))
            } catch {
                Show-Result ("配置已保存，但音频服务刷新失败。 " + $_.Exception.Message) $false
            }
        }
    } else {
        Show-Result 'VMIC configuration saved. Reopen your voice app. If the endpoint graph stays unchanged, restart Windows Audio.' $true
    }
}
catch {
    Show-Result $_.Exception.Message $false
    exit 1
}
finally {
    foreach ($item in @($writable, $fx, $options, $machine)) {
        if ($null -ne $item) { $item.Dispose() }
    }
}
