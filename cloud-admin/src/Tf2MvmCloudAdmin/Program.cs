using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Tf2MvmCloudAdmin;

var app = AppHost.Build(args);
await app.RunAsync();

public static class AppHost
{
    private const string CookieName = "tf2mvm_session";
    private const int LargeRequestLimit = 5 * 1024 * 1024;

    public static WebApplication Build(string[] args, TimeProvider? clock = null, ISteamOpenIdVerifier? steamVerifier = null,
        ISteamProfileFetcher? steamProfiles = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
            options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
        });
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedProto;
        });
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1024 * 1024);
        builder.Services.AddSingleton(clock ?? TimeProvider.System);
        var dataPath = builder.Configuration["DatabasePath"] ?? "data/tf2mvm.sqlite";
        builder.Services.AddSingleton(new Database(Path.GetFullPath(dataPath, builder.Environment.ContentRootPath)));
        builder.Services.AddSingleton<Store>();
        builder.Services.AddHostedService<VoteExpiryService>();
        if (steamVerifier is null)
        {
            builder.Services.AddHttpClient<ISteamOpenIdVerifier, SteamOpenIdVerifier>(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                client.MaxResponseContentBufferSize = 16 * 1024;
            }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        }
        else
        {
            builder.Services.AddSingleton(steamVerifier);
        }
        if (steamProfiles is null)
        {
            builder.Services.AddHttpClient<ISteamProfileFetcher, SteamProfileFetcher>(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(4);
                client.MaxResponseContentBufferSize = SteamProfileFetcher.MaxProfileBytes;
            }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        }
        else
        {
            builder.Services.AddSingleton(steamProfiles);
        }

        var app = builder.Build();
        app.Services.GetRequiredService<Store>().Initialize(builder.Configuration["TF2MVM_INIT_CREATOR_USER"],
            builder.Configuration["TF2MVM_INIT_CREATOR_PASS"]);
        app.UseForwardedHeaders();
        app.Use(async (context, next) =>
        {
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Content-Security-Policy"] =
                "default-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";
            if (context.Request.Path.StartsWithSegments("/api"))
                context.Response.Headers.CacheControl = "no-store";

            try
            {
                await next(context);
            }
            catch (ApiFailure failure) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = failure.Status;
                await context.Response.WriteAsJsonAsync(new { Error = failure.Message });
            }
            catch (BadHttpRequestException failure) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = failure.StatusCode;
                await context.Response.WriteAsJsonAsync(new { Error = "请求格式或大小无效。" });
            }
        });
        app.UseDefaultFiles();
        app.UseStaticFiles();

        var api = app.MapGroup("/api");
        api.MapGet("/tiers/meta", (HttpContext ctx, Store store) => store.Meta(Token(ctx)));
        api.MapGet("/tiers/snapshot", (HttpContext ctx, Store store) => store.Snapshot(Token(ctx)));
        api.MapPost("/client/sightings", (HttpContext ctx, Store store, SightingRequest request) =>
            store.UploadSightings(Token(ctx), request));
        api.MapGet("/client/me", (HttpContext ctx, Store store) => store.ClientMe(Token(ctx)));
        api.MapPost("/client/votes", (HttpContext ctx, Store store, VoteRequest request) =>
            store.ClientVote(Token(ctx), request));
        api.MapPost("/client/votes/batch", (HttpContext ctx, Store store, ClientVoteBatchRequest request) =>
            store.ClientVoteBatch(Token(ctx), request))
            .WithMetadata(new RequestSizeLimitAttribute(LargeRequestLimit));
        api.MapDelete("/client/votes/{id:long}", (HttpContext ctx, Store store, long id) =>
            store.RevokeClientVote(Token(ctx), id));

        var web = api.MapGroup("").AddEndpointFilter(async (context, next) =>
        {
            var request = context.HttpContext.Request;
            if (!HttpMethods.IsGet(request.Method) &&
                !string.Equals(request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.Ordinal))
                throw new ApiFailure(403, "缺少管理台请求验证头。");
            return await next(context);
        });
        web.MapGet("/auth/status", (HttpContext ctx, Store store) => store.AuthStatus(Session(ctx)));
        web.MapGet("/auth/steam/start", (HttpContext ctx, Store store, IConfiguration configuration) =>
            SteamOpenId.Start(ctx, store, Session(ctx), configuration["PublicBaseUrl"]));
        web.MapGet(SteamOpenId.CallbackRoute, async (HttpContext ctx, Store store,
            ISteamOpenIdVerifier verifier, ISteamProfileFetcher profiles, IConfiguration configuration) =>
        {
            var result = await SteamOpenId.Complete(ctx, store, verifier, profiles, Session(ctx), configuration["PublicBaseUrl"]);
            if (result is not null)
                SetSessionCookie(ctx, result);
            return Results.Redirect("/");
        });
        web.MapPost("/auth/setup", (HttpContext ctx, Store store, SetupRequest request) => SignIn(ctx, store.Setup(request)));
        web.MapPost("/auth/login", (HttpContext ctx, Store store, Credentials request) => SignIn(ctx, store.Login(request)));
        web.MapPost("/auth/logout", (HttpContext ctx, Store store) =>
        {
            var result = store.Logout(Session(ctx));
            ClearCookie(ctx);
            return result;
        });
        web.MapPost("/auth/password", (HttpContext ctx, Store store, ChangePassword request) =>
        {
            var result = store.ChangeOwnPassword(Session(ctx), request);
            ClearCookie(ctx);
            return result;
        });
        web.MapPost("/auth/token", (HttpContext ctx, Store store) => store.RotateOwnToken(Session(ctx)));
        web.MapPut("/auth/profile", (HttpContext ctx, Store store, ProfileUpdate request) =>
            store.UpdateProfile(Session(ctx), request));

        web.MapGet("/players/candidates", (HttpContext ctx, Store store,
            bool? mine, string? q, string? map, string? mission, int? page) =>
            store.Candidates(Session(ctx), mine ?? false, q, map, mission, page ?? 1));
        web.MapGet("/players/overview", (HttpContext ctx, Store store, string? tier, string? q, bool? concentrated, int? page) =>
            store.Overview(Session(ctx), tier, q, concentrated ?? false, page ?? 1));
        web.MapGet("/players/{id:long}", (HttpContext ctx, Store store, long id, int? sightingPage, int? votePage) =>
            store.PlayerDetail(Session(ctx), id, sightingPage ?? 1, votePage ?? 1));
        web.MapPut("/players/{id:long}/pinned-reason", (HttpContext ctx, Store store, long id, ReasonRequest request) =>
            store.PinReason(Session(ctx), id, request));
        web.MapPost("/votes", (HttpContext ctx, Store store, VoteRequest request) => store.Vote(Session(ctx), request));
        web.MapDelete("/votes/{id:long}", (HttpContext ctx, Store store, long id) => store.RevokeVote(Session(ctx), id));

        var admin = web.MapGroup("/admin");
        admin.MapGet("/members", (HttpContext ctx, Store store) => store.Members(Session(ctx)));
        admin.MapPost("/members", (HttpContext ctx, Store store, MemberRequest request) =>
            store.CreateMember(Session(ctx), request));
        admin.MapPost("/members/batch", (HttpContext ctx, Store store, MemberBatchRequest request) =>
            store.BatchMembers(Session(ctx), request))
            .WithMetadata(new RequestSizeLimitAttribute(LargeRequestLimit));
        admin.MapPost("/players/batch", (HttpContext ctx, Store store, PlayerBatchRequest request) =>
            store.BatchPlayers(Session(ctx), request))
            .WithMetadata(new RequestSizeLimitAttribute(LargeRequestLimit));
        admin.MapGet("/export", (HttpContext ctx, Store store, string? format, string? scope) =>
            store.Export(Session(ctx), format, scope));
        admin.MapPost("/import", (HttpContext ctx, Store store, RatingImportRequest request) =>
            store.Import(Session(ctx), request))
            .WithMetadata(new RequestSizeLimitAttribute(LargeRequestLimit));
        admin.MapDelete("/members/{id:long}", (HttpContext ctx, Store store, long id) =>
            store.DeleteMember(Session(ctx), id));
        admin.MapDelete("/members/{id:long}/steam", (HttpContext ctx, Store store, long id) =>
            store.UnbindMemberSteam(Session(ctx), id));
        admin.MapPut("/members/{id:long}", (HttpContext ctx, Store store, long id, MemberUpdate request) =>
            store.UpdateMember(Session(ctx), id, request));
        admin.MapPut("/members/{id:long}/disabled", (HttpContext ctx, Store store, long id, DisabledRequest request) =>
            store.SetDisabled(Session(ctx), id, request));
        admin.MapPost("/members/{id:long}/password", (HttpContext ctx, Store store, long id, ResetPassword request) =>
            store.ResetMemberPassword(Session(ctx), id, request));
        admin.MapPost("/members/{id:long}/token", (HttpContext ctx, Store store, long id) =>
            store.RotateMemberToken(Session(ctx), id));
        admin.MapGet("/audit", (HttpContext ctx, Store store, int? page) => store.AuditLog(Session(ctx), page ?? 1));
        admin.MapGet("/weights", (HttpContext ctx, Store store) => store.WeightSettings(Session(ctx)));
        admin.MapPost("/weights/preview", (HttpContext ctx, Store store, WeightsRequest request) =>
            store.PreviewWeights(Session(ctx), request));
        admin.MapPut("/weights", (HttpContext ctx, Store store, WeightsRequest request) =>
            store.SaveWeights(Session(ctx), request));
        admin.MapPut("/settings", (HttpContext ctx, Store store, SettingsRequest request) =>
            store.SetSettings(Session(ctx), request));

        return app;
    }

    private static string? Session(HttpContext context) => context.Request.Cookies[CookieName];

    private static string? Token(HttpContext context) => context.Request.Headers["X-Api-Token"] is { Count: 1 } header
        ? header[0]
        : null;

    private static object SignIn(HttpContext context, Store.LoginResult result)
    {
        SetSessionCookie(context, result);
        return new { result.User, result.ApiToken };
    }

    private static void SetSessionCookie(HttpContext context, Store.LoginResult result)
    {
        var cookie = Cookie(context);
        cookie.Expires = result.ExpiresAt;
        context.Response.Cookies.Append(CookieName, result.Session, cookie);
    }

    private static void ClearCookie(HttpContext context) => context.Response.Cookies.Delete(CookieName, Cookie(context));

    private static CookieOptions Cookie(HttpContext context) => new()
    {
        HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = context.Request.IsHttps, Path = "/",
        IsEssential = true
    };
}

internal sealed class VoteExpiryService(Store store, ILogger<VoteExpiryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    store.Sweep();
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "定期结算观察期失败，将在下一轮重试。");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
