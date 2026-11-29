using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Alife.Plugin.SystemEventBoost;

/// <summary>定时任务类型</summary>
public enum ScheduledTaskType
{
    /// <summary>循环任务（按 周几 + 时分 每天/每周触发）</summary>
    Recurring,
    /// <summary>一次性任务（相对 N 分钟后 / 绝对时间触发一次）</summary>
    OneTime,
}

/// <summary>
/// 报点/任务灵活计时策略：全局周期报点、自定义报点模式、B轨第二主任务共用此引擎。
/// </summary>
public enum TimingMode
{
    /// <summary>指数翻倍（默认，对齐官方）：(Interval ± Offset) × Multiplier^min(layer, MaxRetry)，可选 MaxIntervalSeconds 封顶</summary>
    Exponential = 0,
    /// <summary>固定间隔：恒定 Interval ± Offset 秒，不随轮次递增</summary>
    Fixed = 1,
    /// <summary>线性递增：min(MaxCap, Interval + layer × StepSeconds) ± Offset</summary>
    Linear = 2,
    /// <summary>自定义序列：按 SequenceSeconds 逗号列表逐轮步进，末尾可选择停留末项或从头循环</summary>
    Sequence = 3,
    /// <summary>定点/周期时刻：按 ClockTimes（如 "08:30,12:00,18:30" 或每小时固定分钟 ":00,:30"）定时触发</summary>
    DailyClock = 4,
}

/// <summary>
/// 通用灵活计时规格参数（支持全局、报点模式、Track B 共用计算）
/// </summary>
public sealed class TimingSpec
{
    public TimingMode Mode { get; set; } = TimingMode.Exponential;
    public int IntervalSeconds { get; set; } = 90;
    public int RandomOffsetSeconds { get; set; } = 30;
    public int IntervalMultiplier { get; set; } = 3;
    public int MaxRetryCount { get; set; } = 4;
    public int StepSeconds { get; set; } = 30;
    public int MaxIntervalSeconds { get; set; }
    public string SequenceSeconds { get; set; } = "30,60,180,300";
    public bool SequenceLoop { get; set; }
    public string ClockTimes { get; set; } = "09:00,12:00,18:00";
    public string ActiveTimeWindow { get; set; } = "";
    public int ActiveDayBits { get; set; }
    public int MinIntervalFloor { get; set; } = 5;
}

