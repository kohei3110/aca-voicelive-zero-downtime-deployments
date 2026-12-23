using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Zdd.Core.Security;

public static class TokenKinds
{
    /// <summary>WebSocket 接続用の短命チケット（ブラウザーは WebSocket にヘッダーを付けられない）。</summary>
    public const string Ticket = "ticket";
    /// <summary>ロールオーバー用。旧セッションが発行し、新セッションが会話を引き継ぐ。</summary>
    public const string Resume = "resume";
}

public sealed record TokenClaims(string Kind, string Subject, string ConversationId, long Seq, DateTimeOffset ExpiresAt);

/// <summary>HMAC-SHA256 で署名した短命トークン。形式は base64url(payload).base64url(signature)。</summary>
public sealed class TokenService(string signingKey, TimeProvider? clock = null)
{
    readonly byte[] _key = Encoding.UTF8.GetBytes(signingKey);
    readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public string Issue(string kind, string subject, string conversationId, TimeSpan ttl, long seq = 0)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            k = kind, s = subject, c = conversationId, q = seq,
            e = _clock.GetUtcNow().Add(ttl).ToUnixTimeSeconds(),
        });
        var body = Base64Url(payload);
        return $"{body}.{Base64Url(Sign(body))}";
    }

    public bool TryValidate(string? token, string expectedKind, out TokenClaims claims)
    {
        claims = default!;
        if (string.IsNullOrEmpty(token)) return false;
        var parts = token.Split('.');
        if (parts.Length != 2) return false;
        byte[] signature;
        try { signature = FromBase64Url(parts[1]); } catch (FormatException) { return false; }
        if (!CryptographicOperations.FixedTimeEquals(signature, Sign(parts[0]))) return false;
        try
        {
            using var doc = JsonDocument.Parse(FromBase64Url(parts[0]));
            var r = doc.RootElement;
            var kind = r.GetProperty("k").GetString() ?? "";
            var expires = DateTimeOffset.FromUnixTimeSeconds(r.GetProperty("e").GetInt64());
            if (kind != expectedKind || expires <= _clock.GetUtcNow()) return false;
            claims = new TokenClaims(kind, r.GetProperty("s").GetString() ?? "", r.GetProperty("c").GetString() ?? "",
                r.GetProperty("q").GetInt64(), expires);
            return true;
        }
        catch (Exception e) when (e is JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            return false;
        }
    }

    byte[] Sign(string body) => HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes(body));

    static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    static byte[] FromBase64Url(string s)
    {
        var t = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(t.PadRight(t.Length + (4 - t.Length % 4) % 4, '='));
    }
}

public static class SecretCompare
{
    public static bool Equal(string? a, string? b)
    {
        if (a is null || b is null) return false;
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));
    }
}
