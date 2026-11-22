using BackendDotnet.Models;
using Dapper;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Polly;
using Polly.CircuitBreaker;

namespace BackendDotnet.Services;

public interface INluService
{
    Task<NluResult> AnalyzeAsync(NluRequest request, CancellationToken ct);
}

public sealed class RuleNluService : INluService
{
    private readonly IDbConnectionFactory _db;
    private readonly ILlmClient _llm;
    private readonly IConfiguration _config;
    private readonly ILogger<RuleNluService> _logger;

    private static readonly IAsyncPolicy<string?> NluLlmPolicy =
        Policy<string?>.Handle<Exception>(ex => ex is not OperationCanceledException)
            .RetryAsync(1)
            .WrapAsync(
                Policy<string?>.Handle<Exception>(ex => ex is not OperationCanceledException)
                    .CircuitBreakerAsync(3, TimeSpan.FromSeconds(30)));

    private static readonly Dictionary<string, string[]> IntentKeywords = new(StringComparer.Ordinal)
    {
        ["admission_score"] = ["điểm chuẩn", "điểm trúng tuyển", "điểm", "tổ hợp"],
        ["tuition"] = ["học phí", "tiền học", "chi phí đào tạo"],
        ["scholarship"] = ["học bổng", "miễn giảm"],
        ["admission_method"] = ["phương thức xét tuyển", "xét tuyển bằng học bạ", "xét học bạ", "thptqg", "xét thptqg"],
        ["major_info"] = ["ngành", "chuyên ngành", "mã ngành"],
        ["admission_schedule"] = ["lịch tuyển sinh", "lịch thi", "thời gian nhập học"],
        ["general_admission"] = ["tuyển sinh", "thi đại học", "đại học", "hồ sơ", "nhập học"],
        ["greeting"] = ["xin chào", "chào", "hello", "hi"],
        ["out_of_scope"] = ["thời tiết", "viết code", "chính trị", "bóng đá", "thể thao", "nấu phở", "viết bài luận"],
    };

    private static readonly string[] MajorNames =
    [
        "Công nghệ thông tin", "Khoa học máy tính", "Hệ thống thông tin",
        "Kỹ thuật phần mềm", "An toàn thông tin", "Kinh doanh", "Kinh tế",
        "Tài chính ngân hàng", "Kế toán", "Ngôn ngữ Anh", "Ngôn ngữ Hàn Quốc",
        "Ngôn ngữ Nhật Bản", "Truyền thông đa phương tiện", "Quảng cáo"
    ];

    public RuleNluService(
        IDbConnectionFactory db,
        ILlmClient llm,
        IConfiguration config,
        ILogger<RuleNluService> logger)
    {
        _db = db;
        _llm = llm;
        _config = config;
        _logger = logger;
    }