/// <summary>
/// 灵活计时引擎：负责把任意 TimingSpec + 连续触发轮次转换为精确的下次触发时刻与可读摘要。
/// 支持固定间隔、线性递增、指数退避（含上限封顶）、自定义时间序列、定点时刻表，以及活跃星期/时段窗约束。
/// </summary>
public static class TimingEngine
{
    public static int[] ParseSequence(string? seqText, int minFloor = 5)
    {
        if (string.IsNullOrWhiteSpace(seqText))
            return [Math.Max(minFloor, 30)];

        List<int> list = [];
        foreach (string raw in seqText.Split([',', '，', ';', '；', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            string s = raw.Trim().ToLowerInvariant();
            int val = 0;
            if (s.EndsWith('h') && double.TryParse(s[..^1], NumberStyles.Any, CultureInfo.InvariantCulture, out double hv))
                val = (int)Math.Round(hv * 3600);
            else if (s.EndsWith('m') && double.TryParse(s[..^1], NumberStyles.Any, CultureInfo.InvariantCulture, out double mv))
                val = (int)Math.Round(mv * 60);
            else if (s.EndsWith('s') && double.TryParse(s[..^1], NumberStyles.Any, CultureInfo.InvariantCulture, out double sv))
                val = (int)Math.Round(sv);
            else if (int.TryParse(s, out int iv))
                val = iv;

            if (val > 0)
                list.Add(Math.Max(minFloor, Math.Clamp(val, minFloor, 86400)));
        }
        return list.Count > 0 ? list.ToArray() : [Math.Max(minFloor, 30)];
    }

    public static List<(int StartMin, int EndMin)> ParseTimeWindows(string? windowText)
    {
        List<(int, int)> result = [];
        if (string.IsNullOrWhiteSpace(windowText))
            return result;

        foreach (string seg in windowText.Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries))
        {
            var m = Regex.Match(seg.Trim(), @"^(\d{1,2}):(\d{2})\s*[-~至到]\s*(\d{1,2}):(\d{2})$");
            if (!m.Success)
                continue;
            int sh = int.Parse(m.Groups[1].Value), sm = int.Parse(m.Groups[2].Value);
            int eh = int.Parse(m.Groups[3].Value), em = int.Parse(m.Groups[4].Value);
            if (sh < 0 || sh > 23 || sm < 0 || sm > 59 || eh < 0 || eh > 24 || em < 0 || em > 59)
                continue;
            int startMin = sh * 60 + sm;
            int endMin = eh == 24 ? 1440 : eh * 60 + em;
            if (startMin == endMin)
                continue;
            result.Add((startMin, endMin));
        }
        return result;
    }

    public static bool IsDayAllowed(int activeDayBits, DayOfWeek day) =>
        activeDayBits == 0 || (activeDayBits & (1 << (int)day)) != 0;

    public static bool IsInTimeWindow(DateTime dt, string? windowText, int activeDayBits)
    {
        if (!IsDayAllowed(activeDayBits, dt.DayOfWeek))
            return false;
        var windows = ParseTimeWindows(windowText);
        if (windows.Count == 0)
            return true;
        int curMin = dt.Hour * 60 + dt.Minute;
        foreach (var (s, e) in windows)
        {
            if (s < e)
            {
                if (curMin >= s && curMin < e)
                    return true;
            }
            else
            {
                if (curMin >= s || curMin < e)
                    return true;
            }
        }
        return false;
    }

    /// <summary>若当前不在允许星期/时间窗内，向前扫描下一个允许进入的时刻（最长7天）</summary>
    public static DateTime AdjustToWindow(DateTime candidate, string? windowText, int activeDayBits)
    {
        if (activeDayBits == 0 && string.IsNullOrWhiteSpace(windowText))
            return candidate;

        var windows = ParseTimeWindows(windowText);
        if (IsInTimeWindow(candidate, windowText, activeDayBits))
            return candidate;

        for (int dayOffset = 0; dayOffset <= 7; dayOffset++)
        {
            DateTime date = candidate.Date.AddDays(dayOffset);
            if (!IsDayAllowed(activeDayBits, date.DayOfWeek))
                continue;

            if (windows.Count == 0)
            {
                if (date > candidate)
                    return date;
            }
            else
            {
                List<DateTime> candidates = [];
                foreach (var (s, _) in windows)
                {
                    DateTime t = date.AddMinutes(s);
                    if (t > candidate)
                        candidates.Add(t);
                }
                if (candidates.Count > 0)
                    return candidates.Min();
            }
        }
        return candidate;
    }

    public static DateTime? ComputeNextClockTime(DateTime after, string? clockTimesText, string? windowText, int activeDayBits)
    {
        if (string.IsNullOrWhiteSpace(clockTimesText))
            return null;

        List<(bool hourly, int hour, int minute)> specs = [];
        foreach (string raw in clockTimesText.Split([',', '，', ';', '；', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            string s = raw.Trim();
            var mHourly = Regex.Match(s, @"^:(\d{1,2})$");
            if (mHourly.Success)
            {
                int min = int.Parse(mHourly.Groups[1].Value);
                if (min is >= 0 and <= 59)
                    specs.Add((true, 0, min));
                continue;
            }
            var mDaily = Regex.Match(s, @"^(\d{1,2}):(\d{2})$");
            if (mDaily.Success)
            {
                int h = int.Parse(mDaily.Groups[1].Value), m = int.Parse(mDaily.Groups[2].Value);
                if (h is >= 0 and <= 23 && m is >= 0 and <= 59)
                    specs.Add((false, h, m));
            }
        }
        if (specs.Count == 0)
            return null;

        DateTime best = DateTime.MaxValue;
        DateTime baseSearch = after.AddSeconds(1);
        for (int dayOffset = 0; dayOffset <= 7; dayOffset++)
        {
            DateTime dayDate = baseSearch.Date.AddDays(dayOffset);
            if (!IsDayAllowed(activeDayBits, dayDate.DayOfWeek))
                continue;

            foreach (var (hourly, h, m) in specs)
            {
                if (hourly)
                {
                    int startHour = dayOffset == 0 ? baseSearch.Hour : 0;
                    for (int hh = startHour; hh <= 23; hh++)
                    {
                        DateTime cand = dayDate.AddHours(hh).AddMinutes(m);
                        if (cand > baseSearch && IsInTimeWindow(cand, windowText, activeDayBits) && cand < best)
                            best = cand;
                    }
                }
                else
                {
                    DateTime cand = dayDate.AddHours(h).AddMinutes(m);
                    if (cand > baseSearch && IsInTimeWindow(cand, windowText, activeDayBits) && cand < best)
                        best = cand;
                }
            }
            if (best != DateTime.MaxValue)
                return best;
        }
        return best == DateTime.MaxValue ? null : best;
    }

    public static (int RawSeconds, DateTime NextTime) ComputeNext(TimingSpec spec, int layer, DateTime? nowOverride = null)
    {
        DateTime now = nowOverride ?? DateTime.Now;
        int floor = Math.Max(5, spec.MinIntervalFloor);
        int baseSec = Math.Max(floor, spec.IntervalSeconds);
        int offset = Math.Max(0, spec.RandomOffsetSeconds);
        int shake = offset > 0 ? Random.Shared.Next(-offset, offset + 1) : 0;
        int cap = spec.MaxIntervalSeconds > 0 ? Math.Max(floor, spec.MaxIntervalSeconds) : 0;
        int safeLayer = Math.Max(0, layer);

        if (spec.Mode == TimingMode.DailyClock)
        {
            DateTime? nextClock = ComputeNextClockTime(now, spec.ClockTimes, spec.ActiveTimeWindow, spec.ActiveDayBits);
            if (nextClock != null)
            {
                int sec = Math.Max(1, (int)Math.Ceiling((nextClock.Value - now).TotalSeconds));
                return (sec, nextClock.Value);
            }
        }

        int rawSec;
        switch (spec.Mode)
        {
            case TimingMode.Fixed:
                rawSec = Math.Max(floor, baseSec + shake);
                break;

            case TimingMode.Linear:
            {
                int step = Math.Max(0, spec.StepSeconds);
                int val = baseSec + safeLayer * step + shake;
                if (cap > 0)
                    val = Math.Min(val, cap);
                rawSec = Math.Max(floor, val);
                break;
            }

            case TimingMode.Sequence:
            {
                int[] seq = ParseSequence(spec.SequenceSeconds, floor);
                int idx = spec.SequenceLoop
                    ? safeLayer % seq.Length
                    : Math.Min(safeLayer, seq.Length - 1);
                int val = seq[idx] + shake;
                if (cap > 0)
                    val = Math.Min(val, cap);
                rawSec = Math.Max(floor, val);
                break;
            }

            case TimingMode.Exponential:
            default:
            {
                int mult = Math.Max(1, spec.IntervalMultiplier);
                int maxRetry = Math.Clamp(spec.MaxRetryCount, 0, 20);
                double pow = Math.Pow(mult, Math.Min(safeLayer, maxRetry));
                double valD = (baseSec + shake) * pow;
                if (valD > 86400) valD = 86400;
                int val = (int)Math.Round(valD);
                if (cap > 0)
                    val = Math.Min(val, cap);
                rawSec = Math.Max(floor, val);
                break;
            }
        }

        DateTime nextTime = now.AddSeconds(rawSec);
        nextTime = AdjustToWindow(nextTime, spec.ActiveTimeWindow, spec.ActiveDayBits);
        int finalSec = Math.Max(1, (int)Math.Ceiling((nextTime - now).TotalSeconds));
        return (finalSec, nextTime);
    }

    public static string FormatSummary(TimingSpec spec)
    {
        int floor = Math.Max(5, spec.MinIntervalFloor);
        int baseSec = Math.Max(floor, spec.IntervalSeconds);
        int offset = Math.Max(0, spec.RandomOffsetSeconds);
        string offsetStr = offset > 0 ? $"±{offset}" : "";
        string capStr = spec.MaxIntervalSeconds > 0 ? $" 封顶{spec.MaxIntervalSeconds}s" : "";
        string winStr = string.IsNullOrWhiteSpace(spec.ActiveTimeWindow) ? "" : $" [{spec.ActiveTimeWindow.Trim()}]";

        string core = spec.Mode switch
        {
            TimingMode.Fixed => $"固定 {baseSec}s{offsetStr}",
            TimingMode.Linear => $"线性 {baseSec}s{offsetStr} +{Math.Max(0, spec.StepSeconds)}s/轮{capStr}",
            TimingMode.Sequence => $"序列 [{spec.SequenceSeconds}]{(spec.SequenceLoop ? "循环" : "驻末")}{offsetStr}{capStr}",
            TimingMode.DailyClock => $"定点 [{spec.ClockTimes}]",
            _ => $"指数 {baseSec}s{offsetStr} ×{Math.Max(1, spec.IntervalMultiplier)}^{Math.Clamp(spec.MaxRetryCount, 0, 20)}{capStr}",
        };
        return core + winStr;
    }
}

/// <summary>一个定时任务</summary>
public class ScheduledTask
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Message { get; set; } = "";
    public ScheduledTaskType Type { get; set; } = ScheduledTaskType.Recurring;
    public int RecurringDayBits { get; set; }
    public int Hour { get; set; }
    public int Minute { get; set; }
    public DateTime? TriggerTimeUtc { get; set; }
    public bool Enabled { get; set; } = true;
    public string? LastTriggerDate { get; set; }

    public bool IsDayMatched(DayOfWeek dayOfWeek) =>
        RecurringDayBits == 0 || (RecurringDayBits & (1 << (int)dayOfWeek)) != 0;

    public string Display =>
        Type == ScheduledTaskType.Recurring
            ? $"{(RecurringDayBits == 0 ? "每天" : DayBitsText)} {Hour:00}:{Minute:00} — {Name}"
            : $"临时 {TriggerTimeUtc?.ToLocalTime():MM-dd HH:mm} — {Name}";

    string DayBitsText
    {
        get
        {
            string[] names = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];
            var days = Enumerable.Range(0, 7).Where(i => (RecurringDayBits & (1 << i)) != 0).Select(i => names[i]);
            return string.Join("、", days);
        }
    }
}

/// <summary>自定义报点模式：替换周期报点提示词，并支持独立灵活计时策略。</summary>
public class CustomReportMode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Prompt { get; set; } = "";
    public bool Enabled { get; set; } = true;

