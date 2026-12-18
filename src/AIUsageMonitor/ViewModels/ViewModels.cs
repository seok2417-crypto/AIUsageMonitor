using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using AIUsageMonitor.Core;

namespace AIUsageMonitor.ViewModels;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}

public enum Tone { Neutral, Ok, Info, Warning, Critical }

/// <summary>기간별 한도 한 줄. 큰 숫자와 막대는 모두 "사용률"이다.</summary>
public sealed class WindowViewModel : Observable
{
    string _name = "", _percent = "—", _remaining = "", _resetClock = "", _resetCountdown = "", _resetLine = "", _warning = "", _warningGlyph = "", _observedNote = "";
    double _fraction;
    string _forecastText = "";
    bool _isPrimary, _hasWarning, _hasPercent, _resetPassed, _isStale;
    Tone _warningTone;

    public string Id { get; set; } = "";
    public string Name { get => _name; set => Set(ref _name, value); }
    public string PercentText { get => _percent; set => Set(ref _percent, value); }
    public bool HasPercent { get => _hasPercent; set => Set(ref _hasPercent, value); }
    public double Fraction { get => _fraction; set => Set(ref _fraction, value); }
    public string RemainingText { get => _remaining; set => Set(ref _remaining, value); }
    public string ResetClock { get => _resetClock; set => Set(ref _resetClock, value); }
    public string ResetCountdown { get => _resetCountdown; set => Set(ref _resetCountdown, value); }
    public string ResetLine { get => _resetLine; set => Set(ref _resetLine, value); }
    public bool ResetPassed { get => _resetPassed; set => Set(ref _resetPassed, value); }
    public bool IsPrimary { get => _isPrimary; set => Set(ref _isPrimary, value); }
    public bool HasWarning { get => _hasWarning; set => Set(ref _hasWarning, value); }
    public string WarningText { get => _warning; set => Set(ref _warning, value); }
    public string WarningGlyph { get => _warningGlyph; set => Set(ref _warningGlyph, value); }
    public Tone WarningTone { get => _warningTone; set => Set(ref _warningTone, value); }
    public string ObservedNote { get => _observedNote; set => Set(ref _observedNote, value); }
    public string ForecastText { get => _forecastText; private set => Set(ref _forecastText, value); }
    public bool IsStale { get => _isStale; set => Set(ref _isStale, value); }

    public void Update(UsageWindow w, bool primary, DateTimeOffset now, TimeZoneInfo tz, DateTimeOffset? snapshotObserved,
        SourceKind source = SourceKind.None, QuotaOutlook? forecast = null)
    {
        Id = w.Id;
        Name = w.Group != null ? $"{w.Group} · {w.DisplayName}" : w.DisplayName;
        IsPrimary = primary;
        HasPercent = w.UsedPercent.HasValue;
        PercentText = TimeText.Percent(w.UsedPercent);
        Fraction = w.BarFraction;
        RemainingText = w.RemainingPercent is double r ? $"잔여 {TimeText.Percent(r)}%" : "잔여 정보 없음";
        if (w.ResetsAtUtc is DateTimeOffset reset)
        {
            ResetPassed = reset <= now;
            ResetClock = TimeText.ClockLabel(reset, now, tz);
            ResetCountdown = ResetPassed ? "초기화 확인 중" : TimeText.Countdown(reset, now);
        }
        else
        {
            ResetPassed = false;
            ResetClock = "초기화 시각 없음";
            ResetCountdown = "";
        }
        ResetLine = TimeText.ResetLine(w.ResetsAtUtc, now, tz);
        ForecastText = forecast != null ? TimeText.QuotaOutlookLine(forecast, now, tz) : "";

        var used = w.UsedPercent ?? 0;
        if (w.UsedPercent is null) { HasWarning = false; WarningText = ""; }
        else if (used >= 100) { HasWarning = true; WarningTone = Tone.Critical; WarningGlyph = ""; WarningText = "한도 도달"; }
        else if (used >= 95) { HasWarning = true; WarningTone = Tone.Critical; WarningGlyph = ""; WarningText = "95% 이상"; }
        else if (used >= 80) { HasWarning = true; WarningTone = Tone.Warning; WarningGlyph = ""; WarningText = "80% 이상"; }
        else { HasWarning = false; WarningText = ""; }

        var observed = w.ObservedAtUtc ?? snapshotObserved;
        IsStale = observed is DateTimeOffset o && now - o > Freshness.For(w.ObservationSource ?? source);
        ObservedNote = observed.HasValue ? (IsStale ? "오래된 정보 · " : "") + TimeText.Checked(observed, now, tz) : "관측 시각 없음";
    }
}