    public async Task<NluResult> AnalyzeAsync(NluRequest request, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        var ruleStarted = started;
        var normalized = Normalize(request.RawMessage);
        normalized = ExpandGlossary(normalized, request.TenantNluConfig);
        var matchText = RemoveDiacritics(normalized).ToLowerInvariant();

        var intent = DetectIntent(matchText);
        var entities = await DetectEntitiesAsync(normalized, ct);
        var ruleMs = (int)(Environment.TickCount64 - ruleStarted);

        var ruleMin = ParseDouble(_config["NLU_RULE_MIN_CONF"], 0.85);
        var refuseMin = ParseDouble(_config["NLU_REFUSE_MIN_CONF"], 0.90);
        var llmMs = 0;

        if (intent.Confidence < ruleMin || IsFollowUp(normalized))
        {
            var llmStart = Environment.TickCount64;
            try
            {
                var llmJson = await NluLlmPolicy.ExecuteAsync(
                    async () => await _llm.CompleteJsonAsync(
                        BuildLlmPrompt(request, normalized), ct));
                llmMs = (int)(Environment.TickCount64 - llmStart);
                if (!string.IsNullOrWhiteSpace(llmJson))
                {
                    var llmResult = ParseLlmResult(llmJson);
                    if (llmResult != null)
                    {
                        var llmStandalone = string.IsNullOrWhiteSpace(llmResult.StandaloneQuery)
                            ? normalized
                            : llmResult.StandaloneQuery;
                        var llmIntent = llmResult.Intent;
                        var llmRoute = RouteFor(llmIntent.Name, llmIntent.Confidence, refuseMin);
                        return BuildResult(normalized, llmStandalone, llmIntent, llmRoute, entities,
                            llmResult.Source, false, ruleMs, llmMs, started);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                llmMs = (int)(Environment.TickCount64 - llmStart);
                _logger.LogWarning(ex,
                    "NLU LLM fallback thất bại; dùng kết quả rule và passthrough. RequestId={RequestId}",
                    request.RequestId);
            }

            return BuildResult(normalized, normalized, intent,
                "passthrough", entities, "fallback", true, ruleMs, llmMs, started);
        }

        var route = RouteFor(intent.Name, intent.Confidence, refuseMin);
        var standalone = normalized;
        if (IsFollowUp(normalized) && request.RecentTurns.Count > 0)
        {
            standalone = normalized;
        }

        var configGreeting = ReadTenantMessage(request.TenantNluConfig, "greeting_message");
        if (intent.Name == "greeting" && !string.IsNullOrWhiteSpace(configGreeting))
        {
            standalone = normalized;
        }

        return BuildResult(normalized, standalone, intent, route, entities, "rule", false,
            ruleMs, llmMs, started);
    }

    private NluIntent DetectIntent(string matchText)
    {
        if (IsFollowUp(matchText))
            return new NluIntent { Name = "unknown", Confidence = 0.35 };

        var priority = new[]
        {
            "out_of_scope",
            "admission_schedule",
            "admission_score",
            "tuition",
            "scholarship",
            "admission_method",
            "major_info",
            "general_admission",
            "greeting",
        };

        foreach (var intentName in priority)
        {
            if (!IntentKeywords.TryGetValue(intentName, out var keywords))
                continue;
            if (keywords.Any(keyword =>
                matchText.Contains(RemoveDiacritics(keyword).ToLowerInvariant(), StringComparison.Ordinal)))
            {
                var confidence = intentName is "greeting" or "out_of_scope" ? 0.95 : 0.90;
                if (intentName == "admission_score"
                    && !matchText.Contains("diem", StringComparison.Ordinal)
                    && matchText.Contains("to hop", StringComparison.Ordinal))
                    confidence = 0.90;
                return new NluIntent
                {
                    Name = intentName,
                    Confidence = confidence
                };
            }
        }
        return new NluIntent { Name = "unknown", Confidence = 0.30 };
    }

    private async Task<IReadOnlyList<NluEntity>> DetectEntitiesAsync(string text, CancellationToken ct)
    {
        var entities = new List<NluEntity>();
        foreach (var yearText in new[] { "2023", "2024", "2025", "2026" })
        {
            if (text.Contains(yearText, StringComparison.Ordinal))
            {
                entities.Add(new NluEntity
                {
                    Type = "year",
                    Raw = yearText,
                    Canonical = yearText,
                    Confidence = 0.99,
                    Source = "rule"
                });
                break;
            }
        }

        foreach (var combination in Regex.Matches(text.ToUpperInvariant(), @"\b(A00|A01|B00|C00|D01|D07|D08)\b")
                     .Select(match => match.Value))
        {
            entities.Add(new NluEntity
            {
                Type = "subject_combination",
                Raw = combination,
                Canonical = combination,
                Confidence = 0.98,
                Source = "rule"
            });
        }

        var normalizedMajorText = RemoveDiacritics(text).ToLowerInvariant();
        foreach (var major in MajorNames)
        {
            var match = RemoveDiacritics(major).ToLowerInvariant();
            if (!normalizedMajorText.Contains(match, StringComparison.Ordinal))
                continue;

            var codeMatch = await MatchMajorInDatabaseAsync(major, ct);
            if (codeMatch == null)
            {
                _logger.LogWarning("NLU bỏ entity ngành không khớp catalog: {Major}", major);
                continue;
            }

            entities.Add(new NluEntity
            {
                Type = "major",
                Raw = major,
                Canonical = codeMatch,
                Confidence = 0.98,
                Source = "rule"
            });
            break;
        }

        return entities;
    }

    private async Task<string?> MatchMajorInDatabaseAsync(string major, CancellationToken ct)
    {
        try
        {
            using var conn = _db.CreateConnection();
            return await conn.ExecuteScalarAsync<string>(
                new CommandDefinition(
                    "SELECT code FROM majors WHERE name ILIKE @major OR code ILIKE @code LIMIT 1",
                    new { major = $"%{major}%", code = $"%{major}%"},
                    cancellationToken: ct));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không xác thực được entity ngành qua Dapper");
            return null;
        }
    }

    private static NluResult BuildResult(
        string normalized,
        string standalone,
        NluIntent intent,
        string route,
        IReadOnlyList<NluEntity> entities,
        string source,
        bool degraded,
        int ruleMs,
        int llmMs,
        long started)
    {
        var filters = new Dictionary<string, object>();
        var year = entities.FirstOrDefault(e => e.Type == "year" && e.Confidence >= 0.85);
        if (year != null)
            filters["metadata.year"] = year.Canonical;

        return new NluResult
        {
            NormalizedText = normalized,
            StandaloneQuery = standalone,
            Intent = intent,
            Route = route,
            Entities = entities,
            FilterHints = filters,
            Source = source,
            Degraded = degraded,
            TimingMs = new NluTiming
            {
                Rules = ruleMs,
                Llm = llmMs,
                Total = (int)(Environment.TickCount64 - started)
            }
        };
    }

    private static string RouteFor(string intent, double confidence, double refuseMin)
    {
        if (intent is "admission_score" or "tuition" or "scholarship"
            or "admission_method" or "major_info")
            return "hybrid";
        if (intent == "admission_schedule")
            return "semantic";
        if (intent == "general_admission")
            return "semantic";
        if (intent == "greeting")
            return "greeting";
        if (intent == "out_of_scope")
            return confidence >= refuseMin ? "refuse" : "hybrid";
        return "passthrough";
    }

    private static bool IsFollowUp(string text)
    {
        var lower = text.ToLowerInvariant();
        return lower is "nó" or "ngành đó" or "cái đó"
            || lower.StartsWith("còn ")
            || lower.StartsWith("vậy ")
            || lower.StartsWith("năm nào ")
            || lower.Contains("năm nào điểm");
    }

    private static string Normalize(string text)
    {
        var normalized = text.Normalize(NormalizationForm.FormC);
        return string.Join(" ", normalized.Split((char[]?)null,
            StringSplitOptions.RemoveEmptyEntries));
    }

    private static string ExpandGlossary(string text, string tenantConfig)
    {
        try
        {
            using var doc = JsonDocument.Parse(tenantConfig);
            if (!doc.RootElement.TryGetProperty("nlu", out var nlu)
                || !nlu.TryGetProperty("glossary", out var glossary)
                || glossary.ValueKind != JsonValueKind.Object)
                return text;

            var expanded = text;
            foreach (var item in glossary.EnumerateObject())
            {
                expanded = Regex.Replace(
                    expanded,
                    $@"(?<!\p{{L}}){Regex.Escape(item.Name)}(?!\p{{L}})",
                    item.Value.GetString() ?? item.Name,
                    RegexOptions.IgnoreCase);
            }
            return Normalize(expanded);
        }
        catch (JsonException)
        {
            return text;
        }
    }

    private static string RemoveDiacritics(string text)
    {
        var formD = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var c in formD)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC)
            .Replace('đ', 'd').Replace('Đ', 'D');
    }

