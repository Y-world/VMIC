$ErrorActionPreference = 'Stop'
if (Get-Process -Name Vmic -ErrorAction SilentlyContinue) { throw 'Close VMIC before importing.' }
$root = Join-Path $env:LOCALAPPDATA 'VMIC'
$folder = Join-Path $root 'Audio\Community'
$settings = Join-Path $root 'library.json'
$pack = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'sounds.json') -Raw -Encoding UTF8 | ConvertFrom-Json
New-Item -ItemType Directory -Path $folder -Force | Out-Null
if (Test-Path -LiteralPath $settings) {
    $library = Get-Content -LiteralPath $settings -Raw -Encoding UTF8 | ConvertFrom-Json
    Copy-Item -LiteralPath $settings -Destination "$settings.$([DateTime]::UtcNow.Ticks).bak"
} else {
    $library = [pscustomobject]@{ Sounds = @(); Categories = @() }
}
$known = @{}
foreach ($item in $library.Sounds) { $known[$item.Path] = $true }
foreach ($item in $pack.Sounds) {
    if ($item.Path -notmatch '^[a-f0-9]{64}-\d+\.mp3$') { throw 'Invalid audio file name.' }
    $source = Join-Path $PSScriptRoot "Audio\$($item.Path)"
    $target = Join-Path $folder $item.Path
    if ((Get-FileHash -LiteralPath $source).Hash -ne $item.Path.Substring(0,64)) {
        throw "Damaged audio file: $source"
    }
    Copy-Item -LiteralPath $source -Destination $target
    if (!$known.ContainsKey($target)) {
        $item.Path = $target
        $library.Sounds += $item
        $known[$target] = $true
    }
}
foreach ($name in $pack.Categories) {
    if ($library.Categories -notcontains $name) { $library.Categories += $name }
}
$json = ConvertTo-Json -InputObject $library -Depth 12
[IO.File]::WriteAllText($settings, $json, [Text.UTF8Encoding]::new($false))