    #region 独立活跃机制（IndependentActivity = true 时生效）

    public bool IndependentActivity { get; set; }
    public TimingMode TimingMode { get; set; } = TimingMode.Exponential;

    /// <summary>向后兼容旧版 LinearBackoff 字段</summary>
    public bool LinearBackoff
    {
        get => TimingMode == TimingMode.Linear;
        set
        {
            if (value)
                TimingMode = TimingMode.Linear;
            else if (TimingMode == TimingMode.Linear)
                TimingMode = TimingMode.Exponential;
        }
    }

    public int IntervalSeconds { get; set; } = 90;
    public int RandomOffsetSeconds { get; set; } = 30;
    public int IntervalMultiplier { get; set; } = 3;
    public int MaxRetryCount { get; set; } = 4;
    public int StepSeconds { get; set; } = 30;

    /// <summary>向后兼容旧版 LinearStepSeconds 字段</summary>
    public int LinearStepSeconds
    {
        get => StepSeconds;
        set => StepSeconds = Math.Max(0, value);
    }

    public int MaxIntervalSeconds { get; set; }
    public string SequenceSeconds { get; set; } = "30,60,180,300";
    public bool SequenceLoop { get; set; }
    public string ClockTimes { get; set; } = "09:00,12:00,18:00";
    public string ActiveTimeWindow { get; set; } = "";
    public int ActiveDayBits { get; set; }
    public bool? ResetOnInteraction { get; set; }