    private static double ParseDouble(string? value, double fallback)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;

    private static string ReadTenantMessage(string json, string key)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("nlu", out var nlu)
                && nlu.TryGetProperty(key, out var value)
                    ? value.GetString() ?? string.Empty
                    : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string BuildLlmPrompt(NluRequest request, string normalized)
    {
        var history = string.Join("\n", request.RecentTurns.Take(4));
        return """
            Trả về đúng JSON: {"intent":{"name":"...","confidence":0.0},"standalone_query":"...",
            "entities":[],"filter_hints":{},"source":"llm"}.
            Không thay tenant_id. Chỉ dùng thông tin trong lịch sử.
            <HISTORY>
            """ + history + """
            </HISTORY>
            <USER_DATA>
            """ + normalized + """
            </USER_DATA>
            """;
    }

    private sealed class LlmParseResult
    {
        public NluIntent Intent { get; init; } = new();
        public string StandaloneQuery { get; init; } = string.Empty;
        public string Source { get; init; } = "llm";
    }

    private static LlmParseResult? ParseLlmResult(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("intent", out var intentEl)
                || !intentEl.TryGetProperty("name", out var nameEl)
                || !intentEl.TryGetProperty("confidence", out var confidenceEl))
                return null;

            var name = nameEl.GetString();
            if (string.IsNullOrWhiteSpace(name) || !confidenceEl.TryGetDouble(out var confidence))
                return null;

            var allowed = IntentKeywords.Keys.Append("unknown").Contains(name);
            if (!allowed)
                return null;

            var standalone = root.TryGetProperty("standalone_query", out var queryEl)
                ? queryEl.GetString() ?? string.Empty
                : string.Empty;
            return new LlmParseResult
            {
                Intent = new NluIntent { Name = name, Confidence = confidence },
                StandaloneQuery = standalone,
                Source = "llm"
            };
        }
        catch
        {
            return null;
        }
    }
}
