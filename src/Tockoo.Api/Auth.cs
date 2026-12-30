using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tockoo.Api;

public static class Roles
{
    public const string Viewer = "Viewer", Operator = "Operator", Admin = "Admin";
    /// <summary>Each role includes the ones below it.</summary>
    public static string[] Including(string role) => role switch
    {
        Admin => [Admin, Operator, Viewer], Operator => [Operator, Viewer], Viewer => [Viewer],
        _ => throw new InvalidOperationException($"Unknown role '{role}'. Use Viewer, Operator or Admin."),
    };
}

public sealed class ApiKeyEntry
{
    public required string Name { get; set; }
    /// <summary>SHA-256 of the key in hex. The key itself is never stored.</summary>
    public required string KeySha256 { get; set; }
    public string Role { get; set; } = Roles.Viewer;
}

public sealed class AuthOptions
{
    /// <summary>Negotiate (Windows accounts), ApiKey, or Development (no sign-in; local requests only).</summary>
    public string Mode { get; set; } = "";
    public List<ApiKeyEntry> ApiKeys { get; set; } = [];
    /// <summary>Negotiate only: Windows users or groups per role.</summary>
    public Dictionary<string, List<string>> Members { get; set; } = [];
    /// <summary>Set only when TLS ends at a trusted proxy in front of this host.</summary>
    public bool AllowInsecureHttp { get; set; }

    public ApiKeyEntry? Find(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return ApiKeys.FirstOrDefault(k => CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(k.KeySha256)));
    }
}

public sealed class ApiKeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e, AuthOptions auth) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Request.Headers["X-Api-Key"].ToString() is not { Length: > 0 } key) return Task.FromResult(AuthenticateResult.NoResult());
        return Task.FromResult(auth.Find(key) is { } entry
            ? AuthenticateResult.Success(new(AuthSetup.Principal(entry.Name, entry.Role, Scheme.Name), Scheme.Name))
            : AuthenticateResult.Fail("Unknown API key."));
    }
}

public sealed class DevelopmentHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(
        Context.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip)
            ? AuthenticateResult.Success(new(AuthSetup.Principal("developer", Roles.Admin, Scheme.Name), Scheme.Name))
            : AuthenticateResult.Fail("Development sign-in only accepts local requests."));
}

public sealed class WindowsRoleTransformation(AuthOptions auth) : IClaimsTransformation
{
    public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal user)
    {
        if (user.Identity is not { IsAuthenticated: true, Name: { } name } || user.HasClaim(c => c.Issuer == "Tockoo")) return Task.FromResult(user);
        var granted = auth.Members.Where(m => m.Value.Any(x => x.Equals(name, StringComparison.OrdinalIgnoreCase) || user.IsInRole(x))).SelectMany(m => Roles.Including(m.Key)).Distinct();
        var extra = new ClaimsIdentity(granted.Select(r => new Claim(ClaimTypes.Role, r, null, "Tockoo")));
        var result = user.Clone();
        result.AddIdentity(extra);
        return Task.FromResult(result);
    }
}

public static class AuthSetup
{
    public static ClaimsPrincipal Principal(string name, string role, string scheme) =>
        new(new ClaimsIdentity([new(ClaimTypes.Name, name), .. Roles.Including(role).Select(r => new Claim(ClaimTypes.Role, r))], scheme));

    public static void AddTockooAuth(this IServiceCollection services, IConfiguration config, IHostEnvironment env, string stateDirectory)
    {
        var auth = config.GetSection("Auth").Get<AuthOptions>() ?? new();
        foreach (var k in auth.ApiKeys)
            if (k.KeySha256.Length != 64 || !k.KeySha256.All(char.IsAsciiHexDigit)) throw new InvalidOperationException($"Auth:ApiKeys '{k.Name}' needs KeySha256 as 64 hex digits.");
            else Roles.Including(k.Role);
        foreach (var role in auth.Members.Keys) Roles.Including(role);
        services.AddSingleton(auth);
        var dp = services.AddDataProtection().SetApplicationName("Tockoo").PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(stateDirectory, "keys")));
        if (OperatingSystem.IsWindows()) dp.ProtectKeysWithDpapi();

        switch (auth.Mode.ToLowerInvariant())
        {
            case "development":
                if (!env.IsDevelopment()) throw new InvalidOperationException("Auth:Mode Development is only allowed when the environment is Development.");
                services.AddAuthentication("Development").AddScheme<AuthenticationSchemeOptions, DevelopmentHandler>("Development", null);
                break;
            case "negotiate":
                services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
                services.AddSingleton<IClaimsTransformation, WindowsRoleTransformation>();
                break;
            case "apikey":
                if (auth.ApiKeys.Count == 0) throw new InvalidOperationException("Auth:Mode ApiKey needs at least one entry in Auth:ApiKeys.");
                services.AddAuthentication("Any")
                    .AddPolicyScheme("Any", null, o => o.ForwardDefaultSelector = c => c.Request.Headers.ContainsKey("X-Api-Key") ? "ApiKey" : CookieAuthenticationDefaults.AuthenticationScheme)
                    .AddScheme<AuthenticationSchemeOptions, ApiKeyHandler>("ApiKey", null)
                    .AddCookie(o =>
                    {
                        o.Cookie.Name = "tockoo";
                        o.Cookie.HttpOnly = true;
                        o.Cookie.SameSite = SameSiteMode.Strict;
                        o.Cookie.SecurePolicy = env.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
                        o.ExpireTimeSpan = TimeSpan.FromHours(8);
                        o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
                        o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
                        o.Events.OnValidatePrincipal = async c =>
                        {
                            // Removing or changing a key also ends the sessions created with it.
                            var hash = c.Principal?.FindFirstValue("key");
                            if (!auth.ApiKeys.Any(k => k.KeySha256 == hash && c.Principal!.HasClaim("role", k.Role)))
                            { c.RejectPrincipal(); await c.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme); }
                        };
                    });
                break;
            default:
                throw new InvalidOperationException("Set Auth:Mode to Negotiate, ApiKey or (development only) Development.");
        }
        services.AddAuthorizationBuilder()
            .AddPolicy(Roles.Viewer, p => p.RequireRole(Roles.Viewer))
            .AddPolicy(Roles.Operator, p => p.RequireRole(Roles.Operator))
            .AddPolicy(Roles.Admin, p => p.RequireRole(Roles.Admin));
    }

    /// <summary>Refuses plain HTTP outside development, so credentials and output are never sent in the clear by accident.</summary>
    public static void UseTlsRequirement(this WebApplication app)
    {
        if (app.Environment.IsDevelopment() || app.Services.GetRequiredService<AuthOptions>().AllowInsecureHttp) return;
        app.UseHsts();
        app.Use((c, next) =>
        {
            if (c.Request.IsHttps || c.Request.Path.StartsWithSegments("/health")) return next();
            c.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
            return c.Response.WriteAsync("HTTPS is required.");
        });
    }
}