    #endregion

    public TimingSpec ToTimingSpec(int minFloor = 5) => new()
    {
        Mode = TimingMode,
        IntervalSeconds = IntervalSeconds,
        RandomOffsetSeconds = RandomOffsetSeconds,
        IntervalMultiplier = IntervalMultiplier,
        MaxRetryCount = MaxRetryCount,
        StepSeconds = StepSeconds,
        MaxIntervalSeconds = MaxIntervalSeconds,
        SequenceSeconds = SequenceSeconds,
        SequenceLoop = SequenceLoop,
        ClockTimes = ClockTimes,
        ActiveTimeWindow = ActiveTimeWindow,
        ActiveDayBits = ActiveDayBits,
        MinIntervalFloor = minFloor,
    };

    public string Display => Name;

    public string ActivityText =>
        IndependentActivity
            ? $"独立 · {TimingEngine.FormatSummary(ToTimingSpec())}{(ResetOnInteraction == false ? " · 免重置" : "")}"
            : "沿用全局";
}

/// <summary>
/// Track B 自建任务项：像报点模式一样自由创建/编辑/切换，支持纯自建任务或直接多开主任务中的任一模式。
/// </summary>
public class TrackBTaskItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Prompt { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>多开主任务模式名（留空=自建任务；"__DEFAULT__"=默认官方报点；"__STUDY__"=学习模式；或 CustomReportModes 名称）</summary>
    public string? BoundReportModeName { get; set; }
    /// <summary>多开主模式时是否沿用该主模式自身的计时设置</summary>
    public bool FollowBoundTiming { get; set; } = true;

    /// <summary>触发方式：Silent / Bubble / QQ / Poke</summary>
    public string TriggerMode { get; set; } = "Poke";
    public bool AutoLoop { get; set; } = true;
    public int MaxTimes { get; set; }

