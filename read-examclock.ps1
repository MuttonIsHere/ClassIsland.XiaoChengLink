param([Parameter(Mandatory=$true)][string]$DbPath)
$ErrorActionPreference='Stop'
# 注意：Jet/OLEDB 返回的 DateTime 必须显式格式化为 ISO（yyyy-MM-dd HH:mm:ss）。
# 直接 [string]$value 会跟随 PowerShell 进程的区域设置（本机实测为 en-US），
# 输出 12/03/2026 这类美式日期，64 位插件用 zh-CN 解析时可能把月/日颠倒，
# 导致考试日期对不上、ExamClock 明明有行却判定“未考试”。
try {
  $c=New-Object System.Data.OleDb.OleDbConnection("Provider=Microsoft.Jet.OLEDB.4.0;Data Source=$DbPath;Mode=Read;")
  $c.Open()
  $cmd=$c.CreateCommand();$cmd.CommandText='SELECT * FROM [ExamClock]';$rd=$cmd.ExecuteReader()
  $list=@()
  while($rd.Read()){
    $o=[ordered]@{}
    for($i=0;$i -lt $rd.FieldCount;$i++){
      $n=$rd.GetName($i)
      if($rd.IsDBNull($i)){
        $o[$n]=$null
      } else {
        $v=$rd.GetValue($i)
        if($v -is [DateTime]){
          $o[$n]=$v.ToString('yyyy-MM-dd HH:mm:ss')
        } else {
          $o[$n]=[string]$v
        }
      }
    }
    $list+=$o
  }
  $rd.Close();$c.Close()
  @{ok=$true;rows=$list}|ConvertTo-Json -Compress -Depth 4
} catch {
  @{ok=$false;error=$_.Exception.Message}|ConvertTo-Json -Compress
}