public sealed class WindowGroupViewModel
{
    public string Name { get; }
    public ObservableCollection<WindowViewModel> Windows { get; } = new();
    public WindowGroupViewModel(string name) => Name = name;
}

public sealed class ProviderCardViewModel : Observable
{
    string _account = "", _statusText = "", _statusGlyph = "", _checked = "", _emptyTitle = "", _emptyMessage = "", _actionText = "", _note = "", _banner = "";
    bool _hasData, _isVisible = true, _hasAction, _isRefreshing, _hasBanner, _isLastKnown, _preferWide, _useTwoColumnWindows;
    Tone _statusTone;

    public ProviderCardViewModel(ProviderId p) { Provider = p; Name = ProviderInfo.Name(p); }

    public ProviderId Provider { get; }
    public string Name { get; }
    public bool IsClaude => Provider == ProviderId.Claude;
    public bool IsAntigravity => Provider == ProviderId.Antigravity;
    public ObservableCollection<WindowViewModel> Windows { get; } = new();
    public ObservableCollection<WindowGroupViewModel> WindowGroups { get; } = new();
    public bool UseTwoColumnWindows { get => _useTwoColumnWindows; private set => Set(ref _useTwoColumnWindows, value); }

    public void SetWideLayout(bool wide)
    {
        _preferWide = wide;
        UseTwoColumnWindows = IsAntigravity && _preferWide && WindowGroups.Count >= 2;
    }