    public TimingMode TimingMode { get; set; } = TimingMode.Fixed;
    public int IntervalSeconds { get; set; } = 900;
    public int RandomOffsetSeconds { get; set; }
    public int IntervalMultiplier { get; set; } = 2;
    public int MaxRetryCount { get; set; } = 4;
    public int StepSeconds { get; set; } = 60;
    public int MaxIntervalSeconds { get; set; }
    public string SequenceSeconds { get; set; } = "300,600,900,1800";
    public bool SequenceLoop { get; set; }
    public string ClockTimes { get; set; } = "10:00,15:00,20:00";
    public string ActiveTimeWindow { get; set; } = "";
    public int ActiveDayBits { get; set; }
    public bool ResetOnInteraction { get; set; }

    public TimingSpec ToTimingSpec(int minFloor = 5) => new()
    {
        Mode = TimingMode,
        IntervalSeconds = IntervalSeconds,
        RandomOffsetSeconds = RandomOffsetSeconds,
        IntervalMultiplier = IntervalMultiplier,
        MaxRetryCount = MaxRetryCount,
        StepSeconds = StepSeconds,
        MaxIntervalSeconds = MaxIntervalSeconds,
        SequenceSeconds = SequenceSeconds,
        SequenceLoop = SequenceLoop,
        ClockTimes = ClockTimes,
        ActiveTimeWindow = ActiveTimeWindow,
        ActiveDayBits = ActiveDayBits,
        MinIntervalFloor = minFloor,
    };

    public string SummaryText
    {
        get
        {
            string src = string.IsNullOrWhiteSpace(BoundReportModeName)
                ? "自建"
                : $"多开·{(BoundReportModeName == "__DEFAULT__" ? "默认官方报点" : (BoundReportModeName == "__STUDY__" ? "专注学习模式" : BoundReportModeName))}";
            string timing = !string.IsNullOrWhiteSpace(BoundReportModeName) && FollowBoundTiming
                ? "沿用主模式节奏"
                : TimingEngine.FormatSummary(ToTimingSpec());
            string loop = AutoLoop ? (MaxTimes > 0 ? $"最多{MaxTimes}次" : "循环") : "单次";
            return $"{src} | {TriggerMode} | {timing} | {loop}";
        }
    }
}

/// <summary>连环催办轰炸任务状态</summary>
public enum BombardTaskStatus
{
    Pending = 0,
    Bombarding = 1,
    Resolved = 2,
    Exhausted = 3,
    Stopped = 4,
}

/// <summary>连环催办轰炸任务持久化模型</summary>
public class BombardTaskItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string TaskName { get; set; } = "";
    public string? Prompt { get; set; }
    public int IntervalSeconds { get; set; } = 30;
    public int MaxRounds { get; set; } = 5;
    public int CurrentRound { get; set; }
    public int EscalateRound { get; set; } = 3;
    public BombardTaskStatus Status { get; set; } = BombardTaskStatus.Bombarding;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime NextTriggerAt { get; set; } = DateTime.Now.AddSeconds(30);
    public DateTime? LastTriggeredAt { get; set; }
    public string? ResolveReason { get; set; }
}

/// <summary>高峰时段区间（按北京时间判断）</summary>
public class TimeRange
{
    public int StartHour { get; set; }
    public int EndHour { get; set; }
    public bool Contains(int hour) => hour >= StartHour && hour < EndHour;
}

/// <summary>节假日区间</summary>
public class HolidayRange
{
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public string Name { get; set; } = "";
    public bool Builtin { get; set; }

    public bool Contains(DateTime date)
    {
        DateTime d = date.Date;
        DateTime start = Start.Date;
        DateTime end = End.Date;
        if (end < start)
            (start, end) = (end, start);
        return d >= start && d <= end;
    }

    public string Display =>
        $"{(Start.Date == End.Date ? $"{Start:yyyy-MM-dd}" : $"{Start:yyyy-MM-dd} ~ {End:yyyy-MM-dd}")}　{Name}{(Builtin ? "（内置）" : "")}";
}

