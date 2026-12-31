using System.Globalization;
using System.Text;

namespace Anchor.Core;

/// <summary>Filtering and CSV export for unlock records. Pure functions so the exported format is deterministic.</summary>
public static class UnlockLog
{
    /// <summary>Short kind key derived from the unlock target: app / site / group / other.</summary>
    public static string KindOf(UnlockRecord record)
    {
        var target = record.Target ?? "";
        if (target.StartsWith("app:", StringComparison.OrdinalIgnoreCase)) return "app";
        if (target.StartsWith("site:", StringComparison.OrdinalIgnoreCase)) return "site";
        if (target.StartsWith("group:", StringComparison.OrdinalIgnoreCase)) return "group";
        return "other";
    }

    public static string KindLabel(UnlockRecord record) => KindOf(record) switch
    {
        "app" => "应用",
        "site" => "网站",
        "group" => "服务组",
        _ => "其他",
    };

    /// <summary>
    /// Keyword search across target name, target key, reason and AI comment (case-insensitive). Multiple
    /// space-separated terms must all match. Kind is one of all / app / site / group / other.
    /// </summary>
    public static List<UnlockRecord> Filter(IEnumerable<UnlockRecord> records, string? keyword, string? kind)
    {
        var terms = (keyword ?? "").Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var wanted = (kind ?? "").Trim().ToLowerInvariant();
        return records
            .Where(r => wanted.Length == 0 || wanted == "all" || KindOf(r) == wanted)
            .Where(r => terms.Length == 0 || terms.All(t => Haystack(r).Contains(t, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private static string Haystack(UnlockRecord record)
        => string.Join("\n", new[] { record.TargetName, record.Target, record.Reason, record.AiComment });

    /// <summary>
    /// CSV with a Chinese header row and CRLF line endings. Fields with commas, quotes or newlines are quoted
    /// (quotes doubled); values starting with a formula character are prefixed with an apostrophe so spreadsheet
    /// apps do not evaluate user-written reasons as formulas. The caller writes the result as UTF-8 with BOM.
    /// </summary>
    public static string BuildCsv(IEnumerable<UnlockRecord> records)
    {
        var sb = new StringBuilder();
        sb.Append("时间,对象,服务标识,类型,时长(分钟),解锁理由,AI审核,AI评语,AI模型\r\n");
        foreach (var record in records)
        {
            var ai = !record.AiChecked ? "" : (record.AiApproved ? "通过" : "未通过");
            var fields = new[]
            {
                record.At.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                record.TargetName,
                record.Target,
                KindLabel(record),
                record.DurationMinutes.ToString(CultureInfo.InvariantCulture),
                record.Reason,
                ai,
                record.AiComment,
                record.AiModel,
            };
            sb.Append(string.Join(",", fields.Select(CsvField)));
            sb.Append("\r\n");
        }
        return sb.ToString();
    }

    private static string CsvField(string? raw)
    {
        var value = raw ?? "";
        if (value.Length > 0 && (value[0] == '=' || value[0] == '+' || value[0] == '-' || value[0] == '@'))
            value = "'" + value;
        if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
            value = "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }
}
