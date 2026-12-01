using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace Tf2MvmCloudAdmin;

public interface ISteamOpenIdVerifier
{
    Task<bool> VerifyAsync(IReadOnlyDictionary<string, string> assertion, CancellationToken cancellationToken);
}

internal sealed class SteamOpenIdVerifier(HttpClient client) : ISteamOpenIdVerifier
{
    public async Task<bool> VerifyAsync(IReadOnlyDictionary<string, string> assertion, CancellationToken cancellationToken)
    {
        var fields = new Dictionary<string, string>(assertion) { ["openid.mode"] = "check_authentication" };
        using var form = new FormUrlEncodedContent(fields);
        try
        {
            using var response = await client.PostAsync(SteamOpenId.Endpoint, form, cancellationToken);
            response.EnsureSuccessStatusCode();
            var reply = await response.Content.ReadAsStringAsync(cancellationToken);
            var validity = reply.Split('\n').Select(line => line.TrimEnd('\r'))
                .Where(line => line.StartsWith("is_valid:", StringComparison.Ordinal)).ToArray();
            return validity is ["is_valid:true"];
        }
        catch (HttpRequestException)
        {
            throw new ApiFailure(502, "Steam 暂时无法验证登录，请重试。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ApiFailure(502, "Steam 登录验证超时，请重试。");
        }
    }
}

internal static class SteamOpenId
{
    internal const string Endpoint = "https://steamcommunity.com/openid/login";
    internal const string CallbackRoute = "/auth/steam/callback";
    private const string CallbackPath = "/api" + CallbackRoute;
    private const string OpenIdNamespace = "http://specs.openid.net/auth/2.0";
    private const string SelectIdentifier = OpenIdNamespace + "/identifier_select";
    private const string InvalidAssertion = "Steam 登录回调无效。";
    private const string InvalidState = "Steam 登录请求已失效，请重新发起登录。";
    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);
    private static readonly Regex SteamIdentity = new(
        @"\Ahttps://steamcommunity\.com/openid/id/(7656119[0-9]{10})\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly string[] RequiredSigned = ["op_endpoint", "return_to", "response_nonce",
        "assoc_handle", "claimed_id", "identity"];

    internal static IResult Start(HttpContext context, Store store, string? session, string? publicBaseUrl)
    {
        var origin = CallbackOrigin(context.Request, publicBaseUrl);
        var browserSecret = Store.NewSecret();
        var nonce = StateFor(origin, browserSecret);
        var bind = string.Equals(context.Request.Query["mode"], "bind", StringComparison.Ordinal);
        store.SaveSteamState(nonce, StateLifetime, bind, session);
        var cookie = BrowserCookie(origin);
        cookie.MaxAge = StateLifetime;
        context.Response.Cookies.Append(BrowserCookieName(origin), browserSecret, cookie);

        return Results.Redirect(QueryHelpers.AddQueryString(Endpoint, new Dictionary<string, string?>
        {
            ["openid.ns"] = OpenIdNamespace,
            ["openid.mode"] = "checkid_setup",
            ["openid.return_to"] = ReturnTo(origin, nonce),
            ["openid.realm"] = origin.GetLeftPart(UriPartial.Authority) + "/",
            ["openid.claimed_id"] = SelectIdentifier,
            ["openid.identity"] = SelectIdentifier
        }));
    }

    internal static async Task<Store.LoginResult?> Complete(HttpContext context, Store store,
        ISteamOpenIdVerifier verifier, ISteamProfileFetcher profiles, string? session, string? publicBaseUrl)
    {
        var request = context.Request;
        var origin = CallbackOrigin(request, publicBaseUrl);
        if (!string.Equals(request.PathBase.Add(request.Path).Value, CallbackPath, StringComparison.Ordinal))
            throw new ApiFailure(400, InvalidAssertion);

        var cookieName = BrowserCookieName(origin);
        var browserSecret = request.Cookies[cookieName];
        if (!request.Query.TryGetValue("nonce", out var nonces) || nonces.Count != 1 ||
            nonces[0] is not { Length: 43 } nonce || browserSecret is not { Length: 43 } ||
            !string.Equals(nonce, StateFor(origin, browserSecret), StringComparison.Ordinal))
            throw new ApiFailure(400, InvalidState);

        var assertion = ReadAssertion(request.Query, ReturnTo(origin, nonce));
        var state = store.ConsumeSteamState(nonce) ?? throw new ApiFailure(400, InvalidState);
        context.Response.Cookies.Delete(cookieName, BrowserCookie(origin));

        if (!await verifier.VerifyAsync(assertion, context.RequestAborted))
            throw new ApiFailure(401, "Steam 登录签名验证失败。");
        var match = SteamIdentity.Match(assertion["openid.claimed_id"]);
        if (!match.Success || !long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture,
                out var steamId) || !Input.IsSteamId(steamId))
            throw new ApiFailure(400, "Steam 返回的账号标识无效。");