/// <summary>节假日内置表（离线保底）</summary>
public static class HolidayPreset
{
    public static List<HolidayRange> CreateBuiltin() =>
    [
        new() { Start = new DateTime(2026, 1, 1), End = new DateTime(2026, 1, 3), Name = "元旦", Builtin = true },
        new() { Start = new DateTime(2026, 2, 15), End = new DateTime(2026, 2, 23), Name = "春节", Builtin = true },
        new() { Start = new DateTime(2026, 4, 4), End = new DateTime(2026, 4, 6), Name = "清明节", Builtin = true },
        new() { Start = new DateTime(2026, 5, 1), End = new DateTime(2026, 5, 5), Name = "劳动节", Builtin = true },
        new() { Start = new DateTime(2026, 6, 19), End = new DateTime(2026, 6, 21), Name = "端午节", Builtin = true },
        new() { Start = new DateTime(2026, 9, 25), End = new DateTime(2026, 9, 27), Name = "中秋节", Builtin = true },
        new() { Start = new DateTime(2026, 10, 1), End = new DateTime(2026, 10, 7), Name = "国庆节", Builtin = true },
    ];
}

/// <summary>工作模式阶段</summary>
public enum WorkPhase
{
    None,
    Planning,
    Executing,
    Paused,
}

/// <summary>工作步骤状态</summary>
public enum WorkStepStatus
{
    Pending,
    Executing,
    Completed,
    Failed,
    Skipped,
}

/// <summary>工作模式的一个执行步骤</summary>
public class WorkStep
{
    public int Index { get; set; }
    public string Description { get; set; } = "";
    public WorkStepStatus Status { get; set; } = WorkStepStatus.Pending;
    public DateTime? StartedAt { get; set; }
}

/// <summary>SystemEventBoost 配置</summary>
public class SystemEventBoostServiceConfig
{
    #region 基础机制（继承官方主动事件并增强灵活计时）

    public string? StartPrompt { get; set; } = "(所有系统状态，如功能开关、当前位置，定时器等已全部重置)";
    public string? DestroyPrompt { get; set; } = "(系统已逐步关闭，不要执行强功能指令，仅可尝试道别操作)";
    public string? UpdatePrompt { get; set; } =
        "(如果你手头还有事情，请继续。否则你可以自由活动，比如主动找主人玩，或看新闻学知识、发起新话题、偷窥主人屏幕、去Q群找人聊天玩耍，等各种你能想象到的事)";

    public bool UpdatePromptPreInject { get; set; } = true;

    public TimingMode UpdateTimingMode { get; set; } = TimingMode.Exponential;
    public int UpdateInterval { get; set; } = 90;
    public int UpdateRandomOffset { get; set; } = 30;
    public int UpdateIntervalMultiplier { get; set; } = 3;
    public int UpdateMaxRetryCount { get; set; } = 4;
    public int UpdateStepSeconds { get; set; } = 30;
    public int UpdateMaxIntervalSeconds { get; set; }
    public string UpdateSequenceSeconds { get; set; } = "30,60,180,300";
    public bool UpdateSequenceLoop { get; set; }
    public string UpdateClockTimes { get; set; } = "09:00,12:00,18:00";
    public string UpdateActiveTimeWindow { get; set; } = "";
    public int UpdateActiveDayBits { get; set; }
    public bool ResetCountdownOnUserMessage { get; set; } = true;

    public TimingSpec GlobalTimingSpec() => new()
    {
        Mode = UpdateTimingMode,
        IntervalSeconds = UpdateInterval,
        RandomOffsetSeconds = UpdateRandomOffset,
        IntervalMultiplier = UpdateIntervalMultiplier,
        MaxRetryCount = UpdateMaxRetryCount,
        StepSeconds = UpdateStepSeconds,
        MaxIntervalSeconds = UpdateMaxIntervalSeconds,
        SequenceSeconds = UpdateSequenceSeconds,
        SequenceLoop = UpdateSequenceLoop,
        ClockTimes = UpdateClockTimes,
        ActiveTimeWindow = UpdateActiveTimeWindow,
        ActiveDayBits = UpdateActiveDayBits,
        MinIntervalFloor = 5,
    };

    #endregion

    #region 群聊互动

    public bool ResetCountdownOnGroupMessage { get; set; } = true;

    #endregion

    #region 注入设置

    public bool ImplicitInjection { get; set; }

    #endregion

    #region 模式总开关

    public bool MasterStudyMode { get; set; } = true;
    public bool MasterTrackBMode { get; set; } = true;
    public bool MasterBombardMode { get; set; } = true;
    public bool MasterGameMode { get; set; } = true;
    public bool MasterSleepMode { get; set; } = true;
    public bool MasterDndMode { get; set; } = true;
    public bool MasterCuteMode { get; set; } = true;
    public bool MasterPeakMode { get; set; } = true;
    public bool MasterWorkMode { get; set; } = true;
    public bool MasterReportMode { get; set; } = true;
    public bool MasterScheduledTask { get; set; } = true;
    public bool MasterInterval { get; set; } = true;
    public bool MasterAwake { get; set; } = true;

