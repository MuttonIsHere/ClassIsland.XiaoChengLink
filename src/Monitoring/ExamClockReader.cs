// ─── ExamClockReader —— 只读读取小橙看班 ExamClock（32 位 PowerShell 桥）──────
// 背景：ClassIsland 是 64 位进程，Jet OLEDB 4.0 只有 32 位提供程序，必须借
//       SysWOW64 的 PowerShell 读 Data.idb。这里把「找脚本 / 找库 / 复制 / 调用 /
//       解析 / 时间换算」集中到一处，考试监控与考试静默共用，避免两套逻辑跑偏。
//
// 关键修复（v2.1.2）：
//   · 不再只依赖 inArt_PC 进程的 MainModule 推导库路径（提权/跨位数会 Access Denied），
//     增加 D:\inArtBoard 等固定候选路径；
//   · 时间解析先按 TimeSpan 处理 "HH:mm[:ss]"，再按绝对时间处理，避免
//     DateTime.TryParse 把 "20:31:00" 解析成今天而提前返回；
//   · 每次读取都记录库路径与失败原因，供日志排查（失败不再只写 Debug）。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using XiaoChengLink.Logging;

namespace XiaoChengLink.Monitoring;

/// <summary>一行 ExamClock 记录（已换算成绝对时间）。</summary>
public sealed class ExamRow
{
    public string Id = "";
    public string ExamGuid = "";
    public DateTime ExamDate;
    public string Begin = "";
    public string End = "";
    public string Course = "";
    public DateTime BeginTime;
    public DateTime EndTime;
    public bool TimesValid;
}

/// <summary>一次考试状态读取结果。</summary>
public sealed class ExamSnapshot
{
    public bool Success;
    public string? Error;
    public string? DatabasePath;
    public List<ExamRow> Rows = new();
    public bool Active;
    public string Course = "";
    public DateTime CheckedAtUtc = DateTime.UtcNow;
}

/// <summary>考试库读取器（线程安全：内部串行化，避免同时开多个 PowerShell）。</summary>
public sealed class ExamClockReader
{
    private const string ScriptFileName = "read-examclock.ps1";
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(4);

    private readonly MonitorOptions _options;
    private readonly object _gate = new();
    private string _lastLoggedPath = "";
    private DateTime _lastPathLogUtc = DateTime.MinValue;
    private string _lastSignature = "";
    private ExamSnapshot? _lastSnapshot;

    public ExamClockReader(MonitorOptions options)
    {
        _options = options;
    }

    /// <summary>
    /// 读取一次 ExamClock；失败时返回 Success=false，不抛异常。
    /// force=false 且 Data.idb 的「修改时间+大小」没变时，直接复用上次结果（兜底轮询不再反复复制 1.2MB）。
    /// 事件触发 / 发提醒前强制校验时传 force=true。
    /// </summary>
    public ExamSnapshot Read(bool force = false)
    {
        lock (_gate)
        {
            var snapshot = new ExamSnapshot { CheckedAtUtc = DateTime.UtcNow };
            string? copy = null;

            try
            {
                var script = FindScript();
                if (script is null)
                {
                    snapshot.Error = $"未找到 {ScriptFileName}（插件目录/配置目录都没有）";
                    return snapshot;
                }

                var db = ResolveDatabasePath();
                if (db is null)
                {
                    snapshot.Error = "未找到 Data.idb（inArt_PC 未运行，且固定候选路径都不存在）";
                    return snapshot;
                }

                snapshot.DatabasePath = db;
                LogDatabasePath(db);

                var signature = BuildSignature(db, out var signatureError);
                if (signature is null)
                {
                    snapshot.Error = signatureError;
                    return snapshot;
                }

                if (!force && signature == _lastSignature && _lastSnapshot is { Success: true })
                {
                    var cached = _lastSnapshot;
                    return new ExamSnapshot
                    {
                        Success = true,
                        DatabasePath = cached.DatabasePath,
                        Rows = cached.Rows,
                        Active = cached.Active,
                        Course = cached.Course,
                        CheckedAtUtc = DateTime.UtcNow,
                    };
                }

                copy = CopyDatabase(db);
                if (copy is null)
                {
                    snapshot.Error = "复制 Data.idb 失败（文件被占用或权限不足）";
                    return snapshot;
                }

                var run = RunScript(script, copy);
                if (!run.Ok)
                {
                    snapshot.Error = run.Error;
                    return snapshot;
                }

                var rows = ParseRows(run.Json, out var parseError);
                if (rows is null)
                {
                    snapshot.Error = parseError;
                    return snapshot;
                }

                snapshot.Rows = rows;
                snapshot.Success = true;
                EvaluateActive(snapshot, GetNow());
                _lastSignature = signature;
                _lastSnapshot = snapshot;
                return snapshot;
            }
            catch (Exception ex)
            {
                snapshot.Error = ex.GetType().Name + "：" + ex.Message;
                return snapshot;
            }
            finally
            {
                if (copy is not null)
                {
                    try { File.Delete(copy); } catch { }
                }
            }
        }
    }

