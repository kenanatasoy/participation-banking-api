using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace ParticipationBanking.Api;

public sealed class JwtOptions
{
    public const string Section = "Jwt";

    public string Issuer { get; set; } = "participation-banking";

    public string Audience { get; set; } = "participation-banking-api";

    /// <summary>HMAC key, at least 32 bytes. Override via configuration/secrets outside development.</summary>
    public string SigningKey { get; set; } = string.Empty;

    public SymmetricSecurityKey CreateKey()
    {
        var bytes = Encoding.UTF8.GetBytes(SigningKey);
        if (bytes.Length < 32)
        {
            throw new InvalidOperationException("Jwt:SigningKey must be at least 32 bytes.");
        }

        return new SymmetricSecurityKey(bytes);
    }
}

public sealed record DevTokenRequest(string Subject, bool Staff = false);

/// <summary>
/// Development-only token issuer so the API can be tried without an identity provider.
/// In production tokens come from the bank's IdP (e.g. Keycloak / Azure AD); this endpoint is not mapped there.
/// </summary>
internal static class DevTokens
{
    public static void MapDevTokenEndpoint(this IEndpointRouteBuilder app, JwtOptions jwt)
    {
        app.MapPost("/dev/token", (DevTokenRequest request) =>
            {
                if (string.IsNullOrWhiteSpace(request.Subject) || request.Subject.Length > 100)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["subject"] = ["Subject is required (max 100 chars)."] });
                }

                return Results.Ok(new { access_token = Issue(jwt, request.Subject, request.Staff), token_type = "Bearer", expires_in = 3600 });
            })
            .AllowAnonymous()
            .WithTags("Development")
            .WithSummary("Issue a test JWT (Development only). Set staff=true for bank-staff endpoints.");
    }

    public static string Issue(JwtOptions jwt, string subject, bool staff)
    {
        var claims = new List<Claim> { new("sub", subject) };
        if (staff)
        {
            claims.Add(new Claim("role", "staff"));
        }

        var token = new JwtSecurityToken(
            jwt.Issuer,
            jwt.Audience,
            claims,
            notBefore: DateTime.UtcNow,
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: new SigningCredentials(jwt.CreateKey(), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
