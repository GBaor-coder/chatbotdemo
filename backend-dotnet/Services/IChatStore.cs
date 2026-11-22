using BackendDotnet.Models;

namespace BackendDotnet.Services;

public interface IChatStore
{
    Task<string> EnsureSessionAsync(string? sessionId, string tenantId, string userId, string title);
    Task SaveMessageAsync(string sessionId, string role, string content, List<object>? sources = null, string? metadataJson = null);
    Task<List<ChatMessageDto>> GetRecentTurnsAsync(string sessionId, string tenantId, int count)
        => Task.FromResult(new List<ChatMessageDto>());
    Task<string> GetTenantNluConfigAsync(string tenantId)
        => Task.FromResult("{}");
}