        if (state.BindAccountId is { } accountId)
        {
            store.BindSteam(session, accountId, steamId);
            return null;
        }

        if (store.TryLoginWithSteam(steamId) is { } existing)
            return existing;
        var nickname = await profiles.FetchNicknameAsync(steamId, context.RequestAborted);
        return store.RegisterWithSteam(steamId, nickname);
    }

    private static Dictionary<string, string> ReadAssertion(IQueryCollection query, string returnTo)
    {
        var assertion = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, values) in query)
        {
            if (!name.StartsWith("openid.", StringComparison.Ordinal))
                continue;
            if (values.Count != 1 || values[0] is not { Length: > 0 } value)
                throw new ApiFailure(400, InvalidAssertion);
            assertion.Add(name, value);
        }

        var signedFields = assertion.GetValueOrDefault("openid.signed")?.Split(',') ?? [];
        if (assertion.GetValueOrDefault("openid.ns") != OpenIdNamespace ||
            assertion.GetValueOrDefault("openid.mode") != "id_res" ||
            assertion.GetValueOrDefault("openid.op_endpoint") != Endpoint ||
            assertion.GetValueOrDefault("openid.return_to") != returnTo ||
            assertion.GetValueOrDefault("openid.claimed_id") != assertion.GetValueOrDefault("openid.identity") ||
            !assertion.ContainsKey("openid.sig") ||
            RequiredSigned.Any(field => !signedFields.Contains(field, StringComparer.Ordinal) ||
                !assertion.ContainsKey("openid." + field)))
            throw new ApiFailure(400, InvalidAssertion);
        return assertion;
    }

    private static Uri CallbackOrigin(HttpRequest request, string? publicBaseUrl)
    {
        if (!TryOrigin($"{request.Scheme}://{request.Host.Value}", out var requested))
            throw new ApiFailure(400, "Steam 登录请求的主机或协议无效。");
        if (string.IsNullOrWhiteSpace(publicBaseUrl))
        {
            var host = request.Host.Host;
            if (!host.Equals("localhost", StringComparison.OrdinalIgnoreCase) && host is not ("127.0.0.1" or "[::1]"))
                throw new ApiFailure(400, "请配置 PublicBaseUrl。未配置时，Steam 登录仅允许本机环回地址。");
            return requested;
        }
        if (!TryOrigin(publicBaseUrl, out var configured))
            throw new ApiFailure(400, "PublicBaseUrl 必须是有效的 HTTP 或 HTTPS 站点基址。");
        if (requested.Scheme != configured.Scheme || requested.Port != configured.Port ||
            !requested.IdnHost.Equals(configured.IdnHost, StringComparison.OrdinalIgnoreCase))
            throw new ApiFailure(400, "Steam 登录请求地址与 PublicBaseUrl 不一致。");
        return configured;
    }

    private static bool TryOrigin(string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? uri) =>
        Uri.TryCreate(text, UriKind.Absolute, out uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0 &&
        uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0;

    private static string ReturnTo(Uri origin, string nonce) =>
        origin.GetLeftPart(UriPartial.Authority) + CallbackPath + "?nonce=" + nonce;

    // The cookie secret never appears in the redirect. The stored nonce is tied to this browser and origin.
    private static string StateFor(Uri origin, string secret) =>
        WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(ReturnTo(origin, secret))));

    private static string BrowserCookieName(Uri origin) =>
        origin.Scheme == "https" ? "__Host-tf2mvm_steam" : "tf2mvm_steam";

    private static CookieOptions BrowserCookie(Uri origin) => new()
    {
        HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = origin.Scheme == "https", Path = "/", IsEssential = true
    };
}