    /// <summary>
    /// Antigravity 한도를 모델 그룹별(Gemini → Claude·GPT)로 묶고, 각 그룹 안에서 5시간 → 주간 순으로 정렬한다.
    /// 트레이 팝업(2x2)과 대시보드(세로/2열)가 동일한 정렬 기준을 공유한다.
    /// </summary>
    internal static IReadOnlyList<UsageWindow> OrderWindows(ProviderId provider, IReadOnlyList<UsageWindow> windows)
    {
        if (provider != ProviderId.Antigravity || windows.Count <= 1) return windows;
        var seenOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var w in windows)
        {
            var g = w.Group ?? "";
            if (!seenOrder.ContainsKey(g)) seenOrder[g] = seenOrder.Count;
        }
        static int GroupRank(string? group) => group switch
        {
            "Gemini" => 0,
            "Claude·GPT" => 1,
            _ => 2,
        };
        return windows
            .Select((w, index) => (w, index))
            .OrderBy(x => GroupRank(x.w.Group))
            .ThenBy(x => seenOrder[x.w.Group ?? ""])
            .ThenBy(x => x.w.DurationMinutes ?? long.MaxValue)
            .ThenBy(x => x.index)
            .Select(x => x.w)
            .ToList();
    }

    public string AccountLine { get => _account; set => Set(ref _account, value); }
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }
    public string StatusGlyph { get => _statusGlyph; set => Set(ref _statusGlyph, value); }
    public Tone StatusTone { get => _statusTone; set => Set(ref _statusTone, value); }
    public string CheckedText { get => _checked; set => Set(ref _checked, value); }
    public bool HasData { get => _hasData; set => Set(ref _hasData, value); }
    public bool IsLastKnown { get => _isLastKnown; set => Set(ref _isLastKnown, value); }
    public bool IsVisible { get => _isVisible; set => Set(ref _isVisible, value); }
    public string EmptyTitle { get => _emptyTitle; set => Set(ref _emptyTitle, value); }
    public string EmptyMessage { get => _emptyMessage; set => Set(ref _emptyMessage, value); }
    public string ActionText { get => _actionText; set => Set(ref _actionText, value); }
    public bool HasAction { get => _hasAction; set => Set(ref _hasAction, value); }
    public string ActionId { get; private set; } = "";
    public bool IsRefreshing { get => _isRefreshing; set => Set(ref _isRefreshing, value); }
    public string SourceNote { get => _note; set => Set(ref _note, value); }
    public string BannerText { get => _banner; set => Set(ref _banner, value); }
    public bool HasBanner { get => _hasBanner; set => Set(ref _hasBanner, value); }

    public ProviderSnapshot? Snapshot { get; private set; }

    public void Update(ProviderSnapshot s, DateTimeOffset now, TimeZoneInfo tz, bool claudeLinked, bool claudeLinkCurrent,
        bool claudeLoginNeeded = false, DateTimeOffset? rateLimitRetry = null, IReadOnlyDictionary<string, QuotaOutlook>? forecasts = null,
        bool claudeAuthRefreshing = false)
    {
        Snapshot = s;
        var status = ProviderStateMachine.EffectiveStatus(s, now);
        var authRefreshing = claudeAuthRefreshing && Provider == ProviderId.Claude &&
            (status == SourceStatus.AuthRequired || s.RetryError == CollectErrorKind.AuthRequired);
        var displayStatus = authRefreshing && status == SourceStatus.AuthRequired ? SourceStatus.Loading : status;
        var retryAt = rateLimitRetry ?? (s.RetryError == CollectErrorKind.RateLimited ? s.NextRetryUtc : null);
        var rateLimited = status == SourceStatus.RateLimited || retryAt > now;
        var retryNote = retryAt is DateTimeOffset retry && retry > now
            ? $"사용량 조회 제한 · {TimeText.ClockLabel(retry, now, tz)} 자동 확인 예정"
            : s.IsRefreshing ? "사용량을 다시 확인하고 있습니다." : "사용량 조회 제한 · 잠시 후 다시 확인합니다.";
        IsRefreshing = s.IsRefreshing || authRefreshing;
        HasData = s.HasData;
        IsLastKnown = s.IsLastKnown || displayStatus != SourceStatus.Ok;

        var plan = s.Account?.Plan;
        var email = Core.Privacy.MaskEmail(s.Account?.Email);
        AccountLine = (string.IsNullOrEmpty(plan), string.IsNullOrEmpty(email)) switch
        {
            (false, false) => $"{plan} · {email}",
            (false, true) => plan!,
            (true, false) => email,
            _ => s.HasData && !IsAntigravity ? "계정 정보 확인 불가" : "",
        };

        (StatusText, StatusGlyph, StatusTone) = (rateLimited ? SourceStatus.RateLimited : displayStatus) switch
        {
            SourceStatus.Ok when s.IsLastKnown => ("마지막 확인값", "", Tone.Info),
            SourceStatus.Ok => ("정상", "", Tone.Ok),
            SourceStatus.Stale => ("오래된 정보", "", Tone.Warning),
            SourceStatus.Loading => ("확인 중", "", Tone.Neutral),
            SourceStatus.NotConfigured => ("연결 필요", "", Tone.Info),
            SourceStatus.NotInstalled => ("설치 필요", "", Tone.Info),
            SourceStatus.AuthRequired => ("로그인 필요", "", Tone.Warning),
            SourceStatus.Unsupported => ("미지원", "", Tone.Neutral),
            SourceStatus.RateLimited => ("잠시 대기", "", Tone.Warning),
            _ => ("확인 실패", "", Tone.Critical),
        };
        if (IsRefreshing && displayStatus is SourceStatus.Loading) StatusText = "확인 중";

        var checkedText = TimeText.Checked(s.ObservedAtUtc, now, tz);
        CheckedText = s.HasData
            ? (IsLastKnown ? $"마지막 확인값 · {checkedText}" : checkedText)
            : (s.LastAttemptUtc is DateTimeOffset a ? $"{TimeText.Checked(a, now, tz)} 시도" : "");

        // 데이터 없음 / 상태 안내
        EmptyTitle = displayStatus switch
        {
            SourceStatus.Loading => "한도를 확인하고 있습니다",
            SourceStatus.NotConfigured when Provider == ProviderId.Claude && claudeLinked => "Claude Code 응답을 기다리는 중",
            SourceStatus.NotConfigured => $"{Name} 연결이 필요합니다",
            SourceStatus.NotInstalled => $"{Name}를 찾지 못했습니다",
            SourceStatus.AuthRequired => "로그인이 필요합니다",
            SourceStatus.Unsupported => "구독 한도 정보 없음",
            SourceStatus.RateLimited => "잠시 후 다시 확인합니다",
            _ => "한도를 확인하지 못했습니다",
        };
        EmptyMessage = rateLimited
            ? retryNote
            : authRefreshing
                ? "Claude 로그인을 자동으로 갱신하고 있습니다."
                : s.Message ?? (displayStatus == SourceStatus.Loading ? "처음 연결은 몇 초 걸릴 수 있습니다." : "");

        (ActionId, ActionText) = (Provider, displayStatus) switch
        {
            (ProviderId.Claude, _) when claudeLoginNeeded => ("login-claude", "Claude 다시 로그인"),
            (ProviderId.Claude, SourceStatus.NotConfigured) when !claudeLinked => ("link-claude", "Claude 연동하기"),
            (ProviderId.Claude, _) when s.Source == SourceKind.ClaudeStatusline && claudeLinked && !claudeLinkCurrent => ("link-claude", "다시 연동하기"),
            (_, _) when rateLimited && retryAt > now => ("", ""),
            (_, SourceStatus.Failed or SourceStatus.RateLimited) => ("retry", "다시 시도"),
            (_, SourceStatus.AuthRequired or SourceStatus.NotInstalled) => ("help", "연결 방법 보기"),
            _ => ("", ""),
        };
        HasAction = ActionId != "";

        // 실패 중 캐시 표시 시 상단 안내
        if (s.HasData && claudeLoginNeeded)
        {
            BannerText = "계정 직접 조회를 다시 시작하려면 Claude Code에 로그인해 주세요.";
            HasBanner = true;
        }
        else if (s.HasData && rateLimited)
        {
            BannerText = retryNote;
            HasBanner = true;
        }
        else if (s.HasData && displayStatus is not (SourceStatus.Ok or SourceStatus.Loading))
        {
            BannerText = displayStatus == SourceStatus.Stale
                ? (s.Source == SourceKind.ClaudeStatusline
                    ? "Claude Code를 사용하지 않는 동안은 갱신되지 않습니다. 아래는 마지막 확인값입니다."
                    : "한동안 새 값을 받지 못했습니다. 아래는 마지막 확인값입니다.")
                : $"{s.Message ?? "새 값을 가져오지 못했습니다."} 아래는 마지막 확인값입니다.";
            HasBanner = true;
        }
        else if (s.UsageBlocked == true)
        {
            BannerText = "제공자가 현재 사용 제한 상태로 알리고 있습니다.";
            HasBanner = true;
        }
        else if (s.HasData && s.Windows.Any(w => w.UsedPercent >= 100))
        {
            BannerText = "한도에 도달한 구간이 있어 다른 구간이 여유로워도 사용이 제한될 수 있습니다.";
            HasBanner = true;
        }
        else if (s.HasData && displayStatus == SourceStatus.Ok && s.Message != null && !authRefreshing)
        {
            BannerText = s.Message; // 원격 조회는 실패했지만 다른 출처의 더 최근 값을 표시 중
            HasBanner = true;
        }
        else { HasBanner = false; BannerText = ""; }

        SourceNote = s.Source switch
        {
            SourceKind.CodexAppServer => "Codex App Server · 이 계정 전체 사용량",
            SourceKind.ClaudeStatusline => "Claude Code 상태줄 · Claude Code 응답 시 갱신",
            SourceKind.ClaudeOAuthUsage => "Claude 계정 직접 조회",
            SourceKind.AntigravityCli => "Antigravity CLI · 모델 그룹별 한도",
            SourceKind.DevSimulation => "개발용 시뮬레이션 데이터",
            _ => "",
        };

        // 구간 목록 제자리 갱신(포커스·스크롤 유지)
        var windows = OrderWindows(Provider, s.Windows);
        while (Windows.Count > windows.Count) Windows.RemoveAt(Windows.Count - 1);
        for (int i = 0; i < windows.Count; i++)
        {
            if (i >= Windows.Count) Windows.Add(new WindowViewModel());
            var w = windows[i];
            var forecast = forecasts != null && forecasts.TryGetValue(w.Id, out var outlook) ? outlook : null;
            var isPrimary = i == 0 || (IsAntigravity && !string.Equals(w.Group, windows[i - 1].Group, StringComparison.Ordinal));
            Windows[i].Update(w, isPrimary, now, tz, s.ObservedAtUtc, s.Source, forecast);
        }
        SyncWindowGroups(windows);
    }

    void SyncWindowGroups(IReadOnlyList<UsageWindow> ordered)
    {
        if (!IsAntigravity || ordered.Count <= 2)
        {
            if (WindowGroups.Count > 0) WindowGroups.Clear();
            UseTwoColumnWindows = false;
            return;
        }
        var grouped = new List<(string name, List<WindowViewModel> items)>();
        for (int i = 0; i < ordered.Count; i++)
        {
            var g = ordered[i].Group ?? "";
            if (grouped.Count == 0 || !string.Equals(grouped[^1].name, g, StringComparison.Ordinal))
                grouped.Add((g, [Windows[i]]));
            else
                grouped[^1].items.Add(Windows[i]);
        }
        var sameShape = grouped.Count == WindowGroups.Count &&
            Enumerable.Range(0, grouped.Count).All(idx =>
                WindowGroups[idx].Name == grouped[idx].name &&
                WindowGroups[idx].Windows.SequenceEqual(grouped[idx].items));
        if (!sameShape)
        {
            WindowGroups.Clear();
            foreach (var (name, items) in grouped)
            {
                var groupVm = new WindowGroupViewModel(name);
                foreach (var item in items) groupVm.Windows.Add(item);
                WindowGroups.Add(groupVm);
            }
        }
        UseTwoColumnWindows = _preferWide && WindowGroups.Count >= 2;
    }
}