    private static string? BuildSignature(string path, out string error)
    {
        error = "";
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                error = "Data.idb 不存在";
                return null;
            }

            return info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + ":" +
                   info.Length.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception ex)
        {
            error = "读取 Data.idb 文件信息失败：" + ex.GetType().Name;
            return null;
        }
    }

    /// <summary>当前是否考试中（按刚读到的 rows 计算）。</summary>
    public static bool ComputeActive(IReadOnlyList<ExamRow> rows, DateTime now, out string course)
    {
        foreach (var row in rows)
        {
            if (!row.TimesValid)
            {
                continue;
            }

            if (now >= row.BeginTime && now < row.EndTime)
            {
                course = string.IsNullOrWhiteSpace(row.Course) ? "未知科目" : row.Course.Trim();
                return true;
            }
        }

        course = "";
        return false;
    }

    private static void EvaluateActive(ExamSnapshot snapshot, DateTime now)
    {
        snapshot.Active = ComputeActive(snapshot.Rows, now, out var course);
        snapshot.Course = course;
    }

    private void LogDatabasePath(string path)
    {
        if (string.Equals(path, _lastLoggedPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _lastLoggedPath = path;
        _lastPathLogUtc = DateTime.UtcNow;
        PluginLog.Info($"[考试状态] 使用考试数据库：{path}");
    }

    private static DateTime GetNow()
    {
        // 测试钩子：XIAOCHENG_EXAM_NOW=yyyy-MM-dd HH:mm:ss
        var value = Environment.GetEnvironmentVariable("XIAOCHENG_EXAM_NOW");
        return DateTime.TryParse(value, out var parsed) ? parsed : DateTime.Now;
    }

    private static string? FindScript()
    {
        var dirs = new List<string>();
        try { dirs.Add(Path.GetDirectoryName(typeof(ExamClockReader).Assembly.Location) ?? ""); } catch { }
        if (!string.IsNullOrWhiteSpace(PluginPaths.PluginFolder)) dirs.Add(PluginPaths.PluginFolder!);
        if (!string.IsNullOrWhiteSpace(PluginPaths.PluginConfigFolder)) dirs.Add(PluginPaths.PluginConfigFolder!);

        foreach (var dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            var path = Path.Combine(dir, ScriptFileName);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private string? ResolveDatabasePath()
    {
        var configured = _options.MessageDatabasePath;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var expanded = Environment.ExpandEnvironmentVariables(configured.Trim());
            return File.Exists(expanded) ? expanded : null;
        }

        // 1) 从运行中的 inArt_PC 推导（最准）；提权时可能 MainModule 读取失败，故继续兜底。
        foreach (var process in Process.GetProcessesByName("inArt_PC"))
        {
            try
            {
                var exe = process.MainModule?.FileName;
                var dir = string.IsNullOrWhiteSpace(exe) ? null : Path.GetDirectoryName(exe);
                if (dir is null)
                {
                    continue;
                }

                foreach (var candidate in new[]
                         {
                             Path.Combine(dir, "Data.idb"),
                             Path.Combine(dir, "Data", "Data.idb"),
                         })
                {
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
            catch
            {
                // 权限不足/位数不一致：忽略，走固定候选路径。
            }
            finally
            {
                process.Dispose();
            }
        }

        // 2) 已知安装位置兜底（本机实测 D:\inArtBoard）。
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        var candidates = new[]
        {
            @"D:\inArtBoard\Data.idb",
            @"D:\inArtBoard\Data\Data.idb",
            @"C:\inArtBoard\Data.idb",
            @"C:\inArtBoard\Data\Data.idb",
            Path.Combine(programFiles, "inArtBoard", "Data.idb"),
            Path.Combine(programFilesX86, "inArtBoard", "Data.idb"),
            Path.Combine(localAppData, "inArtBoard", "Data.idb"),
            Path.Combine(appData, "inArtBoard", "Data.idb"),
        };

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string? CopyDatabase(string source)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var dir = Path.Combine(Path.GetTempPath(), "XiaoChengLink");
                Directory.CreateDirectory(dir);
                var target = Path.Combine(dir, "exam-" + Guid.NewGuid().ToString("N") + ".idb");

                using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
                return target;
            }
            catch
            {
                if (attempt < 2)
                {
                    System.Threading.Thread.Sleep(120);
                }
            }
        }

        return null;
    }

    private static (bool Ok, string Json, string Error) RunScript(string script, string dbPath)
    {
        var powershell = ResolvePowerShell();
        if (powershell is null)
        {
            return (false, "", "找不到 32 位 Windows PowerShell（SysWOW64）");
        }

        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = powershell,
                    Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\" -DbPath \"{dbPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                },
            };

            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit((int)ProcessTimeout.TotalMilliseconds))
            {
                try { process.Kill(); } catch { }
                return (false, "", $"读取考试库超时（>{ProcessTimeout.TotalSeconds:0}s）");
            }

            string json;
            string error;
            try { json = stdout.Result; } catch { json = ""; }
            try { error = stderr.Result; } catch { error = ""; }

            if (string.IsNullOrWhiteSpace(json))
            {
                return (false, "", "PowerShell 无输出" + (string.IsNullOrWhiteSpace(error) ? "" : "：" + Trim(error)));
            }

            return (true, json, "");
        }
        catch (Exception ex)
        {
            return (false, "", "启动 PowerShell 失败：" + ex.GetType().Name);
        }
    }

    private static List<ExamRow>? ParseRows(string json, out string error)
    {
        error = "";
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
            {
                error = root.TryGetProperty("error", out var err) ? err.GetString() ?? "脚本返回 ok=false" : "脚本返回 ok=false";
                return null;
            }

            if (!root.TryGetProperty("rows", out var rowsElement) || rowsElement.ValueKind != JsonValueKind.Array)
            {
                error = "脚本返回缺少 rows 数组";
                return null;
            }

            var rows = new List<ExamRow>();
            foreach (var item in rowsElement.EnumerateArray())
            {
                var row = new ExamRow
                {
                    Id = Get(item, "ID"),
                    ExamGuid = Get(item, "ExamGuid"),
                    ExamDate = ParseDate(Get(item, "ExamDate")),
                    Begin = Get(item, "BeginTime"),
                    End = Get(item, "EndTime"),
                    Course = Get(item, "Course"),
                };

                var begin = ParseExamTime(row.Begin, row.ExamDate);
                var end = ParseExamTime(row.End, row.ExamDate);
                if (begin is not null && end is not null)
                {
                    if (end.Value <= begin.Value)
                    {
                        end = end.Value.AddDays(1); // 跨天：23:50 → 00:10
                    }

                    if (end.Value > begin.Value)
                    {
                        row.BeginTime = begin.Value;
                        row.EndTime = end.Value;
                        row.TimesValid = true;
                    }
                }

                rows.Add(row);
            }

            return rows;
        }
        catch (Exception ex)
        {
            error = "解析 JSON 失败：" + ex.GetType().Name;
            return null;
        }
    }

    private static string Get(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
    }

    private static DateTime ParseDate(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return DateTime.MinValue;
        }

        // 脚本已输出 ISO；仍兼容旧脚本的美式/本地格式，避免升级期间读不到日期。
        if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var invariant))
        {
            return invariant;
        }

        if (DateTime.TryParse(value, CultureInfo.CurrentCulture, DateTimeStyles.None, out var current))
        {
            return current;
        }

        return DateTime.TryParse(value, CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.None, out var us)
            ? us
            : DateTime.MinValue;
    }

    /// <summary>
    /// 解析 ExamClock 的时间字段：
    ///   · "20:31" / "20:31:00" → 与 ExamDate 组合；
    ///   · "2026-11-11 20:31:00" / "2026/11/11 20:31:00" → 直接使用绝对时间；
    ///   · 其它 → 尽力 DateTime.TryParse。
    /// 注意必须先判 TimeSpan，不能先 DateTime.TryParse("20:31")（会补成今天，导致跨天/日期错位）。
    /// </summary>
    private static DateTime? ParseExamTime(string? value, DateTime examDate)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        var date = examDate != DateTime.MinValue ? examDate.Date : DateTime.Today;

        if (!text.Contains('-') && !text.Contains('/') && !text.Contains('年') &&
            TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var timeOfDay))
        {
            return date.Add(timeOfDay);
        }

        if (DateTime.TryParse(text, out var absolute))
        {
            return absolute;
        }

        if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var fallbackTime))
        {
            return date.Add(fallbackTime);
        }

        return null;
    }

    private static string? ResolvePowerShell()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var path in new[]
                 {
                     Path.Combine(windows, "SysWOW64", "WindowsPowerShell", "v1.0", "powershell.exe"),
                     Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe"),
                 })
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private static string Trim(string text)
    {
        var oneLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return oneLine.Length <= 200 ? oneLine : oneLine.Substring(0, 200) + "…";
    }
}
