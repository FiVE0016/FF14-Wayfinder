#requires -Version 7.4
# Summarise recent events without loading a game plugin, drawing a map or printing coordinates.
[CmdletBinding()]
param(
    [string]$Root=(Join-Path $env:APPDATA 'XIVLauncherCN\pluginConfigs'),
    [ValidateSet('LocalToolkit','Wayfinder','Sparrow','Dredgen','All')][string]$Owner='All',
    [ValidateRange(1,64)][int]$Pages=3,
    [ValidateRange(1,80)][int]$Limit=12,
    [switch]$FaultsOnly,
    [switch]$IncludeFrames
)
$ErrorActionPreference='Stop'
function Get-JourneyLabel([object]$Value){
    if($Value -isnot [string] -or [string]::IsNullOrWhiteSpace($Value) -or
       $Value.Length -gt 32 -or $Value -match '[\p{Cc}]'){return '来源未明'}
    switch($Value){
        'LocalToolkit' {'机灵'}
        'AETHER GHOST' {'机灵'}
        'Wayfinder' {'寻迹者'}
        'Sparrow' {'快雀'}
        'Dredgen' {'DREDGEN'}
        default {$Value}
    }
}
$events=[Collections.Generic.List[object]]::new()
$links=@{}
$routes=@{}
foreach($name in 'LocalToolkit','Wayfinder','Dredgen','Sparrow'){
    $dir=Join-Path $Root "$name\Journal"
    if(!(Test-Path -LiteralPath $dir -PathType Container)){continue}
    $files=Get-ChildItem -LiteralPath $dir -File -Filter 'journey-*.jgz' |
        Where-Object { $_.Name -cmatch '^journey-[a-f0-9]{32}\.jgz$' -and $_.Length -le 2MB -and !($_.Attributes -band [IO.FileAttributes]::ReparsePoint) } |
        Sort-Object LastWriteTimeUtc -Descending|Select-Object -First $Pages
    foreach($file in $files){
        try{
            $gz=[IO.Compression.GZipStream]::new($file.OpenRead(),[IO.Compression.CompressionMode]::Decompress)
            try {
                $bytes=[byte[]]::new(4MB)
                $length=0
                while($length -lt $bytes.Length){
                    $n=$gz.Read($bytes,$length,$bytes.Length-$length)
                    if(!$n){break}
                    $length+=$n
                }
                if($gz.ReadByte() -ge 0){throw 'size'}
                $rows=[Text.Encoding]::UTF8.GetString($bytes,0,$length)|ConvertFrom-Json -AsHashtable
            } finally { $gz.Dispose() }
            foreach($row in $rows){
                if($row.Owner -cne $name -or $row.Trip -notmatch '^[a-f0-9]{32}$'){continue}
                $ticket=$row.Key -is [string] -and $row.Key -match '^[a-f0-9]{16}$' -and $row.Key -ne '0000000000000000'
                # A valid ticket must identify one caller and one route. Never infer ownership from timing.
                if($ticket -and $name -eq 'Sparrow'){
                    if(!$routes.ContainsKey($row.Key)){$routes[$row.Key]=$row.Trip}
                    elseif($routes[$row.Key] -cne $row.Trip){$routes[$row.Key]=$null}
                }
                if($row.Action -eq '现场' -and !$IncludeFrames){continue}
                if($ticket -and $name -ne 'Sparrow' -and $row.Action -ne '现场'){
                    if(!$links.ContainsKey($row.Key)){$links[$row.Key]=$row}
                    else {
                        $first=$links[$row.Key]
                        if(!$first -or $first.Trip -cne $row.Trip -or $first.Owner -cne $name -or
                           $first.Attempt -ne $row.Attempt){$links[$row.Key]=$null}
                    }
                }
                $events.Add([pscustomobject]@{
                    At=$row.At; Owner=$name; Trip=$row.Trip; Attempt=$row.Attempt; Key=$row.Key
                    Action=$row.Action; Detail=$row.Detail; Fault=$row.Fault; Source=(Get-JourneyLabel $row['Source'])
                    Navigation=($name -eq 'Sparrow' -and ($row.Key -or $row.Tape)); Caller=''
                })
            }
        }catch{Write-Warning '略过一个无法读取的片段。'}
    }
}
foreach($eventRow in $events){
    if(!$eventRow.Navigation -or !$eventRow.Key -or !$routes[$eventRow.Key]){continue}
    $parent=$links[$eventRow.Key]
    if($parent){
        $eventRow.Trip=$parent.Trip
        $eventRow.Attempt=$parent.Attempt
        $eventRow.Caller=Get-JourneyLabel $parent.Owner
    }
}
$selected=@($events|Where-Object {($Owner -eq 'All' -or $_.Owner -eq $Owner) -and (!$FaultsOnly -or $_.Fault)}|
    Sort-Object At|Select-Object -Last $Limit)
if(!$selected.Count){'近期没有符合条件的已保存事件。';return}
foreach($item in $selected){
    $t=[DateTimeOffset]::FromUnixTimeMilliseconds($item.At).LocalDateTime
    $badge=if($item.Fault){'!'}else{' '}
    $origin=if($item.Source -eq '来源未明'){'来源未明'}else{"来源 $($item.Source)"}
    $request=if($item.Caller){" · 导航由$($item.Caller)发起"}elseif($item.Navigation){' · 导航发起方未明'}else{''}
    $who="$origin$request · $(Get-JourneyLabel $item.Owner)记录"
    '{0:MM-dd HH:mm:ss.fff} {1} {2}/{3} [{4}] {5} {6}' -f $t,$badge,$item.Trip.Substring(0,8),$item.Attempt,$who,$item.Action,$item.Detail
}