public sealed class ResetItemViewModel
{
    public required ProviderId Provider { get; init; }
    public bool IsClaude => Provider == ProviderId.Claude;
    public bool IsAntigravity => Provider == ProviderId.Antigravity;
    public required string Title { get; init; }
    public required string Clock { get; init; }
    public required string Countdown { get; init; }

    public static List<ResetItemViewModel> Build(IEnumerable<ProviderSnapshot> snaps, DateTimeOffset now, TimeZoneInfo tz, int max)
    {
        return snaps
            .Where(s => s.HasData)
            .SelectMany(s => s.Windows.Where(w => w.ResetsAtUtc != null).Select(w => (s.Provider, w)))
            .OrderBy(x => x.w.ResetsAtUtc <= now ? 0 : 1).ThenBy(x => x.w.ResetsAtUtc)
            .Take(max)
            .Select(x => new ResetItemViewModel
            {
                Provider = x.Provider,
                Title = string.Join(" · ", new[] { ProviderInfo.Name(x.Provider), x.w.Group, x.w.DisplayName }.Where(part => part != null)),
                Clock = TimeText.ClockLabel(x.w.ResetsAtUtc!.Value, now, tz),
                Countdown = x.w.ResetsAtUtc <= now ? "초기화 확인 중" : TimeText.Countdown(x.w.ResetsAtUtc.Value, now),
            })
            .ToList();
    }
}

