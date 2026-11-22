using BackendDotnet.Models;
using BackendDotnet.Services;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace BackendDotnet.Tests;

public class NluServiceTests
{
    private static RuleNluService Build(out Mock<ILlmClient> llm)
    {
        llm = new Mock<ILlmClient>();
        llm.Setup(x => x.CompleteJsonAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        var db = new Mock<IDbConnectionFactory>();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NLU_RULE_MIN_CONF"] = "0.85",
                ["NLU_REFUSE_MIN_CONF"] = "0.90",
            })
            .Build();
        var logger = new Mock<Microsoft.Extensions.Logging.ILogger<RuleNluService>>();
        return new RuleNluService(db.Object, llm.Object, config, logger.Object);
    }

    [Fact]
    public async Task Rule_NormalizesAndDetectsAdmissionScore2024()
    {
        var nlu = Build(out _);
        var result = await nlu.AnalyzeAsync(new NluRequest
        {
            RawMessage = "  Điểm   chuẩn   2024   ",
            RecentTurns = Array.Empty<string>(),
            TenantNluConfig = "{}",
            RequestId = "test-request"
        }, CancellationToken.None);

        Assert.Equal("Điểm chuẩn 2024", result.NormalizedText);
        Assert.Equal("admission_score", result.Intent.Name);
        Assert.Equal("hybrid", result.Route);
        Assert.Contains(result.Entities, entity => entity.Type == "year" && entity.Canonical == "2024");
    }

    [Fact]
    public async Task Rule_DetectsGreetingAndNoRetrievalRoute()
    {
        var nlu = Build(out _);
        var result = await nlu.AnalyzeAsync(new NluRequest
        {
            RawMessage = "Xin chào",
            RecentTurns = Array.Empty<string>(),
            TenantNluConfig = "{}",
            RequestId = "test-request"
        }, CancellationToken.None);

        Assert.Equal("greeting", result.Intent.Name);
        Assert.Equal("greeting", result.Route);
    }

    [Fact]
    public async Task Rule_OutOfScopeAboveRefuseThresholdRefuses()
    {
        var nlu = Build(out _);
        var result = await nlu.AnalyzeAsync(new NluRequest
        {
            RawMessage = "Thời tiết hôm nay thế nào?",
            RecentTurns = Array.Empty<string>(),
            TenantNluConfig = "{}",
            RequestId = "test-request"
        }, CancellationToken.None);

        Assert.Equal("out_of_scope", result.Intent.Name);
        Assert.Equal("refuse", result.Route);
    }

    [Fact]
    public async Task Rule_UnknownFallsBackToPassthrough()
    {
        var nlu = Build(out var llm);
        var result = await nlu.AnalyzeAsync(new NluRequest
        {
            RawMessage = "Câu hỏi khá mơ hồ",
            RecentTurns = Array.Empty<string>(),
            TenantNluConfig = "{}",
            RequestId = "test-request"
        }, CancellationToken.None);

        Assert.Equal("passthrough", result.Route);
        llm.Verify(x => x.CompleteJsonAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Golden_NluIntentAndRouteMeetBaseline()
    {
        var goldenPath = Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "docs", "verification", "nlu-golden.jsonl");
        goldenPath = Path.GetFullPath(goldenPath);
        Assert.True(File.Exists(goldenPath), $"Không tìm thấy bộ vàng: {goldenPath}");

        var nlu = Build(out _);
        var lines = await File.ReadAllLinesAsync(goldenPath);
        var cases = lines.Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => System.Text.Json.JsonDocument.Parse(line))
            .ToList();

        Assert.True(cases.Count >= 40, $"Bộ vàng chỉ có {cases.Count} dòng");

        var intentMatches = 0;
        var routeMatches = 0;
        var inScopeRefusals = 0;
        var mismatches = new List<string>();
        foreach (var doc in cases)
        {
            var root = doc.RootElement;
            var input = root.GetProperty("input").GetString() ?? string.Empty;
            var expectedIntent = root.GetProperty("expected_intent").GetString();
            var expectedRoute = root.GetProperty("expected_route").GetString();
            var result = await nlu.AnalyzeAsync(new NluRequest
            {
                RawMessage = input,
                RecentTurns = root.GetProperty("history").EnumerateArray()
                    .Select(item => item.GetString() ?? string.Empty)
                    .ToList(),
                TenantNluConfig = "{}",
                RequestId = "golden"
            }, CancellationToken.None);

            if (result.Intent.Name == expectedIntent)
                intentMatches++;
            else
                mismatches.Add($"{input} => {result.Intent.Name}, expected {expectedIntent}");
            if (result.Route == expectedRoute)
                routeMatches++;
            if (expectedIntent != "out_of_scope" && result.Route == "refuse")
                inScopeRefusals++;
        }

        var intentAccuracy = (double)intentMatches / cases.Count;
        var routeAccuracy = (double)routeMatches / cases.Count;
        Assert.True(intentAccuracy >= 0.90,
            $"Intent accuracy {intentAccuracy:P1}: {string.Join("; ", mismatches)}");
        Assert.True(routeAccuracy >= 0.90, $"Route accuracy {routeAccuracy:P1}");
        Assert.Equal(0, inScopeRefusals);
    }
}
