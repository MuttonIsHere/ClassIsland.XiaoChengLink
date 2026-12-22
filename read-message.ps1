param(
  [Parameter(Mandatory=$true)][string]$DbPath,
  [int]$MaxAgeSeconds = 0,
  [int]$FreshSeconds = 30,
  [string]$Tables = '',
  [string]$LiveDbPath = 'D:\inArtBoard\Data.idb'
)
$ErrorActionPreference = 'Stop'

function New-Result([bool]$ok, [string]$table, [string]$sender, [string]$content, [string]$time, [string]$errorText, $messages) {
  return [ordered]@{
    ok = $ok; table = $table; sender = $sender; content = $content; time = $time; error = $errorText; messages = $messages
  }
}
function Write-Json($obj) { [Console]::Out.Write(($obj | ConvertTo-Json -Compress -Depth 5)) }

# Table/column names follow the real D:\inArtBoard\Data.idb schema (Jet/Access).
# Only rows with non-empty Content count as messages; AddUser/AddUserName is just the sender.
# Addtime is preferred for ClassNotice/HomeWork when present (actual write time), falling back to BeginTime.
$sources = @(
  @{ Table = 'HomeWork';      Sender = @('AddUserName'); Content = @('Content');  Time = @('Addtime','AddTime','BeginTime') },
  @{ Table = 'ClassNotice';   Sender = @('AddUserName'); Content = @('Content');  Time = @('Addtime','AddTime','BeginTime') },
  @{ Table = 'SchoolNotice';  Sender = @();             Content = @('Content');  Time = @('Addtime','AddTime','BeginTime') },
  @{ Table = 'ParentMsg';     Sender = @();             Content = @('Content');  Time = @('Addtime','AddTime','BeginTime') },
  @{ Table = 'WelcomeWord';   Sender = @('AddUser');    Content = @('Content');  Time = @('Addtime','BeginTime') },
  @{ Table = 'ScheduledTask'; Sender = @('AddUser');    Content = @('Notice');   Time = @('AddTime','StartTime','EndTime') },
  @{ Table = 'ExamClock';     Sender = @('AddUser');    Content = @('TitleTip'); Time = @('AddTime','BeginTime','ExamDate') },
  @{ Table = 'Album';         Sender = @();             Content = @('Content');  Time = @('BeginTime','Addtime','AddTime') },
  @{ Table = 'Video';         Sender = @();             Content = @('Title');    Time = @('BeginTime','Addtime','AddTime') },
  @{ Table = 'CountDown';     Sender = @('AddUser');    Content = @('Title');    Time = @('EndDay') }
)

if ($Tables -and $Tables.Trim().Length -gt 0) {
  $wanted = @($Tables.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ })
  if ($wanted.Count -gt 0) {
    $sources = @($sources | Where-Object { $wanted -contains $_.Table })
  }
}

function Read-Text($rs, $fields) {
  foreach ($f in $fields) {
    try {
      $v = [string]$rs.Fields.Item($f).Value
      if ($v -and $v.Trim().Length -gt 0) { return $v.Trim() }
    } catch { }
  }
  return ''
}

function Read-Time($rs, $fields) {
  foreach ($f in $fields) {
    try {
      $v = $rs.Fields.Item($f).Value
      if ($null -ne $v) {
        $parsed = [datetime]::MinValue
        if ([datetime]::TryParse([string]$v, [ref]$parsed)) { return $parsed }
      }
    } catch { }
  }
  return [datetime]::MinValue
}

function Query-Fresh([string]$path) {
  $conn = New-Object -ComObject ADODB.Connection
  $conn.Open("Provider=Microsoft.Jet.OLEDB.4.0;Data Source=$path;Mode=Read;")
  $found = New-Object System.Collections.ArrayList
  $now = [datetime]::Now
  $minTime = $now.AddSeconds(-1 * [Math]::Max(1, $FreshSeconds))
  $errors = @()
  try {
    foreach ($src in $sources) {
      try {
        $rs = $conn.Execute("SELECT * FROM [" + $src.Table + "]")
        while (-not $rs.EOF) {
          $content = Read-Text $rs $src.Content
          if ($content.Length -eq 0) { $rs.MoveNext(); continue }

          $sender = Read-Text $rs $src.Sender
          $t = Read-Time $rs $src.Time
          if ($t -ne [datetime]::MinValue -and $t -ge $minTime -and $t -le $now.AddMinutes(5)) {
            [void]$found.Add([pscustomobject]@{ Table = $src.Table; Sender = $sender; Content = $content; Time = $t })
          }
          $rs.MoveNext()
        }
        $rs.Close()
      } catch { $errors += ($src.Table + ': ' + $_.Exception.Message) }
    }
  } finally {
    $conn.Close()
    [System.Runtime.InteropServices.Marshal]::ReleaseComObject($conn) | Out-Null
  }
  $sorted = @($found | Sort-Object Time)
  if ($sorted.Count -gt 20) { $sorted = @($sorted | Select-Object -Last 20) }
  return @{ Messages = $sorted; Errors = $errors }
}

try {
  $best = $null
  $lastError = ''
  for ($attempt = 1; $attempt -le 4; $attempt++) {
    $checkPath = $DbPath
    if ($attempt -gt 1 -and $LiveDbPath -and (Test-Path -LiteralPath $LiveDbPath)) {
      # The copied snapshot may lag behind the live DB: recopy on retry.
      try {
        $tmp = Join-Path $env:TEMP ('xc-fresh-' + [guid]::NewGuid().ToString('N') + '.idb')
        $fs = [System.IO.File]::Open($LiveDbPath, 'Open', 'Read', 'ReadWrite')
        try { $out = [System.IO.File]::Create($tmp); $fs.CopyTo($out); $out.Close() } finally { $fs.Close() }
        $checkPath = $tmp
      } catch { }
    }

    if (Test-Path -LiteralPath $checkPath) {
      $r = Query-Fresh $checkPath
      if ($r.Messages.Count -gt 0) { $best = $r; break }
      if ($r.Errors.Count -gt 0) { $lastError = ($r.Errors -join '; ') }
    }

    if ($attempt -lt 4) { Start-Sleep -Seconds 1 }
  }

  if ($null -eq $best) {
    Write-Json (New-Result $false '' '' '' '' ('no fresh message within ' + $FreshSeconds + 's; ' + $lastError) @())
    exit 1
  }

  $last = @($best.Messages)[-1]
  $items = @($best.Messages | ForEach-Object {
    [ordered]@{
      table = $_.Table; sender = $_.Sender; content = $_.Content; time = $_.Time.ToString('yyyy-MM-dd HH:mm:ss')
    }
  })
  Write-Json (New-Result $true $last.Table $last.Sender $last.Content $last.Time.ToString('yyyy-MM-dd HH:mm:ss') '' $items)
  exit 0
} catch {
  Write-Json (New-Result $false '' '' '' '' $_.Exception.Message @())
  exit 3
}