public static class TrayText
{
    /// <summary>트레이 툴팁(최대 127자).</summary>
    public static string Tooltip(IEnumerable<ProviderSnapshot> snaps, DateTimeOffset now, bool claudeAuthRefreshing = false)
    {
        var lines = new List<string> { "AIUsageMonitor" };
        foreach (var s in snaps)
        {
            var status = ProviderStateMachine.EffectiveStatus(s, now);
            if (claudeAuthRefreshing && s.Provider == ProviderId.Claude && status == SourceStatus.AuthRequired)
                status = SourceStatus.Loading;
            string body;
            if (s.HasData)
            {
                body = string.Join(" · ", s.Windows.Take(2).Select(w =>
                    $"{(s.Provider == ProviderId.Antigravity && w.Group != null ? w.Group + " " : "")}{Short(w)} {TimeText.Percent(w.UsedPercent)}%"));
                if (status != SourceStatus.Ok || s.IsLastKnown) body += " (이전 값)";
            }
            else body = status switch
            {
                SourceStatus.NotConfigured => "연결 필요",
                SourceStatus.NotInstalled => "설치 필요",
                SourceStatus.AuthRequired => "로그인 필요",
                SourceStatus.Loading => "확인 중",
                _ => "확인 실패",
            };
            lines.Add($"{ProviderInfo.Name(s.Provider)} {body}");
        }
        var text = string.Join("\n", lines);
        return text.Length <= 127 ? text : text[..126] + "…";
    }

    static string Short(UsageWindow w) => w.DurationMinutes switch
    {
        300 => "5시간",
        10080 => "주간",
        long m when m % 1440 == 0 => $"{m / 1440}일",
        long m when m % 60 == 0 => $"{m / 60}시간",
        _ => w.DisplayName,
    };
}
