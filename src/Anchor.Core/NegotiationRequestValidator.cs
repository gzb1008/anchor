using System.Text.RegularExpressions;

namespace Anchor.Core;

public sealed class NegotiationRequestCheck
{
    public bool Valid { get; init; }
    public string Error { get; init; } = "";
}

/// <summary>
/// Cheap pre-check for AI unlock requests. The AI still judges whether a reason is legitimate; this only
/// rejects obviously invalid requests that omit either the purpose/reason or the requested duration, so they
/// never reach the model and never consume a negotiation round.
/// </summary>
public static class NegotiationRequestValidator
{
    // Explicit durations: Arabic/Chinese numerals + time unit, half an hour, English number words.
    // Bare Chinese "分" is deliberately not accepted (e.g. "十分感谢" is gratitude, not a duration).
    private static readonly Regex DurationRegex = new(
        @"(?:" +
        @"\d+(?:\.\d+)?\s*(?:分钟|分|秒钟|秒|个小时|小时|钟头|min(?:ute)?s?|mins?|hours?|hrs?|h|seconds?|secs?)(?![a-zA-Z])" +
        @"|[零〇一二两三四五六七八九十百半几]+\s*(?:个)?(?:半小时|小时|钟头|刻钟|分钟|秒钟|秒)" +
        @"|half\s+an\s+hour|an\s+hour|a\s+minute|a\s+few\s+minutes" +
        @"|\b(?:one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|fifteen|twenty|thirty|forty|fifty)\s+(?:minutes?|mins?|hours?|hrs?|seconds?|secs?)\b" +
        @")",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex FillerRegex = new(
        @"(我想要|我想用|我想|我要用|我要|我需要|需要|想要|想用|用一下|使用|允许我|让我|麻烦|请|能不能|可不可以|可以吗|行不行|好吗|行吗|大概|大约|左右|最多|至少|只要|一下|一点|一会儿|一会|十分感谢|非常感谢|感谢|谢谢|我|你|您|的|了|吗|呢|吧|啊|呀|给|来|去|要|想|用|能|可以|可|只|帮|帮忙|和|跟|就|先|再|都|还|也|" +
        @"\b(?:i|me|my|we|our|you|your|need|want|would|like|to|use|using|for|please|about|around|just|only|some|a|an|the|maybe|can|could|give|have|has|it|is|ok|okay|yes|be|able|enough|few)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static NegotiationRequestCheck Validate(string? message, IEnumerable<string>? earlierUserMessages = null)
    {
        var current = (message ?? "").Trim();
        if (current.Length == 0)
            return Fail("请同时写清正当理由和需要的时间，例如：要查一条课程资料，需要 10 分钟。");
        if (!DurationRegex.IsMatch(current))
            return Fail("请写清你希望使用的时间（例如“10 分钟”“半小时”）。只写理由、不写时间不算有效请求。");
        var hasEarlierReason = earlierUserMessages is not null && earlierUserMessages.Any(HasReason);
        if (!hasEarlierReason && !HasReason(current))
            return Fail("请同时写清正当理由和需要的时间，例如“要查一条课程资料，需要 10 分钟”；只写“给我 5 分钟”不算有效请求。");
        return new NegotiationRequestCheck { Valid = true };
    }

    public static bool HasDuration(string? message) => !string.IsNullOrWhiteSpace(message) && DurationRegex.IsMatch(message);

    public static bool HasReason(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        var withoutDuration = DurationRegex.Replace(message, " ");
        var withoutFillers = FillerRegex.Replace(withoutDuration, " ");
        var meaningful = Regex.Matches(withoutFillers, @"[\p{L}\p{N}]").Count;
        return meaningful >= 2;
    }

    private static NegotiationRequestCheck Fail(string error) => new() { Valid = false, Error = error };
}
