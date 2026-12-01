using System.Text.Json;
using Spagoszohobook.Services.Documents;

namespace Spagoszohobook.Services;

public sealed class ZohoBooksSessionService(IHttpContextAccessor context, IUserContext user, ZohoBooksOAuthService oauth)
{
    public async Task<ZohoBooksToken?> GetAsync(CancellationToken ct)
    {
        if (!user.IsAuthenticated || user.UserKey is null) return null;
        var session = context.HttpContext!.Session;
        var json = session.GetString("ZohoBooks:Token");
        if (json is null) return null;
        ZohoBooksToken? token;
        try { token = JsonSerializer.Deserialize<ZohoBooksToken>(json); }
        catch (JsonException) { session.Remove("ZohoBooks:Token"); return null; }
        if (token?.UserKey != user.UserKey) return null;
        if (token.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            token = await oauth.RefreshAsync(token, ct);
            session.SetString("ZohoBooks:Token", JsonSerializer.Serialize(token));
        }
        return token;
    }
}