    #endregion

    #region 自定义报点模式

    public List<CustomReportMode> CustomReportModes { get; set; } = [];
    public string? ActiveReportModeName { get; set; }

    #endregion

    #region 第二主动事件（Track B 第二主轨 · 自建任务库 & 多开主任务）

    public bool TrackBEnabled { get; set; }
    public List<TrackBTaskItem> TrackBTasks { get; set; } = [];
    public string? ActiveTrackBTaskName { get; set; }
    public string? TrackBBoundReportModeName { get; set; }
    public bool TrackBFollowBoundTiming { get; set; } = true;
    public bool TrackBSuppressInWorkMode { get; set; }
    public bool TrackBShowInOverlay { get; set; } = true;
    public int TrackBAlertSeconds { get; set; } = 30;

    public string TrackBTaskName { get; set; } = "自驱待办";
    public string TrackBTriggerMode { get; set; } = "Poke";
    public bool TrackBAutoLoop { get; set; } = true;
    public int TrackBMaxTimes { get; set; }
    public string TrackBPrompt { get; set; } =
        "[系统] 第二主动事件（Track B）触发：你当前正同时跟进「{task}」。请以轻量的一两句话向主人汇报或提醒，不要打断主线程。";

    public TimingMode TrackBTimingMode { get; set; } = TimingMode.Fixed;
    public int TrackBIntervalSeconds { get; set; } = 900;
    public int TrackBRandomOffsetSeconds { get; set; }
    public int TrackBIntervalMultiplier { get; set; } = 2;
    public int TrackBMaxRetryCount { get; set; } = 4;
    public int TrackBStepSeconds { get; set; } = 60;
    public int TrackBMaxIntervalSeconds { get; set; }
    public string TrackBSequenceSeconds { get; set; } = "300,600,900,1800";
    public bool TrackBSequenceLoop { get; set; }
    public string TrackBClockTimes { get; set; } = "10:00,15:00,20:00";
    public string TrackBActiveTimeWindow { get; set; } = "";
    public int TrackBActiveDayBits { get; set; }
    public bool TrackBResetOnInteraction { get; set; }

    public TimingSpec TrackBDirectTimingSpec() => new()
    {
        Mode = TrackBTimingMode,
        IntervalSeconds = TrackBIntervalSeconds,
        RandomOffsetSeconds = TrackBRandomOffsetSeconds,
        IntervalMultiplier = TrackBIntervalMultiplier,
        MaxRetryCount = TrackBMaxRetryCount,
        StepSeconds = TrackBStepSeconds,
        MaxIntervalSeconds = TrackBMaxIntervalSeconds,
        SequenceSeconds = TrackBSequenceSeconds,
        SequenceLoop = TrackBSequenceLoop,
        ClockTimes = TrackBClockTimes,
        ActiveTimeWindow = TrackBActiveTimeWindow,
        ActiveDayBits = TrackBActiveDayBits,
        MinIntervalFloor = 5,
    };

    #endregion

    #region 连环催办轰炸（BombardMode）

    public int BombardDefaultIntervalSeconds { get; set; } = 30;
    public int BombardDefaultMaxRounds { get; set; } = 5;
    public int BombardDefaultEscalateRound { get; set; } = 3;
    public bool BombardShowInOverlay { get; set; } = true;

    #endregion

    #region 学习模式（专注督导阶梯退避）

    public bool StudyModeEnabled { get; set; }
    public int StudyBaseIntervalSeconds { get; set; } = 30;
    public int StudyStepSeconds { get; set; } = 50;
    public int StudyMaxIntervalSeconds { get; set; } = 230;
    public int StudySessionMinutes { get; set; } = 45;
    public int StudyBreakMinutes { get; set; } = 10;
    public int StudyBreakIntervalSeconds { get; set; } = 180;

    /// <summary>
    /// 与「黑盒」插件的低头抓包规则联动（默认关闭）。
    /// 开启后进入学习阶段会自动启用该规则、放风/退出时暂停；未装黑盒或规则不存在时静默跳过。
    /// 关闭则完全不读写其它插件的数据，纯粹按本插件节律督导。
    /// </summary>
    public bool StudySyncBlackBox { get; set; }

    public string StudyPrompt { get; set; } =
        "【专注学习督导】主人专注学习中。1. 若接入状态感知与屏幕查看且正专心学习/看资料，则保持静默不打扰；2. 若发现未报备摸鱼/发呆/切游戏/离座，及时督促收心并调用 <ResetStudyFocus/> 重置巡检阶梯；3. 若主人主动提问，直击核心快速解答。";

