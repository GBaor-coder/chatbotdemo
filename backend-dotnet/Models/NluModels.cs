namespace BackendDotnet.Models;

public sealed class NluRequest
{
    public required string RawMessage { get; init; }
    public required IReadOnlyList<string> RecentTurns { get; init; }
    public required string TenantNluConfig { get; init; }
    public required string RequestId { get; init; }
}

public sealed class NluIntent
{
    public string Name { get; init; } = "unknown";
    public double Confidence { get; init; }
}

public sealed class NluEntity
{
    public string Type { get; init; } = string.Empty;
    public string Raw { get; init; } = string.Empty;
    public string Canonical { get; init; } = string.Empty;
    public double Confidence { get; init; }
    public string Source { get; init; } = "rule";
}

public sealed class NluTiming
{
    public int Rules { get; init; }
    public int Llm { get; init; }
    public int Total { get; init; }
}

public sealed class NluResult
{
    public string NormalizedText { get; init; } = string.Empty;
    public string StandaloneQuery { get; init; } = string.Empty;
    public NluIntent Intent { get; init; } = new();
    public string Route { get; init; } = "passthrough";
    public IReadOnlyList<NluEntity> Entities { get; init; } = Array.Empty<NluEntity>();
    public IReadOnlyDictionary<string, object> FilterHints { get; init; } =
        new Dictionary<string, object>();
    public string Source { get; init; } = "rule";
    public bool Degraded { get; init; }
    public NluTiming TimingMs { get; init; } = new();
}