    #endregion

    #region 定时任务

    public List<ScheduledTask> ScheduledTasks { get; set; } = [];

    #endregion

    #region 游戏陪伴模式

    public bool GameModeEnabled { get; set; }
    public int GamePokeIntervalSeconds { get; set; } = 60;
    public string GamePrompt { get; set; } =
        "(游戏陪伴报点：请主动使用深度视觉查看屏幕上的游戏画面现状，看看主人玩得怎么样，然后给予贴心的鼓励或实用的建议。若视觉功能不可用，就自然地和主人聊两句游戏相关话题)";

    #endregion

    #region 睡眠模式

    public int SleepDefaultHours { get; set; } = 8;
    public int SleepDefaultMinutes { get; set; }
    public bool SleepSilentGroup { get; set; } = true;
    public string SleepWakePrompt { get; set; } = "(已睡醒，恢复正常自主活动)";
    public string SleepGroupSilencePrompt { get; set; } =
        "[系统] 主人正在休息（睡眠模式中）。请忽略本条群聊消息，保持绝对安静：不要执行任何动作、不要调用任何功能、不要发送任何消息。如果模型必须输出回复，请只输出一个不包含任何标签的裸文本逗号「,」。";

    #endregion

    #region DeepSeek 峰谷模式

    public bool PeakModeEnabled { get; set; } = true;
    public bool PeakSuppressGameMode { get; set; } = true;
    public List<TimeRange> PeakHours { get; set; } =
    [
        new() { StartHour = 9, EndHour = 12 },
        new() { StartHour = 14, EndHour = 18 },
    ];
    public int PeakDayBits { get; set; } = (1 << (int)DayOfWeek.Monday) | (1 << (int)DayOfWeek.Tuesday)
        | (1 << (int)DayOfWeek.Wednesday) | (1 << (int)DayOfWeek.Thursday) | (1 << (int)DayOfWeek.Friday);
    public bool PeakHolidayExempt { get; set; } = true;
    public List<HolidayRange> PeakHolidays { get; set; } = HolidayPreset.CreateBuiltin();
    public bool PeakHolidayAutoFetch { get; set; }
    public int PeakHolidayFetchedYear { get; set; }

    #endregion

    #region 勿扰模式

    public bool DndModeEnabled { get; set; }
    public string DndPokeText { get; set; } =
        "(勿扰模式：主人暂时不想被打扰。禁止使用<speak>、<qchat>等会打扰主人的标签！你可以自主使用其他任何函数或工具做自己想做的事，比如玩浏览器、网络搜索、生图、在Q群聊天等。自主活动就好，不要打扰主人)";
    public string DndAllowedActions { get; set; } = "玩浏览器、网络搜索、生图、Q群聊天";

    #endregion

    #region 撒娇模式

    public bool CuteModeEnabled { get; set; }
    public int CuteMinIntervalSeconds { get; set; } = 20;
    public int CuteIdleThrottleSeconds { get; set; } = 60;
    public string CutePrompt { get; set; } =
        "(撒娇模式：多多主动找主人玩！主动发起话题、撩拨主人、表达想念。如果桌宠功能可用，请顺便使用桌宠在屏幕上活跃起来吸引主人注意；若不可用则忽略)";

    #endregion

    #region 工作模式

    public bool WorkModeEnabled { get; set; } = true;
    public int WorkStepTimeoutSeconds { get; set; } = 120;
    public int WorkPlanTimeoutSeconds { get; set; } = 90;
    public bool WorkAutoReport { get; set; } = true;
    public bool WorkSuppressCompanionModes { get; set; } = true;
    public int WorkMaxSteps { get; set; } = 20;
    public string WorkInjectedTools { get; set; } =
        "Python写代码跑脚本、ProcessService执行进程、FileService读写文件、BrowserService操作浏览器、SkillService加载技能、DeveloperTools平台控制";
    public bool CleanWorkSessionTasksOnExit { get; set; }

    #endregion

    #region 倒计时挂件（全局窗口）

    public bool ShowCountdownOverlay { get; set; } = true;
    public bool OverlayClockMode { get; set; }
    public bool OverlayShowRing { get; set; } = true;
    public bool OverlayShowCharName { get; set; } = true;
    public int OverlayScalePercent { get; set; } = 100;
    public int OverlayOpacityPercent { get; set; } = 100;
    public bool OverlayAvoidOtherWidgets { get; set; } = true;
    public double? OverlayPillX { get; set; }
    public double? OverlayPillY { get; set; }

    #endregion
}
